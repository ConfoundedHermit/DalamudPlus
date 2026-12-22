using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public class FrameTimingCaptureCapacityTests
{
    /// <summary>Records for one synthetic update, kernel present and DXGI present with one replay.</summary>
    internal const int SimpleDxgiRecordsPerCycle = 34;

    private const int TicksPerCycle = 1024;

    private static readonly FrameTimingCaptureOptions ManualOptions = new(
        TimeSpan.Zero, null, new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("fixture", "test", false));

    [Fact]
    public void DisabledProbesSkipClockAndHistoryBeforeAndAfterCollection()
    {
        var clock = new AdvancingClock();
        var recorder = new FrameTimingRecorder(capacity: 64, captureClock: clock);
        RecordSimpleDxgiCycle(recorder);
        Assert.Equal(0, clock.Reads);
        Assert.Null(recorder.ReadSummary());

        Assert.True(recorder.SetEnabled(true));
        var before = clock.Reads;
        RecordSimpleDxgiCycle(recorder);
        Assert.True(clock.Reads > before);
        Assert.True(recorder.SetEnabled(false));
        var stopped = Assert.IsType<FrameTimingSummary>(recorder.ReadSummary());
        Assert.NotEmpty(stopped.Records);

        before = clock.Reads;
        RecordSimpleDxgiCycle(recorder);
        Assert.Equal(before, clock.Reads);
        var after = Assert.IsType<FrameTimingSummary>(recorder.ReadSummary());

        // A pending reservation or an unwritten sequence would invalidate the read.
        Assert.True(after.ReadValidated);
        Assert.Equal(0, after.DroppedRecords);
        Assert.Equal<FrameTimingRecord>(stopped.Records, after.Records);
    }

    [Theory]
    [InlineData(144, 60)]
    [InlineData(240, 60)]
    [InlineData(60, 300)]
    public async Task TimedCapacityRetainsAFullRepresentativeDxgiRun(int cyclesPerSecond, int durationSeconds)
    {
        var clock = new CycleClock(cyclesPerSecond);
        var recorder = new FrameTimingRecorder(capacity: 32, captureClock: clock);
        var options = ManualOptions with { Duration = TimeSpan.FromSeconds(durationSeconds) };
        var cycles = cyclesPerSecond * durationSeconds;
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(options, out var error, expectedCyclesPerSecond: cyclesPerSecond), error);
        var status = Assert.IsType<FrameTimingCaptureStatus>(recorder.CaptureStatus);
        var deadline = Assert.IsType<long>(status.DeadlineTick);

        for (var cycle = 0; cycle < cycles; cycle++)
        {
            clock.SetTimestamp(status.StartTick + (cycle * TicksPerCycle));
            RecordSimpleDxgiCycle(recorder);
        }

        clock.SetTimestamp(deadline);
        // Stop observes the already-due deadline even if the timer worker has not woken yet.
        recorder.StopCapture();

        var frozen = await WaitForFrozenAsync(recorder);
        Assert.Equal(FrameTimingCaptureStopReason.Deadline, frozen.StopReason);
        Assert.Equal(status.StartTick, frozen.Summary.RetainedFromTick);
        Assert.Equal(deadline, frozen.Summary.CutoffTick);
        Assert.Equal(cycles * SimpleDxgiRecordsPerCycle, frozen.Summary.Records.Count);
        Assert.True(frozen.Summary.CoverageComplete);
        Assert.Empty(frozen.Recovery.Operations);
        Assert.Equal(recorder.GetCaptureCapacity(options.Duration, cyclesPerSecond), frozen.Summary.Capacity);
        Assert.InRange(frozen.Summary.Capacity, FrameTimingCaptureLimits.DefaultRecords + 1, FrameTimingCaptureLimits.MaximumRecords);
        Assert.All(frozen.Summary.Cadence.Where(series => series.Source is FrameTimingSource.FrameworkUpdate or
                          FrameTimingSource.KernelPresent or FrameTimingSource.DxgiPresent),
                   series => Assert.Equal(cycles - 1, series.Intervals.Length));
    }

    [Theory]
    [InlineData(60, false)]
    [InlineData(120, true)]
    public async Task GameFallbackWithObservationAndFrameworkReacquisitionStopsAtDeadlineOrCapacity(int seconds, bool reachesCapacity)
    {
        const int cyclesPerSecond = 144;
        var cycles = seconds * cyclesPerSecond;
        var clock = new CycleClock(cyclesPerSecond);
        var recorder = new FrameTimingRecorder(capacity: 32, captureClock: clock);
        var options = ManualOptions with { Duration = TimeSpan.FromSeconds(seconds) };
        var events = new ReShadeEventAdmission(ReShadeHandlingMode.Default);
        for (var strike = 1; strike <= 2; strike++)
        {
            // Qualify, then miss a selected delivery. Two strikes keep observation on the game route.
            Assert.False(events.BeginFrame(1, 1));
            events.Publish();
            events.ExecuteCommandList(2);
            events.Present(2, 3, 1, true);
            events.RuntimeEvent(4, 2, 1);
            events.EndFrame(true);
            Assert.True(events.BeginFrame(1, 1));
            events.Publish();
            Assert.Equal(strike, events.EndFrame(true).Strike);
        }

        recorder.SetRoute(new(SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Game, RouteReason.Disabled, 2));
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(options, out var error), error);
        var status = Assert.IsType<FrameTimingCaptureStatus>(recorder.CaptureStatus);
        for (var cycle = 0; cycle < cycles; cycle++)
        {
            clock.SetTimestamp(status.StartTick + (cycle * TicksPerCycle));
            RecordCycle(recorder, events);
        }

        clock.SetTimestamp(status.DeadlineTick!.Value);
        recorder.StopCapture();
        var frozen = await WaitForFrozenAsync(recorder);
        if (reachesCapacity)
        {
            Assert.Equal(FrameTimingCaptureStopReason.Capacity, frozen.StopReason);
            Assert.Equal(FrameTimingCaptureLimits.MaximumRecords, frozen.Summary.Records.Count);
            Assert.True(frozen.Summary.CutoffTick < status.DeadlineTick.Value);
            return;
        }

        Assert.Equal(FrameTimingCaptureStopReason.Deadline, frozen.StopReason);
        Assert.Equal(39 * cycles, frozen.Summary.Records.Count);
        Assert.Equal(cycles * FrameTimingCaptureLimits.PlanningRecordsPerCycle, frozen.Summary.Capacity);
        Assert.True(frozen.Summary.Capacity > frozen.Summary.Records.Count);
        Assert.True(frozen.Summary.CoverageComplete);
        Assert.Empty(frozen.Recovery.Operations);
        var range = FrameTimingRange.Create(frozen.Summary, status.StartTick, status.DeadlineTick.Value, cyclesPerSecond, null, TestContext.Current.CancellationToken);
        Assert.Equal(cycles, range.Presentation.Deliveries);
        Assert.Equal(cycles, range.Presentation.Admissions);
        Assert.Equal((RouteReason.Disabled, cycles), Assert.Single(range.Presentation.Fallbacks));
        Assert.Equal(cycles, frozen.Summary.Records.Count(static r => r.Role == FrameTimingRole.Observation && r.Kind == FrameTimingRecordKind.Cadence));
        Assert.Equal(cycles, frozen.Summary.Records.Count(static r => r.Role == FrameTimingRole.Correlation && r.Kind == FrameTimingRecordKind.Cadence));
        Assert.All(frozen.Summary.Records.Where(static r => r.Span == FrameTimingSpan.CaptureReplayEntry),
                   static r => Assert.Equal(FrameTimingSource.GameOverlay, r.Source));
    }

    [Fact]
    public async Task RepresentativeCycleRoundTripsWithDistinctTicksAndPairedRendererOutcome()
    {
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 128, captureClock: new AdvancingClock());
        var directory = Directory.CreateTempSubdirectory("dalamud-frame-cycle-");
        var path = Path.Combine(directory.FullName, "cycle.frametime");
        try
        {
            Assert.True(recorder.SetEnabled(true));
            Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
            RecordSimpleDxgiCycle(recorder);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            FrameTimingCaptureFile.Write(path, frozen);
            var saved = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
            Assert.Empty(saved.Recovery.Operations);
            var entry = Assert.Single(saved.Summary.Records, row => row.Span == FrameTimingSpan.CaptureReplayEntry);
            var replay = Assert.Single(saved.Summary.Records, row => row.Span == FrameTimingSpan.MainReplay);
            Assert.True(entry.StartTick < replay.StartTick);
            Assert.Equal(FrameTimingOutcome.Completed, entry.Outcome);
            Assert.Equal(replay.OperationId, entry.ReplayParentId);
            Assert.Equal(replay.SnapshotId, entry.SnapshotId);
        }
        finally
        {
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData((int)FrameTimingSource.GameOverlay)]
    [InlineData((int)FrameTimingSource.ReShadePresent)]
    [InlineData((int)FrameTimingSource.ReShadeLatePresent)]
    [InlineData((int)FrameTimingSource.None)]
    public async Task InspectionKeepsRendererAttributionWhenNoParentRowWasCaptured(int source)
    {
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 32, captureClock: new AdvancingClock());
        var directory = Directory.CreateTempSubdirectory("dalamud-frame-attribution-");
        try
        {
            Assert.True(recorder.SetEnabled(true));
            var expected = (FrameTimingSource)source;
            var parent = expected == FrameTimingSource.None
                             ? default
                             : recorder.Begin(expected, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw);
            Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
            FrameTimingActiveCapture.Replay entry;
            using (var observation = recorder.BeginCapturePoint())
                entry = observation.RecordReplay(default, observation.SampleReplayEntryTick(), parent);
            Assert.True(recorder.StopCapture());
            entry.CompleteIndependent(FrameTimingOutcome.Completed);
            parent.End();

            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(FrameTimingSpan.CaptureReplayEntry, Assert.Single(frozen.Summary.Records).Span);
            var path = Path.Combine(directory.FullName, "shared.frametime");
            FrameTimingCaptureFile.Write(path, frozen, sanitize: true);
            var inspected = FrameTimingCaptureComparison.Inspect(path, TestContext.Current.CancellationToken);
            Assert.Null(inspected.Metadata.Details);
            var operation = Assert.Single(inspected.Metadata.Recovery.Operations);
            Assert.Equal(expected, operation.Source);
            Assert.Equal(expected != FrameTimingSource.None, operation.ParentOperationId.HasValue);
        }
        finally
        {
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FrozenBlocksShareOnlyTheDetachedCaptureArray()
    {
        var records = new FrameTimingRecord[1025];
        for (var i = 0; i < records.Length; i++)
            records[i] = Entry(i + 1, 1);

        // Ordinary input remains caller-owned. The capture path explicitly transfers its private array.
        var copied = FrameTimingCaptureSummary.Create(1, 1, 10, 1000, records.Length, 0, 0, true, records);
        records[0] = Entry(1, 2);
        Assert.Equal(1, copied.Records[0].StartTick);
        var owned = (FrameTimingRecord[])records.Clone();
        var frozen = FrameTimingCaptureSummary.CreateOwned(
            1, 1, 10, 1000, owned.Length, 0, 0, true, owned, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, frozen.Records.Blocks.Length);
        Assert.True(frozen.Records.Blocks[0].Equals((ReadOnlyMemory<FrameTimingRecord>)owned.AsMemory(0, 512)));
        Assert.True(frozen.Records.Blocks[2].Equals((ReadOnlyMemory<FrameTimingRecord>)owned.AsMemory(1024, 1)));
        Assert.Equal(2, frozen.Records[1024].StartTick);

        var live = FrameTimingHistory.Create(owned, frozen.Records, 1000);
        Assert.False(live.Blocks[0].Equals(frozen.Records.Blocks[0]));
        Assert.Same(live, FrameTimingHistory.Create(owned, live, 1000));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => FrameTimingHistory.TakeOwnership(records, canceled.Token));
    }

    [Fact]
    public void TimedSizingKeepsShortCapturesSmallAndDoesNotIncreaseWithoutBound()
    {
        // Avoid adding a second memory cost per slot on top of the new route evidence.
        Assert.True(Unsafe.SizeOf<FrameTimingRecord>() <= 144);
        var recorder = new FrameTimingRecorder();
        Assert.Equal(FrameTimingCaptureLimits.DefaultRecords, recorder.GetCaptureCapacity(null));
        Assert.Equal(FrameTimingCaptureLimits.DefaultRecords, recorder.GetCaptureCapacity(null, expectedCyclesPerSecond: 240));
        Assert.Equal(FrameTimingCaptureLimits.DefaultRecords, recorder.GetCaptureCapacity(TimeSpan.FromSeconds(5)));
        Assert.Equal(362_880, recorder.GetCaptureCapacity(TimeSpan.FromSeconds(60)));
        Assert.Equal(604_800, recorder.GetCaptureCapacity(TimeSpan.FromSeconds(60), expectedCyclesPerSecond: 240));
        Assert.Equal(FrameTimingCaptureLimits.MaximumRecords, recorder.GetCaptureCapacity(TimeSpan.FromDays(1)));
        Assert.Equal(8, new FrameTimingRecorder(captureCapacity: 8).GetCaptureCapacity(TimeSpan.FromMinutes(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamedCallbackDoesNotChargeCaptureCadencePublicationToElapsedWork(bool capturing)
    {
        var clock = new PublicationDelayClock();
        var recorder = new FrameTimingRecorder(capacity: 8, captureCapacity: 1, captureClock: clock);
        try
        {
            Assert.True(recorder.SetEnabled(true));
            if (capturing)
                Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);

            clock.Now = 2000;
            // A one-record capture reaches capacity while publishing its first cadence row.
            clock.ReadsUntilDelay = capturing ? 2 : 0;
            var root = recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _);
            clock.Now += 3;
            root.End();
            clock.Now++;

            var records = Assert.IsType<FrameTimingSummary>(recorder.ReadSummary()).Records;
            var cadence = Assert.Single(records, row => row.Kind == FrameTimingRecordKind.Cadence);
            var elapsed = Assert.Single(records, row => row.Kind == FrameTimingRecordKind.Elapsed);
            Assert.Equal(cadence.OperationId, elapsed.OperationId);
            Assert.Equal(2000, cadence.StartTick);
            Assert.Equal(capturing ? 2020 : 2000, elapsed.StartTick);
            Assert.Equal(3, elapsed.EndTick - elapsed.StartTick);
        }
        finally
        {
            recorder.Shutdown();
        }
    }

    [Fact]
    public async Task ElapsedWorkAndFinalizationTickExcludeCaptureSetupAndPublication()
    {
        foreach (var capturing in new[] { false, true })
        {
            var clock = new PublicationDelayClock();
            var recorder = new FrameTimingRecorder(capacity: 8, captureClock: clock);
            Assert.True(recorder.SetEnabled(true));
            var step = recorder.Begin(FrameTimingSpan.Step, out var root);
            var session = root.Session;
            var capture = new FrameTimingActiveCapture(1, ManualOptions, session.Id, 1, clock);
            if (capturing)
                Assert.True(session.TryAttachCapture(capture));

            clock.Now = 2000;
            // The child must arm the attached capture before sampling the elapsed start.
            clock.ReadsUntilDelay = capturing ? 1 : 0;
            var finalize = step.Begin(FrameTimingSpan.UiFinalize);
            Assert.False(capture.HasWriters);
            clock.Now += 3;
            // The terminal elapsed row takes another 20 ms to publish after the end sample.
            clock.ReadsUntilDelay = capturing ? 2 : 0;
            var finalized = finalize.End();
            var snapshot = step.CreateSnapshot(finalized);
            Assert.Equal(capturing ? 2043 : 2003, clock.Now);
            Assert.Equal(capturing ? 2023 : 2003, finalized);
            Assert.Equal(finalized, snapshot.RenderedTick);
            Assert.False(capture.HasWriters);
            clock.Now++;
            step.End();
            clock.Now++;

            var live = Assert.IsType<FrameTimingSummary>(recorder.ReadSummary());
            var elapsed = Assert.Single(live.Records, row => row.Span == FrameTimingSpan.UiFinalize);
            Assert.Equal(3, elapsed.EndTick - elapsed.StartTick);
            Assert.Equal(finalized, elapsed.EndTick);
            if (capturing)
            {
                var frozen = await capture.FinalizeAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                Assert.True(frozen.Summary.CoverageComplete);
                Assert.Equal(elapsed, Assert.Single(frozen.Summary.Records));
            }
        }
    }

    [Fact]
    public async Task CapturedCallbackRoundTripsDistinctCadenceAndElapsedStartTicks()
    {
        var recorder = new FrameTimingRecorder(capacity: 8, captureCapacity: 8, captureClock: new CaptureClock());
        var directory = Directory.CreateTempSubdirectory("frametime-callback-");
        try
        {
            Assert.True(recorder.SetEnabled(true));
            Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
            recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _).End();
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            var cadence = Assert.Single(frozen.Summary.Records, row => row.Kind == FrameTimingRecordKind.Cadence);
            var elapsed = Assert.Single(frozen.Summary.Records, row => row.Kind == FrameTimingRecordKind.Elapsed);
            Assert.Equal(cadence.OperationId, elapsed.OperationId);
            Assert.True(cadence.StartTick < elapsed.StartTick);

            var path = Path.Combine(directory.FullName, "callback.frametime");
            FrameTimingCaptureFile.Write(path, frozen);
            var imported = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken);
            Assert.Equal(FrameTimingCaptureFile.CollectorVersion, imported.CollectorVersion);
            Assert.False(imported.HasReducedCollectorValidation);
            Assert.Equal<FrameTimingRecord>(frozen.Summary.Records, imported.Capture.Summary.Records);
        }
        finally
        {
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapacityFreezeOnlyCountsUnresolvedPublications(bool holdUnpublished)
    {
        var clock = new CaptureClock();
        var capture = new FrameTimingActiveCapture(1, ManualOptions, 1, 2, clock);
        capture.Arm();
        var first = capture.BeginWrite();
        var firstTick = clock.GetTimestamp();
        Assert.True(first.Add(Entry(1, firstTick)));
        first.Dispose();

        var unpublished = holdUnpublished ? capture.BeginWrite() : default;
        var last = capture.BeginWrite();
        try
        {
            var lastTick = clock.GetTimestamp();
            Assert.True(last.Add(Entry(2, lastTick)));

            // Freeze at the accepted capacity stop before the final writer scope disposes.
            var frozen = await capture.FinalizeAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(FrameTimingCaptureStopReason.Capacity, frozen.StopReason);
            Assert.Equal(lastTick + 1, frozen.Summary.CutoffTick);
            Assert.Equal(0, frozen.Summary.DroppedRecords);
            Assert.Equal(0, frozen.Summary.UnreadRecords);
            Assert.Equal(!holdUnpublished, frozen.Summary.ReadValidated);
            Assert.Equal(!holdUnpublished, frozen.Summary.CoverageComplete);
            var cadence = frozen.Summary.Cadence.Single(series => series.Source == FrameTimingSource.DxgiPresent);
            Assert.Equal(2, cadence.Entries.Length);
            if (holdUnpublished)
                Assert.Empty(cadence.Intervals);
            else
                Assert.Equal(new FrameTimingInterval(firstTick, lastTick), Assert.Single(cadence.Intervals));

            last.Dispose();
            Assert.Equal(holdUnpublished, capture.HasWriters);
        }
        finally
        {
            last.Dispose();
            unpublished.Dispose();
        }
    }

    [Fact]
    public async Task LaterManualStopFinishesAtThePublishedCapacityBoundary()
    {
        var clock = new CaptureClock();
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        var timeout = TimeSpan.FromSeconds(10);
        var capture = new FrameTimingActiveCapture(1, ManualOptions, 1, 2, clock, afterCapacityPublication: () =>
        {
            published.SetResult();
            Assert.True(resume.Wait(timeout));
        });
        capture.Arm();
        var first = capture.BeginWrite();
        Assert.True(first.Add(Entry(1, clock.GetTimestamp())));
        first.Dispose();
        var finalizing = capture.FinalizeAsync();

        var publisher = Task.Factory.StartNew(() =>
        {
            var last = capture.BeginWrite();
            try
            {
                clock.SetTimestamp(1059);
                Assert.True(last.Add(Entry(2, clock.GetTimestamp())));
            }
            finally
            {
                last.Dispose();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await published.Task.WaitAsync(timeout, TestContext.Current.CancellationToken);
            Assert.False(finalizing.IsCompleted);
            clock.SetTimestamp(1199);
            var manualAccepted = capture.RequestStop(clock.GetTimestamp(), FrameTimingCaptureStopReason.Manual);

            var frozen = await finalizing.WaitAsync(timeout, TestContext.Current.CancellationToken);
            Assert.Equal(FrameTimingCaptureStopReason.Capacity, frozen.StopReason);
            Assert.Equal(1061, frozen.Summary.CutoffTick);
            Assert.Equal(2, frozen.Summary.Records.Count);
            Assert.Equal(0, frozen.Summary.DroppedRecords);
            Assert.Equal(0, frozen.Summary.UnreadRecords);
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.False(manualAccepted);
            Assert.False(publisher.IsCompleted);
        }
        finally
        {
            resume.Set();
            await publisher.WaitAsync(timeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task CapacityTickSharedByLaterLiveEntriesDoesNotClaimCompleteCoverage()
    {
        var clock = new CycleClock(1);
        var recorder = new FrameTimingRecorder(captureCapacity: 1, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
        var tick = clock.GetTimestamp();
        var first = recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        var later = recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        later.End();
        first.End();

        clock.SetTimestamp(tick + 1);
        var live = recorder.ReadSummary()!.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal<long>([tick, tick], live.Entries.Select(entry => entry.StartTick));

        var frozen = await WaitForFrozenAsync(recorder);
        Assert.Equal(FrameTimingCaptureStopReason.Capacity, frozen.StopReason);
        Assert.Equal(tick + 1, frozen.Summary.CutoffTick);
        Assert.Equal(tick, Assert.Single(frozen.Summary.Records).StartTick);
        Assert.Equal(0, frozen.Summary.DroppedRecords);
        Assert.Equal(0, frozen.Summary.UnreadRecords);
        Assert.False(frozen.Summary.ReadValidated);
        Assert.False(frozen.Summary.CoverageComplete);
    }

    [Fact]
    public async Task DeadlinePrecedesALaterCapacityCutoffWithoutLosingTheFinalRecord()
    {
        var clock = new CaptureClock();
        var options = ManualOptions with { Duration = TimeSpan.FromMilliseconds(100) };
        var capture = new FrameTimingActiveCapture(1, options, 1, 1, clock);
        capture.Arm();
        var deadline = Assert.IsType<long>(capture.Status.DeadlineTick);
        var last = capture.BeginWrite(observedPointTick: deadline - 1);
        try
        {
            clock.SetTimestamp(deadline + 20);
            Assert.True(last.Add(Entry(1, deadline - 1)));

            var frozen = await capture.FinalizeAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(FrameTimingCaptureStopReason.Deadline, frozen.StopReason);
            Assert.Equal(deadline, frozen.Summary.CutoffTick);
            Assert.Equal(deadline - 1, Assert.Single(frozen.Summary.Records).EndTick);
            Assert.True(frozen.Summary.CoverageComplete);
        }
        finally
        {
            last.Dispose();
        }
    }

    [Fact]
    public async Task CapacityObservationDisposeDoesNotReleaseAnotherWriter()
    {
        var recorder = new FrameTimingRecorder(captureCapacity: 1, captureClock: new CaptureClock());
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
        using (var pending = recorder.BeginCapturePoint())
        {
            Assert.True(pending.IsActive);
            using (var completed = recorder.BeginCapturePoint())
                Assert.True(completed.Record(FrameTimingSpan.CaptureMonitorActivity));

            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(FrameTimingCaptureStopReason.Capacity, frozen.StopReason);
            Assert.False(frozen.Summary.ReadValidated);
            Assert.False(recorder.TryStartCapture(ManualOptions, out _));
        }

        Assert.True(recorder.TryStartCapture(ManualOptions, out error), error);
        Assert.True(recorder.SetEnabled(false));
        await WaitForFrozenAsync(recorder);
    }

    private static FrameTimingRecord Entry(long id, long tick) =>
        new(id, tick, tick, 1, FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence);

    private static void RecordSimpleDxgiCycle(FrameTimingRecorder recorder) => RecordCycle(recorder, null);

    private static void RecordCycle(FrameTimingRecorder recorder, ReShadeEventAdmission? events)
    {
        // Preserve the original 34-row DXGI baseline and exercise the busiest game fallback separately.
        var update = recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        update.Begin(FrameTimingSpan.FrameworkManagedTick).End();
        update.Begin(FrameTimingSpan.FrameworkGuard).End();
        update.Begin(FrameTimingSpan.FrameworkNativeUpdate).End();
        update.End();

        var kernel = recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
        kernel.Begin(FrameTimingSpan.KernelStepAdmission).End();
        events?.BeginFrame(1, 1);
        var step = kernel.Begin(FrameTimingSpan.Step);
        step.Begin(FrameTimingSpan.UiBuild).End();
        var finalized = step.Begin(FrameTimingSpan.UiFinalize).End();
        step.Begin(FrameTimingSpan.StepDeviceGuard).End();
        step.Begin(FrameTimingSpan.StepWriterGuard).End();
        step.Begin(FrameTimingSpan.Platform).End();
        step.Begin(FrameTimingSpan.SnapshotCopy).End();
        step.Begin(FrameTimingSpan.SecondaryWork).End();
        step.Begin(FrameTimingSpan.Retirement).End();
        var snapshot = step.CreateSnapshot(finalized);
        step.RecordPublication(snapshot);
        step.End();
        var overlay = recorder.Begin(
            events == null ? FrameTimingSource.DxgiPresent : FrameTimingSource.GameOverlay, FrameTimingSpan.OverlayCallback,
            out _, events == null ? FrameTimingRole.Unknown : FrameTimingRole.Draw);
        if (events != null)
            overlay.RecordPoint(FrameTimingSpan.MainDelivery, FrameTimingTarget.Display);
        var admission = overlay.Begin(FrameTimingSpan.MainAdmission);
        if (events == null)
            overlay.Begin(FrameTimingSpan.MainFrameworkGuard).End();
        overlay.Begin(FrameTimingSpan.MainRenderGuard).End();
        admission.End();
        overlay.RecordPoint(FrameTimingSpan.MainReadyAttempt, FrameTimingTarget.Display);
        overlay.Begin(FrameTimingSpan.MainPreQueue).End();
        var render = overlay.Begin(FrameTimingSpan.MainRender);
        render.Begin(FrameTimingSpan.ReplayDeviceGuard).End();
        render.Begin(FrameTimingSpan.ReplayRenderGuard).End();
        render.Begin(FrameTimingSpan.ReplayReaderGuard).End();
        FrameTimingActiveCapture.Replay entry;
        long entryTick;
        using (var observation = recorder.BeginCapturePoint())
        {
            entryTick = observation.IsActive ? observation.SampleReplayEntryTick() : render.SampleReplayEntryTick(snapshot);
            entry = observation.RecordReplay(snapshot, entryTick, render);
        }

        render.Begin(FrameTimingSpan.MainReplay).EndReplay(entry, snapshot, entryTick, FrameTimingOutcome.Completed);
        render.End();
        overlay.Begin(FrameTimingSpan.MainPostQueue).End();
        if (events == null)
            overlay.Begin(FrameTimingSpan.DxgiNativePresent).End();
        overlay.End(target: FrameTimingTarget.Display);

        var native = kernel.Begin(FrameTimingSpan.KernelNativePresent);
        if (events != null)
        {
            events.Publish();
            events.ExecuteCommandList(2);
            events.ExecuteCommandList(2);
            var present = recorder.Begin(FrameTimingSource.ReShadePresent, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Correlation);
            events.Present(2, 3, 1, true);
            present.End(FrameTimingOutcome.Skipped, FrameTimingTarget.Display);
            var late = recorder.Begin(FrameTimingSource.ReShadeLatePresent, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Observation);
            events.RuntimeEvent(4, 2, 1);
            if (events.Deliveries == 1)
                late.RecordPoint(FrameTimingSpan.MainDelivery, FrameTimingTarget.Display);
            late.End(FrameTimingOutcome.Skipped, FrameTimingTarget.Display);
        }

        native.End();
        if (events != null)
        {
            kernel.Begin(FrameTimingSpan.FrameworkReacquisition).End();
            events.EndFrame(true);
        }

        kernel.End();
    }

    private static async Task<FrameTimingFrozenCapture> WaitForFrozenAsync(FrameTimingRecorder recorder)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (recorder.CaptureStatus is not null)
            await Task.Delay(5, timeout.Token);

        Assert.Null(recorder.CaptureError);
        return Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
    }

    private sealed class CaptureClock : TimeProvider
    {
        private long tick = 1000;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Interlocked.Increment(ref this.tick);

        internal void SetTimestamp(long value) => Volatile.Write(ref this.tick, value);
    }

    private sealed class PublicationDelayClock : TimeProvider
    {
        public override long TimestampFrequency => 1000;

        internal long Now { get; set; } = 1000;

        internal int ReadsUntilDelay { get; set; }

        public override long GetTimestamp()
        {
            if (this.ReadsUntilDelay > 0 && --this.ReadsUntilDelay == 0)
                this.Now += 20;

            return this.Now;
        }
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private long reads;

        public override long TimestampFrequency => 1000;

        internal long Reads => Volatile.Read(ref this.reads);

        public override long GetTimestamp() => 1000 + Interlocked.Increment(ref this.reads);
    }

    private sealed class CycleClock(int cyclesPerSecond) : TimeProvider
    {
        private long tick = 1000;

        public override long TimestampFrequency => (long)cyclesPerSecond * TicksPerCycle;

        public override long GetTimestamp() => Volatile.Read(ref this.tick);

        internal void SetTimestamp(long value) => Volatile.Write(ref this.tick, value);
    }
}
