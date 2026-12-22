using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public class FrameTimingCaptureDeadlineTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false, -1)]
    [InlineData(true, -1)]
    [InlineData(true, 0)]
    public async Task ElapsedSpanUsesOneSharedEndSampleAtDeadline(bool timed, int endOffset)
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        var capture = CreateTimedCapture(clock, session, timed);
        var deadline = Assert.IsType<long>(capture.Status.DeadlineTick);
        var expectedEnd = deadline + endOffset;
        var end = CompleteElapsedSpan(clock, session, expectedEnd - 1);

        Assert.Equal(expectedEnd, end);
        var live = Assert.Single(session.Buffer.Read(session.Id, session.StartedTick, 0).Records);
        Assert.Equal(end, live.EndTick);
        if (timed)
        {
            clock.SetTimestamp(deadline + 1);
            var frozen = await capture.FinalizeAsync().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.Equal(deadline, frozen.Summary.CutoffTick);
            Assert.True(frozen.Summary.ReadValidated);
            if (endOffset < 0)
                Assert.Equal(live, Assert.Single(frozen.Summary.Records));
            else
                Assert.Empty(frozen.Summary.Records);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public async Task ElapsedPublicationRemainsPendingWithoutInvalidatingCadence(int endOffset)
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        var capture = CreateTimedCapture(clock, session, attach: true);
        var deadline = Assert.IsType<long>(capture.Status.DeadlineTick);
        var finalizing = capture.FinalizeAsync();
        AddCadencePair(capture);
        using var resume = new ManualResetEventSlim(false);
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedEnd = deadline + endOffset;
        var completing = Task.Factory.StartNew(() => CompleteElapsedSpan(clock, session, expectedEnd - 1, () =>
        {
            sampled.SetResult();
            Assert.True(resume.Wait(WaitLimit));
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await sampled.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            // The same pre-clock reservation must protect both readers while sampling stalls.
            Assert.True(capture.ElapsedWrites.HasPending);
            Assert.False(session.Buffer.LiveWrites.HasPending);
            Assert.False(session.Buffer.Read(session.Id, session.StartedTick, 0).ReadValidated);
            clock.FireTimerAt(deadline + 20);
            var frozen = await finalizing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.Equal(deadline, frozen.Summary.CutoffTick);
            AssertIncompleteRecordsWithValidCadence(frozen.Summary);

            resume.Set();
            Assert.Equal(expectedEnd, await completing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            AssertIncompleteRecordsWithValidCadence(frozen.Summary);

            var directory = Directory.CreateTempSubdirectory("frametime-cadence-");
            var path = Path.Combine(directory.FullName, "capture.frametime");
            try
            {
                FrameTimingCaptureFile.Write(path, frozen);
                var read = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
                AssertIncompleteRecordsWithValidCadence(read.Summary);
            }
            finally
            {
                File.Delete(path);
                directory.Delete();
            }
        }
        finally
        {
            resume.Set();
            await completing.WaitAsync(WaitLimit, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExcludedElapsedCompletionOnlyLimitsLiveCoverage(bool replacedCapture)
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        session.EnsureStarted();
        var capture = CreateTimedCapture(clock, session, attach: true, leadIn: TimeSpan.FromMilliseconds(1));
        clock.SetTimestamp(capture.Status.StartTick - (replacedCapture ? 1 : 2));
        var start = session.SampleCaptureEntry(out var target);
        if (replacedCapture)
        {
            // Replacing the capture while this span is running must leave both captures independent.
            Assert.Same(capture, target.Capture);
            Assert.False(capture.HasWriters);
            Assert.True(capture.RequestStop(clock.GetTimestamp(), FrameTimingCaptureStopReason.Manual));
            Assert.True((await capture.FinalizeAsync().WaitAsync(WaitLimit, TestContext.Current.CancellationToken)).Summary.CoverageComplete);
            capture = CreateTimedCapture(clock, session, attach: true);
        }
        else
        {
            Assert.Null(target.Capture);
        }

        clock.SetTimestamp(capture.Status.StartTick + 3);
        using var resume = new ManualResetEventSlim(false);
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completing = Task.Factory.StartNew(() =>
        {
            DeadlineClock.AfterNextTimestamp(() =>
            {
                sampled.SetResult();
                Assert.True(resume.Wait(WaitLimit));
            });

            var writer = session.Buffer.SampleElapsedEnd(target, out var sequence, out var end);
            Assert.False(writer.IsActive);
            session.Buffer.Write(sequence, new(1, start, end, 1, FrameTimingSource.None, FrameTimingSpan.UiFinalize, FrameTimingRecordKind.Elapsed));
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await sampled.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.True(session.Buffer.LiveWrites.HasPending);
            Assert.False(capture.HasWriters);
            Assert.False(session.Buffer.Read(session.Id, session.StartedTick, 0).ReadValidated);
            Assert.True(capture.RequestStop(clock.GetTimestamp(), FrameTimingCaptureStopReason.Manual));
            var frozen = await capture.FinalizeAsync().WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.Empty(frozen.Summary.Records);
        }
        finally
        {
            resume.Set();
            await completing.WaitAsync(WaitLimit, CancellationToken.None);
        }

        var live = session.Buffer.Read(session.Id, session.StartedTick, 0);
        Assert.True(live.CoverageComplete);
        Assert.Equal(start, Assert.Single(live.Records).StartTick);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    public async Task DelayedDeadlineCountsOnlyElapsedEndsThatCanStillPublish(int endOffset)
    {
        var clock = new DeadlineClock();
        var buffer = new FrameTimingBuffer(8, clock);
        var session = new FrameTimingSession(1, buffer);
        var capture = CreateTimedCapture(clock, session, attach: true);
        var deadline = Assert.IsType<long>(capture.Status.DeadlineTick);
        var start = capture.Status.StartTick;
        var finalizing = capture.FinalizeAsync();
        AddCadencePair(capture);

        clock.SetTimestamp(deadline + endOffset - 1);
        var elapsed = buffer.SampleElapsedEnd(new(capture.ElapsedWrites, capture), out var sequence, out var end);
        try
        {
            Assert.Equal(deadline + endOffset, end);
            Assert.False(finalizing.IsCompleted);
            clock.FireTimerAt(deadline + 20);
            var frozen = await finalizing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.Equal(deadline, frozen.Summary.CutoffTick);
            Assert.Equal(0, frozen.Summary.DroppedRecords);
            Assert.Equal(0, frozen.Summary.UnreadRecords);
            var canPublish = endOffset < 0;
            Assert.Equal(canPublish, elapsed.IsActive);
            Assert.Equal(!canPublish, frozen.Summary.CoverageComplete);
            var cadence = Assert.Single(frozen.Summary.Cadence, series => series.Source == FrameTimingSource.DxgiPresent);
            Assert.True(cadence.CoverageComplete);
            Assert.Equal(2, cadence.Entries.Length);
            Assert.Single(cadence.Intervals);
        }
        finally
        {
            elapsed.Dispose();
            buffer.Write(sequence, new(3, start + 3, end, 1, FrameTimingSource.None, FrameTimingSpan.UiFinalize, FrameTimingRecordKind.Elapsed));
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, -1)]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    [InlineData(true, -1)]
    [InlineData(true, 0)]
    public async Task SampledReplayOnlyPinsQualificationIfItCouldStillPublish(bool relativeToStart, int? sampleOffset)
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        var capture = CreateTimedCapture(clock, session, attach: true, leadIn: TimeSpan.FromMilliseconds(1));
        var start = capture.Status.StartTick;
        var deadline = Assert.IsType<long>(capture.Status.DeadlineTick);
        var finalizing = capture.FinalizeAsync();
        var evidence = capture.BeginWrite(observedPointTick: start + 1, mayPublishCadence: false);
        try
        {
            // Both points identify the same hidden snapshot, with an identical finalization tick.
            Assert.True(evidence.Add(new(1, start - 2, start - 2, 1, FrameTimingSource.None,
                                         FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                         SnapshotId: 7, SnapshotAgeTicks: 1, ControlsClosedTick: start - 4), captureEvidence: true));
            Assert.True(evidence.Add(new(2, start + 1, start + 1, 1, FrameTimingSource.None,
                                         FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                         SnapshotId: 7, SnapshotAgeTicks: 4), captureEvidence: true));
        }
        finally
        {
            evidence.Dispose();
        }

        var boundary = relativeToStart ? start : deadline;
        clock.SetTimestamp(boundary - (sampleOffset == -1 ? 3 : 2));
        var observation = new FrameTimingCaptureObservation(session, capture.BeginWrite(mayPublishCadence: false));
        try
        {
            Assert.True(observation.IsActive);
            var sampled = sampleOffset is { } offset ? boundary + offset : (long?)null;
            if (sampled is { } tick)
            {
                clock.SetTimestamp(tick - 1);
                Assert.Equal(tick, observation.SampleReplayEntryTick());
            }

            // Freeze before the caller records or disposes the sampled observation.
            clock.FireTimerAt(deadline + 20);
            var frozen = await finalizing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            var excluded = sampled < start || sampled >= deadline;
            Assert.Equal(!excluded, observation.IsActive);
            Assert.Equal(excluded, frozen.Summary.CoverageComplete);
            Assert.Equal(excluded, frozen.LeadInCoverageComplete);
            Assert.Equal(excluded ? FrameTimingCaptureQualificationStatus.Qualified : FrameTimingCaptureQualificationStatus.Unknown,
                         frozen.Qualification.Status);
            Assert.Equal(deadline, frozen.Summary.CutoffTick);
            Assert.Equal(1, frozen.Qualification.ReplayEntries);
            Assert.Equal(0, frozen.Summary.DroppedRecords);
            Assert.Equal(0, frozen.Summary.UnreadRecords);
            Assert.Single(frozen.Summary.Records);
        }
        finally
        {
            observation.Dispose();
        }
    }

    [Theory]
    [InlineData(true, -1)]
    [InlineData(true, 0)]
    [InlineData(false, -1)]
    [InlineData(false, 0)]
    public async Task SampledPointOnlyPinsCoverageItCouldStillChange(bool mayPublishCadence, int endOffset)
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        var capture = CreateTimedCapture(clock, session, attach: true);
        var deadline = Assert.IsType<long>(capture.Status.DeadlineTick);
        var finalizing = capture.FinalizeAsync();
        AddCadencePair(capture);

        // The preflight sees a tick before the deadline even in the point-at-cutoff case.
        var expected = deadline + endOffset;
        clock.SetTimestamp(expected - 2);
        var writer = session.SampleCapturePoint(mayPublishCadence ? FrameTimingSource.DxgiPresent : FrameTimingSource.None, out var tick, out var observed);
        try
        {
            Assert.Equal(expected, tick);
            var canPublish = endOffset < 0;
            Assert.Equal(canPublish, writer.IsActive);
            Assert.Same(canPublish ? capture : null, observed);
            Assert.False(finalizing.IsCompleted);

            clock.FireTimerAt(deadline + 20);
            var frozen = await finalizing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.Equal(!canPublish, frozen.Summary.CoverageComplete);
            var cadence = Assert.Single(frozen.Summary.Cadence, series => series.Source == FrameTimingSource.DxgiPresent);
            Assert.Equal(2, cadence.Entries.Length);
            Assert.Equal(!(canPublish && mayPublishCadence), cadence.CoverageComplete);
            Assert.Single(cadence.Intervals);
            Assert.Equal(canPublish && mayPublishCadence ? expected : null, cadence.UncertainFromTick);
            Assert.All(frozen.Recovery.Operations, operation => Assert.Equal(canPublish && !mayPublishCadence, operation.CompletionUnknown));
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task SampledCadenceOnlyStaysPendingIfItCanEnterTheMeasuredRange(int startOffset)
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        var capture = CreateTimedCapture(clock, session, attach: true, leadIn: TimeSpan.FromMilliseconds(1));
        var start = capture.Status.StartTick;
        var finalizing = capture.FinalizeAsync();

        var expected = start + startOffset;
        clock.SetTimestamp(expected - 2);
        var writer = session.SampleCapturePoint(FrameTimingSource.DxgiPresent, out var sampled, out var observed);
        try
        {
            Assert.Equal(expected, sampled);
            AddCadencePair(capture);
            const int stopOffset = 30;
            clock.SetTimestamp(start + stopOffset - 1);
            Assert.True(capture.RequestStop(clock.GetTimestamp(), FrameTimingCaptureStopReason.Manual));
            var frozen = await finalizing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

            var excluded = startOffset < 0;
            Assert.Equal(!excluded, writer.IsActive);
            Assert.Same(excluded ? null : capture, observed);
            Assert.Equal(excluded, frozen.Summary.ReadValidated);
            var cadence = Assert.Single(frozen.Summary.Cadence, series => series.Source == FrameTimingSource.DxgiPresent);
            Assert.Equal(2, cadence.Entries.Length);
            Assert.Equal(excluded ? 1 : 0, cadence.Intervals.Length);
            Assert.Equal(excluded ? null : start, cadence.UncertainFromTick);
            var view = FrameTimingRange.Create(frozen.Summary, start, start + stopOffset, 60, null, TestContext.Current.CancellationToken);
            Assert.Equal(excluded, Assert.Single(view.Cadence, series => series.Source == FrameTimingSource.DxgiPresent).TrailingGapIsLowerBound);
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task PendingCadenceOnlyLimitsItsSourceAndKeepsIntervalsBeforeItsLowerBound(int leadTicks)
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        var capture = CreateTimedCapture(clock, session, attach: true);
        var deadline = Assert.IsType<long>(capture.Status.DeadlineTick);
        var finalizing = capture.FinalizeAsync();
        AddCadencePair(capture);
        var lowerBound = deadline - leadTicks;
        var tiedEntry = capture.BeginWrite(observedPointTick: lowerBound);
        try
        {
            Assert.True(tiedEntry.Add(Entry(lowerBound)));
        }
        finally
        {
            tiedEntry.Dispose();
        }

        using var resume = new ManualResetEventSlim(false);
        var sampling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = Task.Factory.StartNew(() =>
        {
            clock.SetTimestamp(lowerBound - 1);
            // First read is the preflight. Pause inside the actual sample before its tick is known.
            DeadlineClock.AfterNextTimestamp(() => DeadlineClock.AfterNextTimestamp(() =>
            {
                sampling.SetResult();
                Assert.True(resume.Wait(WaitLimit));
            }));
            var writer = session.SampleCapturePoint(FrameTimingSource.DxgiPresent, out var tick, out _);
            try
            {
                Assert.Equal(lowerBound + 1, tick);
                Assert.Equal(leadTicks > 1, writer.IsActive);
            }
            finally
            {
                writer.Dispose();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await sampling.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            // Both framework entries can be retained even if they follow the unresolved DXGI preflight.
            var framework = capture.BeginWrite(observedPointTick: deadline - 2);
            try
            {
                Assert.True(framework.Add(FrameworkEntry(deadline - 2)));
                Assert.True(framework.Add(FrameworkEntry(deadline - 1)));
            }
            finally
            {
                framework.Dispose();
            }

            clock.FireTimerAt(deadline + 20);
            var frozen = await finalizing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            AssertOnlyConfirmedPrefix(frozen.Summary);
            Assert.False(publisher.IsCompleted);
            AssertRoundTrip(frozen, AssertOnlyConfirmedPrefix);
        }
        finally
        {
            resume.Set();
            await publisher.WaitAsync(WaitLimit, CancellationToken.None);
        }

        void AssertOnlyConfirmedPrefix(FrameTimingSummary summary)
        {
            Assert.False(summary.ReadValidated);
            Assert.Equal(0, summary.UnreadRecords);
            Assert.Equal(0, summary.DroppedRecords);
            var cadence = Assert.Single(summary.Cadence, series => series.Source == FrameTimingSource.DxgiPresent);
            Assert.Equal(lowerBound, cadence.UncertainFromTick);
            Assert.True(cadence.ReadValidated);
            Assert.False(cadence.CoverageComplete);
            Assert.Equal(3, cadence.Entries.Length);
            Assert.Equal(capture.Status.StartTick + 2, Assert.Single(cadence.Intervals).EndTick);

            var prefix = FrameTimingRange.Create(summary, summary.RetainedFromTick, lowerBound, 60);
            var full = FrameTimingRange.Create(summary, summary.RetainedFromTick, deadline, 60);
            Assert.True(Assert.Single(prefix.Cadence, series => series.Source == FrameTimingSource.DxgiPresent).CoverageComplete);
            Assert.False(Assert.Single(full.Cadence, series => series.Source == FrameTimingSource.DxgiPresent).CoverageComplete);
            Assert.True(Assert.Single(full.Cadence, series => series.Source == FrameTimingSource.FrameworkUpdate).CoverageComplete);
            var framework = Assert.Single(summary.Cadence, series => series.Source == FrameTimingSource.FrameworkUpdate);
            Assert.Null(framework.UncertainFromTick);
            Assert.Equal(new FrameTimingInterval(deadline - 2, deadline - 1), Assert.Single(framework.Intervals));

            // The pending DXGI entry cannot hide a Framework return, even when it affects overall coverage.
            Assert.False(summary.Recovery.CoverageComplete);
            Assert.Equal(5, summary.Recovery.Operations.Length);
            Assert.All(summary.Recovery.Operations, operation => Assert.False(operation.CompletionUnknown));
        }

        static FrameTimingRecord FrameworkEntry(long tick) =>
            new(tick + 100_000, tick, tick, 1, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence);
    }

    [Fact]
    public async Task UnreadCadenceReservationUsesActualTickRatherThanPreflight()
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        var capture = CreateTimedCapture(clock, session, attach: true, capacity: 3);
        var start = capture.Status.StartTick;
        var finalizing = capture.FinalizeAsync();
        AddCadencePair(capture);
        using var resume = new ManualResetEventSlim(false);
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = Task.Factory.StartNew(() =>
        {
            // The preflight ties the last retained entry, but the actual third entry is later.
            clock.SetTimestamp(start + 1);
            var writer = session.SampleCapturePoint(FrameTimingSource.DxgiPresent, out var tick, out _);
            try
            {
                Assert.Equal(start + 3, tick);
                DeadlineClock.AfterNextTimestamp(() =>
                {
                    reserved.SetResult();
                    Assert.True(resume.Wait(WaitLimit));
                });
                Assert.True(writer.Add(Entry(tick)));
            }
            finally
            {
                writer.Dispose();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await reserved.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.True(capture.RequestStop(clock.GetTimestamp(), FrameTimingCaptureStopReason.Manual));
            var frozen = await finalizing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            AssertConfirmedBeforeUnread(frozen.Summary);
            AssertRoundTrip(frozen, AssertConfirmedBeforeUnread);
        }
        finally
        {
            resume.Set();
            await publisher.WaitAsync(WaitLimit, CancellationToken.None);
        }

        void AssertConfirmedBeforeUnread(FrameTimingSummary summary)
        {
            Assert.False(summary.ReadValidated);
            Assert.Equal(1, summary.UnreadRecords);
            Assert.Equal(0, summary.DroppedRecords);
            var cadence = Assert.Single(summary.Cadence, series => series.Source == FrameTimingSource.DxgiPresent);
            Assert.False(cadence.CoverageComplete);
            Assert.Equal(start + 3, cadence.UncertainFromTick);
            Assert.Equal(new FrameTimingInterval(start + 1, start + 2), Assert.Single(cadence.Intervals));
            Assert.Equal(2, summary.Recovery.Operations.Length);
            Assert.All(summary.Recovery.Operations, operation => Assert.False(operation.CompletionUnknown));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadFinalSlotOnlyInvalidatesCadenceWhenItCouldContainCadence(bool cadenceSlot)
    {
        var clock = new DeadlineClock();
        var active = new FrameTimingActiveCapture(
            1, new(TimeSpan.Zero, null, new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("", "", false)),
            1, 3, clock);
        active.Arm();
        AddCadencePair(active);
        var finalizing = active.FinalizeAsync();
        using var resume = new ManualResetEventSlim(false);
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = Task.Factory.StartNew(() =>
        {
            var writer = active.BeginWrite(mayPublishCadence: cadenceSlot);
            try
            {
                clock.SetTimestamp(active.Status.StartTick + 10);
                var tick = clock.GetTimestamp();
                DeadlineClock.AfterNextTimestamp(() =>
                {
                    reserved.SetResult();
                    Assert.True(resume.Wait(WaitLimit));
                });
                var row = cadenceSlot ? Entry(tick) :
                    new FrameTimingRecord(3, tick - 2, tick, 1, FrameTimingSource.None, FrameTimingSpan.UiFinalize, FrameTimingRecordKind.Elapsed);
                Assert.True(writer.Add(row));
            }
            finally
            {
                writer.Dispose();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await reserved.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.True(active.RequestStop(clock.GetTimestamp(), FrameTimingCaptureStopReason.Manual));
            var frozen = await finalizing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            AssertTypedUnread(frozen.Summary);
            AssertRoundTrip(frozen, AssertTypedUnread);
        }
        finally
        {
            resume.Set();
            await publisher.WaitAsync(WaitLimit, CancellationToken.None);
        }

        void AssertTypedUnread(FrameTimingSummary summary)
        {
            Assert.False(summary.ReadValidated);
            Assert.Equal(1, summary.UnreadRecords);
            Assert.Equal(0, summary.DroppedRecords);
            Assert.Equal(2, summary.Records.Count);
            var cadence = Assert.Single(summary.Cadence, series => series.Source == FrameTimingSource.DxgiPresent);
            Assert.Equal(!cadenceSlot, cadence.CoverageComplete);
            Assert.Equal(cadenceSlot ? 0 : 1, cadence.Intervals.Length);
            Assert.All(summary.Recovery.Operations, operation => Assert.True(operation.CompletionUnknown));
        }
    }

    [Fact]
    public async Task ElapsedEntryKeepsItsSampleWhenTheSameCaptureStopsDuringTheRead()
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        var capture = CreateTimedCapture(clock, session, attach: true);
        var stop = capture.Status.StartTick + 10;
        clock.SetTimestamp(stop - 2);
        DeadlineClock.AfterNextTimestamp(() =>
        {
            clock.SetTimestamp(stop);
            Assert.True(capture.RequestStop(stop, FrameTimingCaptureStopReason.Manual));
        });

        Assert.Equal(stop - 1, session.SampleCaptureEntry(out var observed));
        Assert.Same(capture, observed.Capture);
        var writer = session.Buffer.SampleElapsedEnd(observed, out var sequence, out var end);
        try
        {
            Assert.Equal(stop + 1, end);
            Assert.False(writer.IsActive);
            Assert.Empty((await capture.FinalizeAsync().WaitAsync(WaitLimit, TestContext.Current.CancellationToken)).Summary.Records);
        }
        finally
        {
            writer.Dispose();
            session.Buffer.Write(sequence, new(1, stop - 1, end, 1, FrameTimingSource.None, FrameTimingSpan.UiFinalize, FrameTimingRecordKind.Elapsed));
        }
    }

    [Fact]
    public void ElapsedEntryStillResamplesWhenACaptureAttachesDuringTheRead()
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        FrameTimingActiveCapture? attached = null;
        DeadlineClock.AfterNextTimestamp(() => attached = CreateTimedCapture(clock, session, attach: true));

        var tick = session.SampleCaptureEntry(out var observed);
        Assert.NotNull(attached);
        Assert.Same(attached, observed.Capture);
        Assert.Equal(attached.Status.StartTick + 1, tick);
    }

    [Theory]
    [InlineData(false, -1, false)]
    [InlineData(false, 0, true)]
    [InlineData(true, -1, true)]
    [InlineData(true, 0, false)]
    public void ElapsedEntryAssociatesOnlyStartsInTheMeasuredRange(bool relativeToDeadline, int offset, bool expectedCapture)
    {
        var clock = new DeadlineClock();
        var session = new FrameTimingSession(1, new FrameTimingBuffer(8, clock));
        var capture = CreateTimedCapture(clock, session, attach: true, leadIn: TimeSpan.FromMilliseconds(1));
        var boundary = relativeToDeadline ? Assert.IsType<long>(capture.Status.DeadlineTick) : capture.Status.StartTick;
        var expectedTick = boundary + offset;
        clock.SetTimestamp(expectedTick - 1);

        Assert.Equal(expectedTick, session.SampleCaptureEntry(out var observed));
        Assert.Same(expectedCapture ? capture : null, observed.Capture);
    }

    [Fact]
    public async Task SubmillisecondDeadlineWaitRegistersTimerWithoutMovingCutoff()
    {
        var clock = new DeadlineClock();
        var options = new FrameTimingCaptureOptions(
            TimeSpan.Zero, TimeSpan.FromMilliseconds(1), new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("", "", false));
        var capture = new FrameTimingActiveCapture(1, options, 1, 8, clock);
        capture.Arm();
        var deadline = Assert.IsType<long>(capture.Status.DeadlineTick);
        clock.SetTimestamp(deadline - 7000);

        var finalizing = capture.FinalizeAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(1), clock.RegisteredDelay);
        Assert.False(finalizing.IsCompleted);

        var writer = capture.BeginWrite();
        try
        {
            Assert.True(writer.Add(Entry(deadline - 1)));
            Assert.False(writer.Add(Entry(deadline)));
        }
        finally
        {
            writer.Dispose();
        }

        clock.FireTimerAt(deadline + 3000);
        var frozen = await finalizing.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(FrameTimingCaptureStopReason.Deadline, frozen.StopReason);
        Assert.Equal(deadline, frozen.Summary.CutoffTick);
        Assert.Equal(deadline - 1, Assert.Single(frozen.Summary.Records).StartTick);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedDeadlineCountsOnlyWritersThatCouldStillPublishInRange(bool previouslyObserved)
    {
        var clock = new DeadlineClock();
        var options = new FrameTimingCaptureOptions(
            TimeSpan.Zero, TimeSpan.FromMilliseconds(1), new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("", "", false));
        var capture = new FrameTimingActiveCapture(1, options, 1, 8, clock);
        capture.Arm();
        var deadline = Assert.IsType<long>(capture.Status.DeadlineTick);
        var finalizing = capture.FinalizeAsync();
        AddEntry();
        AddEntry();

        var pointTick = clock.GetTimestamp();
        clock.SetTimestamp(deadline + 1);
        var lateWriter = capture.BeginWrite(observedPointTick: previouslyObserved ? pointTick : null);
        try
        {
            // The timer has not accepted the stop yet. Hold the possible publication through freeze.
            Assert.False(finalizing.IsCompleted);
            clock.FireTimerAt(deadline + 20);
            var frozen = await finalizing.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(deadline, frozen.Summary.CutoffTick);
            Assert.Equal(0, frozen.Summary.DroppedRecords);
            Assert.Equal(0, frozen.Summary.UnreadRecords);
            Assert.Equal(!previouslyObserved, frozen.Summary.CoverageComplete);
            var cadence = Assert.Single(frozen.Summary.Cadence, series => series.Source == FrameTimingSource.DxgiPresent);
            Assert.Equal(2, cadence.Entries.Length);
            Assert.Equal(previouslyObserved ? 0 : 1, cadence.Intervals.Length);
            Assert.Equal(previouslyObserved, lateWriter.IsActive);
        }
        finally
        {
            lateWriter.Dispose();
        }

        void AddEntry()
        {
            var writer = capture.BeginWrite();
            try
            {
                Assert.True(writer.Add(Entry(clock.GetTimestamp())));
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    private static void AssertRoundTrip(FrameTimingFrozenCapture frozen, Action<FrameTimingSummary> assertSummary)
    {
        var directory = Directory.CreateTempSubdirectory("frametime-cadence-");
        var path = Path.Combine(directory.FullName, "capture.frametime");
        try
        {
            FrameTimingCaptureFile.Write(path, frozen);
            assertSummary(FrameTimingCaptureFile.Read(path).Capture.Summary);
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    private static void AddCadencePair(FrameTimingActiveCapture capture)
    {
        var start = capture.Status.StartTick;
        var writer = capture.BeginWrite();
        try
        {
            Assert.True(writer.Add(Entry(start + 1)));
            Assert.True(writer.Add(Entry(start + 2)));
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static void AssertIncompleteRecordsWithValidCadence(FrameTimingSummary summary)
    {
        Assert.False(summary.ReadValidated);
        Assert.False(summary.CoverageComplete);
        Assert.Equal(2, summary.Recovery.Operations.Length);
        Assert.All(summary.Recovery.Operations, operation => Assert.True(operation.CompletionUnknown));
        Assert.False(summary.HasRecordCoverage(summary.RetainedFromTick, summary.CutoffTick));
        Assert.Equal(2, summary.Records.Count);
        Assert.All(summary.Records, entry => Assert.Equal(FrameTimingRecordKind.Cadence, entry.Kind));
        Assert.Equal(0, summary.DroppedRecords);
        Assert.Equal(0, summary.UnreadRecords);
        var cadence = Assert.Single(summary.Cadence, series => series.Source == FrameTimingSource.DxgiPresent);
        Assert.True(cadence.CoverageComplete);
        Assert.Equal(2, cadence.Entries.Length);
        Assert.Single(cadence.Intervals);
    }

    private static FrameTimingRecord Entry(long tick) =>
        new(tick, tick, tick, 1, FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence);

    private static FrameTimingActiveCapture CreateTimedCapture(
        DeadlineClock clock, FrameTimingSession session, bool attach, int capacity = 8, TimeSpan leadIn = default)
    {
        var options = new FrameTimingCaptureOptions(
            leadIn, TimeSpan.FromMilliseconds(1), new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("", "", false));
        var capture = new FrameTimingActiveCapture(1, options, session.Id, capacity, clock);
        if (attach)
            Assert.True(session.TryAttachCapture(capture));

        capture.Arm();
        return capture;
    }

    private static long CompleteElapsedSpan(DeadlineClock clock, FrameTimingSession session, long workReturnedAt, Action? afterSample = null)
    {
        Assert.True(session.TryAdmit());
        var start = session.SampleCaptureEntry(out var capture);
        var operation = new FrameTimingProbe.Admission(session, 1);
        var probe = new FrameTimingProbe(session, 1, FrameTimingSource.None, FrameTimingSpan.UiFinalize, start, 1, ref operation, true, capture);
        clock.SetTimestamp(workReturnedAt);
        DeadlineClock.AfterNextTimestamp(afterSample);
        return probe.End();
    }

    private sealed class DeadlineClock : TimeProvider
    {
        [ThreadStatic]
        private static Action? afterNextTimestamp;

        private DeadlineTimer? timer;
        private long tick = 1000;

        public override long TimestampFrequency => 10_000_000;

        internal TimeSpan? RegisteredDelay { get; private set; }

        // Always make progress so the old busy loop completes instead of hanging the regression test.
        public override long GetTimestamp()
        {
            var tick = Interlocked.Increment(ref this.tick);
            var after = afterNextTimestamp;
            afterNextTimestamp = null;
            after?.Invoke();
            return tick;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Null(this.timer);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            this.RegisteredDelay = dueTime;
            this.timer = new DeadlineTimer(callback, state);
            return this.timer;
        }

        internal void SetTimestamp(long value) => Volatile.Write(ref this.tick, value);

        internal static void AfterNextTimestamp(Action? callback) => afterNextTimestamp = callback;

        internal void FireTimerAt(long value)
        {
            this.SetTimestamp(value);
            Assert.IsType<DeadlineTimer>(this.timer).Fire();
        }

        private sealed class DeadlineTimer(TimerCallback callback, object? state) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            internal void Fire() => callback(state);
        }
    }
}
