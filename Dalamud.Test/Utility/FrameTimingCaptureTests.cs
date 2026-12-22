using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public partial class FrameTimingCaptureTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly FrameTimingCaptureOptions ManualOptions = new(
        TimeSpan.Zero, null, new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("fixture", "test", false));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VisibleControlsObservationCountsAsPendingBeforeSampling(bool pauseThroughCutoff)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 16, captureClock: clock);
        var controls = new FrameTimingCaptureControls(recorder);
        controls.Initialize(debugMenuOpen: true);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);

        clock.AdvanceTo(1100);
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        var observer = Task.Factory.StartNew(() =>
        {
            var step = recorder.Begin(FrameTimingSpan.Step, out _);
            var captureId = step.CaptureObservationId;
            var visible = controls.State;
            Assert.True(FrameTimingCaptureControls.IsVisible(visible));
            CaptureClock.AfterNextTimestamp(() =>
            {
                sampled.SetResult();
                if (pauseThroughCutoff)
                    Assert.True(resume.Wait(Timeout));
            });
            try
            {
                return step.RecordVisibleControls(controls, visible, captureId);
            }
            finally
            {
                step.End();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await sampled.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            if (!pauseThroughCutoff)
                Assert.True(await observer.WaitAsync(Timeout, TestContext.Current.CancellationToken));

            clock.AdvanceTo(1200);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(1200, frozen.Summary.CutoffTick);
            Assert.Equal(!pauseThroughCutoff, frozen.Summary.CoverageComplete);
            Assert.Equal(!pauseThroughCutoff, frozen.LeadInCoverageComplete);
            Assert.Equal(pauseThroughCutoff ? FrameTimingCaptureQualificationStatus.Unknown : FrameTimingCaptureQualificationStatus.Affected,
                         frozen.Qualification.Status);
            if (pauseThroughCutoff)
            {
                Assert.False(observer.IsCompleted);
                Assert.DoesNotContain(frozen.Summary.Records, record => record.Span == FrameTimingSpan.CaptureControlsVisible);
                resume.Set();
                await observer.WaitAsync(Timeout, TestContext.Current.CancellationToken);
                Assert.Same(frozen, recorder.FrozenCapture);
                Assert.DoesNotContain(frozen.Summary.Records, record => record.Span == FrameTimingSpan.CaptureControlsVisible);
            }
            else
            {
                var evidence = Assert.Single(frozen.Summary.Records, record => record.Span == FrameTimingSpan.CaptureControlsVisible);
                Assert.Equal(1100, evidence.StartTick);
            }
        }
        finally
        {
            resume.Set();
            await observer.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true, 1050, 11000, true)]
    [InlineData(true, 1050, 11001, true)]
    [InlineData(true, 1000, 11001, false)]
    [InlineData(false, 1050, 11001, false)]
    public async Task TransitionConfirmedAtOrAfterDeadlineRetainsOnlyProvenVisibility(
        bool initiallyVisible, int beforeTick, int confirmationTick, bool affected)
    {
        var timerInstalling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var installTimer = new ManualResetEventSlim(false);
        var clock = new CaptureClock(() =>
        {
            timerInstalling.SetResult();
            Assert.True(installTimer.Wait(Timeout));
        });
        var recorder = new FrameTimingRecorder(captureCapacity: 16, captureClock: clock);
        var controls = new FrameTimingCaptureControls(recorder);
        controls.Initialize(debugMenuOpen: initiallyVisible);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Duration = TimeSpan.FromSeconds(10) }, out var error), error);

        try
        {
            // Let the transition commit before the deadline worker can stop and copy the capture.
            // Keep the gate alive until the timer worker reaches it.
            await timerInstalling.Task.WaitAsync(Timeout, CancellationToken.None);
            clock.AdvanceTo(beforeTick);
            CaptureClock.BeforeNextTimestamp(DelayConfirmation);
            controls.SetDebugMenuOpen(!initiallyVisible);
            Assert.Equal(!initiallyVisible, controls.IsDebugMenuOpen);
            Assert.Equal(confirmationTick, clock.GetTimestamp());
            installTimer.Set();

            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(FrameTimingCaptureStopReason.Deadline, frozen.StopReason);
            Assert.Equal(11000, frozen.Summary.CutoffTick);
            Assert.False(frozen.LeadInCoverageComplete);
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.Equal(affected ? FrameTimingCaptureQualificationStatus.Affected : FrameTimingCaptureQualificationStatus.Unknown,
                         frozen.Qualification.Status);
            Assert.Null(frozen.Qualification.ObservedCloseTick);
            if (affected)
            {
                var proof = Assert.Single(frozen.Summary.Records);
                Assert.Equal(FrameTimingSpan.CaptureControlsVisible, proof.Span);
                Assert.Equal(beforeTick, proof.StartTick);
            }
            else
            {
                Assert.Empty(frozen.Summary.Records);
            }

            var directory = Directory.CreateTempSubdirectory("DalamudDelayedControls");
            var path = Path.Combine(directory.FullName, "capture.frametime");
            try
            {
                FrameTimingCaptureFile.Write(path, frozen);
                Assert.Equal(frozen.Qualification, FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture.Qualification);
            }
            finally
            {
                File.Delete(path);
                directory.Delete();
            }
        }
        finally
        {
            installTimer.Set();
        }

        void DelayConfirmation()
        {
            if (controls.IsDebugMenuOpen == initiallyVisible)
                CaptureClock.BeforeNextTimestamp(DelayConfirmation);
            else
                clock.AdvanceTo(confirmationTick);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopOrDeadlineFreezesWhileAnUpdateIsStillInFlight(bool timed)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 32, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Duration = timed ? TimeSpan.FromSeconds(60) : null }, out var error), error);
        var startTick = recorder.CaptureStatus!.Value.StartTick;
        clock.AdvanceTo(startTick + 1000);
        CompleteUpdate(recorder, clock);
        clock.AdvanceTo(startTick + 17000);
        CompleteUpdate(recorder, clock);

        clock.AdvanceTo(startTick + 58000);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var held = Task.Factory.StartNew(() =>
        {
            var update = BeginUpdate(recorder, out _);
            entered.TrySetResult();
            if (!release.Wait(Timeout))
                throw new TimeoutException();

            return update.End();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await entered.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(startTick + 60000);
            if (!timed)
                Assert.True(recorder.StopCapture());

            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(timed ? FrameTimingCaptureStopReason.Deadline : FrameTimingCaptureStopReason.Manual, frozen.StopReason);
            Assert.Equal(startTick + 60000, frozen.Summary.CutoffTick);
            var range = FrameTimingRange.Create(frozen.Summary, startTick, frozen.Summary.CutoffTick, 60, null, TestContext.Current.CancellationToken);
            var cadence = range.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
            Assert.Equal(2, cadence.Samples.Statistics.Count);
            Assert.Equal(2, cadence.Samples.Statistics.OverBudget);
            Assert.Equal(2000, cadence.TrailingGapMilliseconds);
            Assert.True(cadence.TrailingGapIsLowerBound);
            Assert.Equal(2, frozen.Summary.Records.Count(record => record.Kind == FrameTimingRecordKind.Elapsed));
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.False(held.IsCompleted);

            clock.AdvanceTo(startTick + 61000);
            release.Set();
            Assert.Equal(startTick + 61000, await held.WaitAsync(Timeout, TestContext.Current.CancellationToken));
            Assert.Same(frozen, recorder.FrozenCapture);
            Assert.Equal(5, frozen.Summary.Records.Length);
            Assert.True(frozen.Summary.CoverageComplete);
        }
        finally
        {
            release.Set();
            await held.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TimedExportPublishesAndReopensWhileCallbackRemainsBlocked(bool rendering, bool sanitize)
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-recovery-");
        var path = Path.Combine(directory.FullName, "blocked.frametime");
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 32, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        var timed = ManualOptions with
        {
            Duration = TimeSpan.FromSeconds(60),
            Details = sanitize ? DetailGroup.Core : DetailGroup.None,
            Sanitize = sanitize,
        };
        Assert.True(recorder.TryStartCapture(timed, out var error, automaticExportPath: path), error);
        var start = recorder.CaptureStatus!.Value.StartTick;
        var source = rendering ? FrameTimingSource.DxgiPresent : FrameTimingSource.FrameworkUpdate;
        var span = rendering ? FrameTimingSpan.OverlayCallback : FrameTimingSpan.FrameworkUpdate;
        clock.AdvanceTo(start + 1000);
        var firstThread = Environment.CurrentManagedThreadId;
        recorder.Begin(source, span, out _).End();
        clock.AdvanceTo(start + 58000);
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var held = Task.Factory.StartNew(() =>
        {
            var root = recorder.Begin(source, span, out _);
            if (rendering && sanitize)
                _ = root.CreateSnapshot(start + 10); // An earlier snapshot that never entered the capture.
            var snapshot = rendering ? root.CreateSnapshot(start + 500) : default;
            var entry = rendering ? RecordEntry(recorder, root, snapshot) : default;
            var detail = rendering && sanitize ? FrameTimingDetail.BeginReplay(entry, snapshot) : default;
            var replay = rendering ? root.Begin(FrameTimingSpan.MainReplay) : default;
            // Without a local detail scope these probes would fall back to another test's singleton recorder.
            var child = default(DetailScope);
            if (sanitize)
            {
                child = rendering
                            ? FrameTimingDetail.Begin(DetailPhase.CustomCallback, DetailGroup.Renderer, DetailPass.Direct, target: 0x12345678)
                            : FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, new("Freeze probe Ω", 710));
            }

            entered.SetResult(Environment.CurrentManagedThreadId);
            if (!release.Wait(Timeout + Timeout))
                throw new TimeoutException("Test cleanup did not release the blocked callback.");
            child.End();
            if (rendering)
                replay.EndReplay(entry, snapshot, start + 58000, FrameTimingOutcome.Completed, detail);
            root.End();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            // Reach the export deadline before cleanup can remove the destination.
            var thread = await entered.Task.WaitAsync(Timeout, CancellationToken.None);
            clock.AdvanceTo(start + 60000);
            using var timeout = new CancellationTokenSource(Timeout);
            while (recorder.AutomaticExport is not { IsCompleted: true })
                await Task.Delay(5, timeout.Token);

            Assert.Null(recorder.AutomaticExport.Error);
            var frozen = await WaitForFrozenAsync(recorder);
            var document = FrameTimingCaptureFile.Read(path, timeout.Token);
            Assert.Equal(sanitize, document.IsSanitized);
            var saved = document.Capture;
            Assert.Equal(FrameTimingCaptureStopReason.Deadline, saved.StopReason);
            Assert.Equal((sanitize ? 1 : start) + 60000, saved.Summary.CutoffTick);
            var savedThread = sanitize ? (thread < firstThread ? 1 : 2) : thread;
            if (sanitize)
            {
                var phase = rendering ? DetailPhase.CustomCallback : DetailPhase.PluginUpdateHandler;
                var original = Assert.Single(frozen.Details!.Records, row => row.Phase == phase);
                Assert.Equal(thread, original.ThreadId);
                Assert.Equal(rendering ? 2 : 0, original.SnapshotId);
                var child = Assert.Single(saved.Details!.Records, row => row.Phase == phase);
                Assert.Equal(savedThread, child.ThreadId);
                Assert.Equal(0, child.EndTick);
                Assert.Equal(DetailResult.Unknown, child.Result);
                Assert.Equal(2000, saved.Summary.CutoffTick - child.StartTick);
                var parent = Assert.Single(saved.Details.Records, row => row.Id == child.ParentId);
                Assert.Equal(rendering ? DetailPhase.MainReplay : DetailPhase.FrameworkUpdate, parent.Phase);
                Assert.Equal(child.SnapshotId, parent.SnapshotId);
                Assert.Equal(rendering ? 1 : 0, child.SnapshotId);
                Assert.Contains(saved.Recovery.Operations, operation => operation.OperationId == parent.Link);
                if (rendering)
                    Assert.Equal(1u, child.Target);
                else
                {
                    Assert.Equal(1, child.Owner);
                    Assert.Equal(new DetailOwner("Freeze probe Ω", 710), Assert.Single(frozen.Details.Owners));
                    Assert.Equal(new DetailOwner("Freeze probe Ω", 1), Assert.Single(saved.Details.Owners));
                }
            }
            else
            {
                Assert.Equal(frozen.Recovery, saved.Recovery);
            }

            var operations = saved.Recovery.Operations;
            Assert.Equal(rendering ? 2 : 1, operations.Length);
            var callback = Assert.Single(operations, operation => operation.Span == span);
            Assert.Equal(savedThread, callback.ThreadId);
            Assert.Equal(2000, callback.MillisecondsToCutoff);
            Assert.False(callback.CompletionUnknown);
            if (rendering)
            {
                var renderer = Assert.Single(operations, operation => operation.Span == FrameTimingSpan.CaptureReplayEntry);
                Assert.Equal(savedThread, renderer.ThreadId);
                Assert.Equal(callback.OperationId, renderer.ParentOperationId);
                Assert.Equal(1L, renderer.SnapshotId);
                Assert.False(renderer.CompletionUnknown);
            }

            var projection = FrameTimingCaptureComparison.Read(path, timeout.Token);
            Assert.Equal(saved.Recovery, projection.Metadata.Recovery);
            var cadence = Assert.Single(projection.Cadence, series => series.Source == source);
            Assert.Equal(2000, cadence.TrailingGapMilliseconds);
            Assert.True(cadence.TrailingGapIsLowerBound);
            Assert.Equal(1, cadence.Statistics.Count);
            Assert.Equal(1, cadence.Statistics.OverBudget);
            Assert.Equal(1, Assert.Single(projection.Phases).Statistics.Count);
            var bytes = File.ReadAllBytes(path);
            Assert.False(held.IsCompleted);
            release.Set();
            await held.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Same(frozen, recorder.FrozenCapture);
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Single(directory.GetFiles());
        }
        finally
        {
            release.Set();
            await held.WaitAsync(Timeout, CancellationToken.None);
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task IndependentReplayReturnIsPairedByInvocationAcrossRepeatedSnapshotAndDeadline()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 32, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        var snapshot = MakeSnapshot(recorder);
        var timed = ManualOptions with { Duration = TimeSpan.FromSeconds(60) };
        Assert.True(recorder.TryStartCapture(timed, out var error), error);
        var start = recorder.CaptureStatus!.Value.StartTick;
        var completed = RecordEntry(recorder, default, snapshot);
        completed.CompleteIndependent(FrameTimingOutcome.Completed);
        var failed = RecordEntry(recorder, default, snapshot);
        failed.CompleteIndependent(FrameTimingOutcome.Failed);
        var pending = RecordEntry(recorder, default, snapshot);
        clock.AdvanceTo(start + 60000);
        pending.CompleteIndependent(FrameTimingOutcome.Completed);
        var frozen = await WaitForFrozenAsync(recorder);
        var operation = Assert.Single(frozen.Recovery.Operations);
        Assert.Equal(snapshot.Id, operation.SnapshotId);
        Assert.Null(operation.ParentOperationId);
        Assert.Equal(60000, operation.MillisecondsToCutoff);
        Assert.False(operation.CompletionUnknown);
        Assert.Contains(frozen.Summary.Records, row => row.Outcome == FrameTimingOutcome.Completed);
        Assert.Contains(frozen.Summary.Records, row => row.Outcome == FrameTimingOutcome.Failed);
        Assert.Equal(operation.OperationId, Assert.Single(frozen.Summary.Records, row => row.Outcome == FrameTimingOutcome.Unknown).OperationId);
        recorder.Shutdown();

        static FrameTimingSnapshot MakeSnapshot(FrameTimingRecorder recorder)
        {
            var root = recorder.Begin(FrameTimingSpan.Step, out _);
            var snapshot = root.CreateSnapshot(recorder.CaptureNow);
            root.End();
            return snapshot;
        }
    }

    [Theory]
    [InlineData((int)FrameTimingCaptureStopReason.Disabled)]
    [InlineData((int)FrameTimingCaptureStopReason.Capacity)]
    public async Task CaptureTerminatesOnDisabledOrCapacity(int stopReason)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 2, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
        clock.AdvanceTo(clock.GetTimestamp() + 1);
        var reason = (FrameTimingCaptureStopReason)stopReason;
        switch (reason)
        {
            case FrameTimingCaptureStopReason.Disabled:
                recorder.SetEnabled(false);
                break;
            case FrameTimingCaptureStopReason.Capacity:
                CompleteUpdate(recorder, clock);
                break;
        }

        var frozen = await WaitForFrozenAsync(recorder);
        Assert.Equal(reason, frozen.StopReason);
        Assert.Null(recorder.CaptureStatus);
        Assert.False(recorder.StopCapture());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisableAndShutdownEndTheCaptureBeforeRejectingCadence(bool shutdown)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock, beforeStopCommit: stopping =>
        {
            CaptureClock.BeforeNextTimestamp(() =>
            {
                if (stopping.IsEnabled)
                    return;

                // A cutoff clock read made after detachment can resume after this unrecorded callback.
                var rejected = stopping.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _);
                Assert.Equal(0, rejected.End());
                clock.AdvanceTo(1200);
            });
        });
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
        clock.AdvanceTo(1010);
        var present = recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out var admission);
        var capture = Assert.IsType<FrameTimingActiveCapture>(admission.Session.Capture);
        clock.AdvanceTo(1011);
        Assert.Equal(1011, present.End());
        clock.AdvanceTo(1030);

        if (shutdown)
            recorder.Shutdown();
        else
            Assert.True(recorder.SetEnabled(false));

        var afterStop = recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _);
        Assert.Equal(0, afterStop.End());

        Assert.Equal(shutdown ? FrameTimingCaptureStopReason.Shutdown : FrameTimingCaptureStopReason.Disabled, capture.Status.StopReason);
        Assert.Equal(1030, capture.Status.CutoffTick);
        if (shutdown)
        {
            await WaitForFinalizationAsync(recorder);
            Assert.Null(recorder.FrozenCapture);
            return;
        }

        var frozen = await WaitForFrozenAsync(recorder);
        Assert.Equal(1030, frozen.Summary.CutoffTick);
        Assert.True(frozen.Summary.CoverageComplete);
        var cadence = FrameTimingRange.Create(frozen.Summary, 1000, 1030, 60, null, TestContext.Current.CancellationToken)
            .Cadence.Single(series => series.Source == FrameTimingSource.DxgiPresent);
        Assert.Equal(1, cadence.EntryCount);
        Assert.Equal(20, cadence.TrailingGapMilliseconds);
        Assert.True(cadence.TrailingGapIsLowerBound);
    }

    [Fact]
    public async Task ChildCanEnterTheMeasuredRangeWhenRootCadenceWasInLeadIn()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { LeadIn = TimeSpan.FromMilliseconds(100) }, out var error), error);
        var start = recorder.CaptureStatus!.Value.StartTick;
        clock.AdvanceTo(start - 1);
        var update = BeginUpdate(recorder, out _);
        clock.AdvanceTo(start);
        var child = update.Begin(FrameTimingSpan.FrameworkManagedTick);
        clock.AdvanceTo(start + 10);
        Assert.Equal(start + 10, child.End());
        clock.AdvanceTo(start + 20);
        Assert.Equal(start + 20, update.End());
        clock.AdvanceTo(start + 30);
        Assert.True(recorder.StopCapture());

        var frozen = await WaitForFrozenAsync(recorder);
        var retained = Assert.Single(frozen.Summary.Records);
        Assert.Equal(FrameTimingSpan.FrameworkManagedTick, retained.Span);
        Assert.Equal(start, retained.StartTick);
        Assert.True(frozen.Summary.CoverageComplete);
        Assert.Empty(frozen.LeadInEvidence);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task InRangeCallbackCompletionRetainsEvidenceOfItsEarlierCadence(bool armedInLeadIn, bool sharedTick)
    {
        const long measuredStart = 1100;
        var cadenceTick = sharedTick ? measuredStart : measuredStart - 1;
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        var directory = Directory.CreateTempSubdirectory("frametime-callback-boundary-");
        try
        {
            Assert.True(recorder.SetEnabled(true));
            if (armedInLeadIn)
                Assert.True(recorder.TryStartCapture(ManualOptions with { LeadIn = TimeSpan.FromMilliseconds(100) }, out var armError), armError);

            clock.AdvanceTo(cadenceTick);
            CaptureClock.AfterNextTimestamp(() =>
            {
                clock.AdvanceTo(measuredStart);
                if (!armedInLeadIn)
                {
                    // Let cadence finish with no associated capture. Attach as the elapsed
                    // path reaches its clock, before it confirms the observing capture.
                    CaptureClock.BeforeNextTimestamp(() => Assert.True(recorder.TryStartCapture(ManualOptions, out var attachError), attachError));
                }
            });

            var root = recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _);
            clock.AdvanceTo(measuredStart + 1);
            var child = root.Begin(FrameTimingSpan.MainAdmission);
            clock.AdvanceTo(measuredStart + 3);
            Assert.Equal(measuredStart + 3, child.End());
            clock.AdvanceTo(measuredStart + 5);
            Assert.Equal(measuredStart + 5, root.End());
            clock.AdvanceTo(measuredStart + 10);
            Assert.True(recorder.StopCapture());

            var frozen = await WaitForFrozenAsync(recorder);
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.Equal(measuredStart, frozen.Summary.RetainedFromTick);
            Assert.Equal(2, frozen.Summary.Records.Count);
            Assert.DoesNotContain(frozen.Summary.Records, row => row.Kind == FrameTimingRecordKind.Cadence);
            var elapsed = Assert.Single(frozen.Summary.Records, row => row.Span == FrameTimingSpan.OverlayCallback);
            Assert.Equal(measuredStart, elapsed.StartTick);
            Assert.Equal(measuredStart + 5, elapsed.EndTick);
            Assert.Equal(cadenceTick, elapsed.CadenceBeforeCaptureTick);
            var retainedChild = Assert.Single(frozen.Summary.Records, row => row.Span == FrameTimingSpan.MainAdmission);
            Assert.Equal(elapsed.OperationId, retainedChild.OperationId);
            Assert.Null(retainedChild.CadenceBeforeCaptureTick);
            var range = FrameTimingRange.Create(frozen.Summary, measuredStart, frozen.Summary.CutoffTick, 60, null, TestContext.Current.CancellationToken);
            Assert.Equal(new FrameTimingOverlayOutcomeCount(FrameTimingSource.DxgiPresent, FrameTimingOutcome.Completed, 1),
                         Assert.Single(range.OverlayOutcomes));

            var path = Path.Combine(directory.FullName, "callback-boundary.frametime");
            FrameTimingCaptureFile.Write(path, frozen);
            var imported = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken);
            Assert.Equal(FrameTimingCaptureFile.CollectorVersion, imported.CollectorVersion);
            Assert.True(imported.Capture.Summary.CoverageComplete);
            Assert.Equal<FrameTimingRecord>(frozen.Summary.Records, imported.Capture.Summary.Records);
        }
        finally
        {
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StopDuringLeadInRetainsActualCutoffAndAnEmptyRange()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { LeadIn = TimeSpan.FromSeconds(10) }, out var error), error);
        var planned = recorder.CaptureStatus!.Value.StartTick;
        clock.AdvanceTo(planned - 9000);
        recorder.RecordCapturePoint(FrameTimingSpan.CaptureControlsHidden);
        clock.AdvanceTo(planned - 8000);
        Assert.True(recorder.StopCapture());
        var frozen = await WaitForFrozenAsync(recorder);
        Assert.Equal(planned - 8000, frozen.Summary.CutoffTick);
        Assert.Equal(frozen.Summary.CutoffTick, frozen.Summary.RetainedFromTick);
        Assert.Empty(frozen.Summary.Records);
        Assert.Single(frozen.LeadInEvidence);
        Assert.False(frozen.Summary.CoverageComplete);
    }

    [Fact]
    public async Task ArmingWhileACadenceProbeSamplesDoesNotLoseItsEntry()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        var sampling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var update = Task.Factory.StartNew(() =>
        {
            CaptureClock.BeforeNextTimestamp(() =>
            {
                sampling.TrySetResult();
                if (!release.Wait(Timeout))
                    throw new TimeoutException();
            });
            CompleteUpdate(recorder, clock);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await sampling.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
            clock.AdvanceTo(clock.GetTimestamp() + 10);
            release.Set();
            await update.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(clock.GetTimestamp() + 10);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.Single(frozen.Summary.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate).Entries);
            Assert.Equal(2, frozen.Summary.Records.Length);
        }
        finally
        {
            release.Set();
            await update.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task CadenceProbeArmsCaptureWhileStarterIsPausedAfterSampling()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        clock.AdvanceTo(1002);
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var starter = Task.Factory.StartNew(() =>
        {
            CaptureClock.AfterNextTimestamp(() =>
            {
                sampled.TrySetResult();
                if (!release.Wait(Timeout))
                    throw new TimeoutException();
            });
            Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await sampled.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(1003);
            CompleteUpdate(recorder, clock);
            Assert.False(starter.IsCompleted);

            release.Set();
            await starter.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(1005);
            CompleteUpdate(recorder, clock);
            clock.AdvanceTo(1007);
            Assert.True(recorder.StopCapture());

            var frozen = await WaitForFrozenAsync(recorder);
            var live = recorder.ReadSummary()!.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
            var captured = frozen.Summary.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
            Assert.Equal<long>([1003, 1005], live.Entries.Select(entry => entry.StartTick));
            Assert.Equal<FrameTimingRecord>(live.Entries, captured.Entries);
            Assert.Equal(1003, frozen.ArmedTick);
            Assert.Equal(1003, frozen.Summary.RetainedFromTick);
            Assert.Equal(new FrameTimingInterval(1003, 1005), Assert.Single(captured.Intervals));
            Assert.True(frozen.Summary.CoverageComplete);
        }
        finally
        {
            release.Set();
            await starter.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MonitorDrawsDuringLongLeadInDoNotCrowdOutClosedWindowEvidence(bool drawInRange)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { LeadIn = TimeSpan.FromSeconds(60) }, out var error), error);
        var start = recorder.CaptureStatus!.Value.StartTick;
        var armed = start - 60_000;
        recorder.RecordCapturePoint(FrameTimingSpan.CaptureControlsVisible);

        for (var i = 0; i < 144 * 30; i++)
        {
            clock.AdvanceTo(armed + i * 1000 / 144);
            recorder.RecordCapturePoint(FrameTimingSpan.CaptureMonitorActivity);
        }

        clock.AdvanceTo(armed + 30_000);
        recorder.RecordCapturePoint(FrameTimingSpan.CaptureControlsHidden);
        clock.AdvanceTo(armed + 30_001);
        var publisher = recorder.Begin(FrameTimingSpan.Step, out _);
        var snapshot = publisher.CreateSnapshot(clock.GetTimestamp());
        publisher.RecordCapturePoint(FrameTimingSpan.CaptureHiddenPublication, snapshot, controlsClosedTick: clock.GetTimestamp());
        publisher.End();

        clock.AdvanceTo(start + 1);
        using (var replay = recorder.BeginCapturePoint())
            Assert.True(replay.Record(FrameTimingSpan.CaptureReplayEntry, snapshot));

        if (drawInRange)
            recorder.RecordCapturePoint(FrameTimingSpan.CaptureMonitorActivity);

        clock.AdvanceTo(start + 100);
        Assert.True(recorder.StopCapture());
        var frozen = await WaitForFrozenAsync(recorder);
        Assert.True(frozen.Summary.CoverageComplete);
        Assert.Equal(drawInRange ? FrameTimingCaptureQualificationStatus.Affected : FrameTimingCaptureQualificationStatus.Qualified,
                     frozen.Qualification.Status);
        Assert.True(frozen.LeadInCoverageComplete);
        Assert.Collection(frozen.LeadInEvidence,
            visible => Assert.Equal(FrameTimingSpan.CaptureControlsVisible, visible.Span),
            closed => Assert.Equal(FrameTimingSpan.CaptureControlsHidden, closed.Span),
            published => Assert.Equal(FrameTimingSpan.CaptureHiddenPublication, published.Span));
        Assert.Equal(drawInRange, frozen.Summary.Records.Any(record => record.Span == FrameTimingSpan.CaptureMonitorActivity));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VisibilityOrderUsesTheStateGenerationRatherThanTheDelayedClockRead(bool pauseBeforeChange)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 16, captureClock: clock);
        var controls = new FrameTimingCaptureControls(recorder);
        controls.Initialize(debugMenuOpen: false);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { LeadIn = TimeSpan.FromMilliseconds(100) }, out var error), error);
        clock.AdvanceTo(1020);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        var opener = OpenMenuWithClockGate(controls, paused, resume, pauseBeforeChange);

        try
        {
            await paused.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal(!pauseBeforeChange, controls.IsDebugMenuOpen);
            clock.AdvanceTo(1040);
            controls.SetDebugMenuOpen(false);
            clock.AdvanceTo(1050);
            var hidden = PublishHiddenSnapshot(recorder, controls, 1050);

            clock.AdvanceTo(1070);
            resume.Set();
            await opener.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(1150);
            using (var replay = recorder.BeginCapturePoint())
                Assert.True(replay.Record(FrameTimingSpan.CaptureReplayEntry, hidden));

            clock.AdvanceTo(1200);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.True(frozen.LeadInCoverageComplete);
            Assert.Equal(pauseBeforeChange ? FrameTimingCaptureQualificationStatus.Affected : FrameTimingCaptureQualificationStatus.Qualified,
                         frozen.Qualification.Status);
        }
        finally
        {
            resume.Set();
            await opener.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task FullyRecordedCloseCanQualifyWhenItArmsTheAttachedCapture()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 16, captureClock: clock);
        var controls = new FrameTimingCaptureControls(recorder);
        controls.Initialize(debugMenuOpen: false);
        controls.SetMonitorOpen(true);
        Assert.True(recorder.SetEnabled(true));

        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var starter = Task.Factory.StartNew(() =>
        {
            CaptureClock.AfterNextTimestamp(() =>
            {
                sampled.SetResult();
                Assert.True(release.Wait(Timeout));
            });
            Assert.True(recorder.TryStartCapture(ManualOptions with { LeadIn = TimeSpan.FromMilliseconds(100) }, out var error), error);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await sampled.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(1020);
            controls.SetMonitorOpen(false);
            Assert.False(starter.IsCompleted);

            release.Set();
            await starter.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(1050);
            var hidden = PublishHiddenSnapshot(recorder, controls, 1050);
            clock.AdvanceTo(1150);
            using (var replay = recorder.BeginCapturePoint())
                Assert.True(replay.Record(FrameTimingSpan.CaptureReplayEntry, hidden));

            clock.AdvanceTo(1200);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(1020, frozen.ArmedTick);
            Assert.Contains(frozen.LeadInEvidence, record => record.Span == FrameTimingSpan.CaptureControlsHidden && record.StartTick == 1020);
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, frozen.Qualification.Status);
            Assert.True(frozen.LeadInCoverageComplete);
        }
        finally
        {
            release.Set();
            await starter.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnboundCloseOnlyPoisonsLeadInWhenItCanCrossTheArmTick(bool crossesArmTick)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 16, captureClock: clock);
        var closePending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseClose = new ManualResetEventSlim(false);
        var controls = new FrameTimingCaptureControls(recorder, () =>
        {
            if (!recorder.IsEnabled)
                return;

            closePending.SetResult();
            Assert.True(releaseClose.Wait(Timeout));
        });
        controls.Initialize(debugMenuOpen: false);
        controls.SetMonitorOpen(true);
        Assert.True(recorder.SetEnabled(true));
        var closer = Task.Factory.StartNew(() => controls.SetMonitorOpen(false), CancellationToken.None,
                                           TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var starterPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseStarter = new ManualResetEventSlim(false);
        Task? starter = null;
        try
        {
            await closePending.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            if (crossesArmTick)
                clock.AdvanceTo(1020);

            starter = Task.Factory.StartNew(() =>
            {
                void Pause()
                {
                    starterPaused.SetResult();
                    Assert.True(releaseStarter.Wait(Timeout));
                }

                if (crossesArmTick)
                    CaptureClock.AfterNextTimestamp(Pause);
                else
                    CaptureClock.BeforeNextTimestamp(Pause);

                Assert.True(recorder.TryStartCapture(ManualOptions with { LeadIn = TimeSpan.FromMilliseconds(100) }, out var error), error);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            await starterPaused.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(crossesArmTick ? 1030 : 1010);
            releaseClose.Set();
            await closer.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            if (!crossesArmTick)
                clock.AdvanceTo(1020);

            releaseStarter.Set();
            await starter.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(1050);
            var hidden = PublishHiddenSnapshot(recorder, controls, 1050);
            clock.AdvanceTo(1130);
            using (var replay = recorder.BeginCapturePoint())
                Assert.True(replay.Record(FrameTimingSpan.CaptureReplayEntry, hidden));

            clock.AdvanceTo(1200);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(1020, frozen.ArmedTick);
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.Equal(crossesArmTick ? FrameTimingCaptureQualificationStatus.Unknown : FrameTimingCaptureQualificationStatus.Qualified,
                         frozen.Qualification.Status);
            Assert.Equal(!crossesArmTick, frozen.LeadInCoverageComplete);
        }
        finally
        {
            releaseClose.Set();
            releaseStarter.Set();
            await closer.WaitAsync(Timeout, CancellationToken.None);
            if (starter is not null)
                await starter.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopenHoldingPreArmObservationCannotQualifyTheCapture(bool pauseAcrossArming)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 16, captureClock: clock);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        var pauseOpener = false;
        var controls = new FrameTimingCaptureControls(recorder, () =>
        {
            if (!pauseOpener)
                return;

            acquired.SetResult();
            Assert.True(resume.Wait(Timeout));
        });
        controls.Initialize(debugMenuOpen: false);
        Assert.True(recorder.SetEnabled(true));

        Task? opener = null;
        try
        {
            if (pauseAcrossArming)
            {
                pauseOpener = true;
                opener = Task.Factory.StartNew(() => controls.SetDebugMenuOpen(true), CancellationToken.None,
                                               TaskCreationOptions.LongRunning, TaskScheduler.Default);
                await acquired.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
                Assert.Null(recorder.CaptureStatus);
                Assert.False(controls.IsDebugMenuOpen);
            }

            Assert.True(recorder.TryStartCapture(ManualOptions with { LeadIn = TimeSpan.FromMilliseconds(100) }, out var error), error);
            clock.AdvanceTo(1050);
            var hidden = PublishHiddenSnapshot(recorder, controls, 1050);
            clock.AdvanceTo(1120);
            using (var replay = recorder.BeginCapturePoint())
                Assert.True(replay.Record(FrameTimingSpan.CaptureReplayEntry, hidden));

            clock.AdvanceTo(1150);
            if (opener is null)
            {
                controls.SetDebugMenuOpen(true);
            }
            else
            {
                resume.Set();
                await opener.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            }

            // No subsequent Step observes the menu before the capture freezes.
            Assert.True(controls.IsDebugMenuOpen);
            clock.AdvanceTo(1200);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.Equal(pauseAcrossArming ? FrameTimingCaptureQualificationStatus.Unknown : FrameTimingCaptureQualificationStatus.Affected,
                         frozen.Qualification.Status);
            Assert.Equal(!pauseAcrossArming, frozen.LeadInCoverageComplete);
        }
        finally
        {
            resume.Set();
            if (opener is not null)
                await opener.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ExistingMonitorAnalysisCannotEscapeQualification(bool pauseSeedThroughDeadline, bool completeDuringLeadIn)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 16, captureClock: clock);
        var controls = new FrameTimingCaptureControls(recorder);
        controls.Initialize(debugMenuOpen: false);
        Assert.True(recorder.SetEnabled(true));
        var seedAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resumeSeed = new ManualResetEventSlim(false);
        var starter = Task.Factory.StartNew(() =>
        {
            // The arm clock read runs first. Gate the next one, at deadline admission before taking the seed lease.
            CaptureClock.AfterNextTimestamp(() => CaptureClock.BeforeNextTimestamp(() =>
            {
                seedAttempted.SetResult();
                if (pauseSeedThroughDeadline)
                    Assert.True(resumeSeed.Wait(Timeout));
            }));
            var options = ManualOptions with { LeadIn = TimeSpan.FromMilliseconds(100), Duration = TimeSpan.FromMilliseconds(100) };
            Assert.True(recorder.TryStartCapture(options, out var error, monitorAnalysisActive: true), error);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await seedAttempted.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            if (!pauseSeedThroughDeadline)
                await starter.WaitAsync(Timeout, TestContext.Current.CancellationToken);

            clock.AdvanceTo(1050);
            if (completeDuringLeadIn)
                recorder.RecordCapturePoint(FrameTimingSpan.CaptureLiveAnalysisIdle);

            var hidden = PublishHiddenSnapshot(recorder, controls, 1050);
            clock.AdvanceTo(1120);
            using (var replay = recorder.BeginCapturePoint())
                Assert.True(replay.Record(FrameTimingSpan.CaptureReplayEntry, hidden));

            clock.AdvanceTo(1200);
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(FrameTimingCaptureStopReason.Deadline, frozen.StopReason);
            Assert.True(frozen.Summary.CoverageComplete);
            var expected = pauseSeedThroughDeadline ? FrameTimingCaptureQualificationStatus.Unknown
                : completeDuringLeadIn ? FrameTimingCaptureQualificationStatus.Qualified : FrameTimingCaptureQualificationStatus.Affected;
            Assert.Equal(expected, frozen.Qualification.Status);
            Assert.Equal(!pauseSeedThroughDeadline, frozen.LeadInCoverageComplete);
            if (pauseSeedThroughDeadline)
                Assert.False(starter.IsCompleted);
        }
        finally
        {
            resumeSeed.Set();
            await starter.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ReopenStraddlingTheAcceptedCutoffCannotQualifyAfterItsWriterFinishes()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 16, captureClock: clock);
        var controls = new FrameTimingCaptureControls(recorder);
        controls.Initialize(debugMenuOpen: false);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { LeadIn = TimeSpan.FromMilliseconds(100) }, out var error), error);
        clock.AdvanceTo(1050);
        var hidden = PublishHiddenSnapshot(recorder, controls, 1050);
        clock.AdvanceTo(1150);
        using (var replay = recorder.BeginCapturePoint())
            Assert.True(replay.Record(FrameTimingSpan.CaptureReplayEntry, hidden));

        clock.AdvanceTo(1199);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        using var acceptStop = new ManualResetEventSlim(false);
        var opener = OpenMenuWithClockGate(controls, paused, resume);
        Task? stopper = null;
        try
        {
            await paused.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.True(controls.IsDebugMenuOpen);
            clock.AdvanceTo(1200);
            var cutoffSampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stopper = Task.Factory.StartNew(() =>
            {
                CaptureClock.AfterNextTimestamp(() =>
                {
                    cutoffSampled.SetResult();
                    Assert.True(acceptStop.Wait(Timeout));
                });
                Assert.True(recorder.StopCapture());
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await cutoffSampled.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

            clock.AdvanceTo(1201);
            resume.Set();
            await opener.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            acceptStop.Set();
            await stopper.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(1200, frozen.Summary.CutoffTick);
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.False(frozen.LeadInCoverageComplete);
            Assert.Equal(FrameTimingCaptureQualificationStatus.Unknown, frozen.Qualification.Status);
        }
        finally
        {
            resume.Set();
            acceptStop.Set();
            await opener.WaitAsync(Timeout, CancellationToken.None);
            if (stopper is not null)
                await stopper.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AStaleReplayEntryAffectsATimedCaptureBeforeTheRendererReturns()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        var snapshot = new FrameTimingSnapshot(recorder.ReadSummary()!.SessionId, 1, clock.GetTimestamp());
        var options = ManualOptions with { LeadIn = TimeSpan.FromSeconds(10), Duration = TimeSpan.FromSeconds(10) };
        Assert.True(recorder.TryStartCapture(options, out var error), error);
        var status = recorder.CaptureStatus!.Value;
        clock.AdvanceTo(status.StartTick - 9000);
        recorder.RecordCapturePoint(FrameTimingSpan.CaptureControlsHidden);
        clock.AdvanceTo(status.StartTick + 1000);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var renderer = Task.Factory.StartNew(() =>
        {
            var replay = recorder.Begin(FrameTimingSpan.MainReplay, out _);
            using (var observation = recorder.BeginCapturePoint())
                Assert.True(observation.Record(FrameTimingSpan.CaptureReplayEntry, snapshot));

            entered.TrySetResult();
            if (!release.Wait(Timeout))
                throw new TimeoutException();

            replay.End(snapshot: snapshot);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await entered.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(status.DeadlineTick!.Value);
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.Equal(FrameTimingCaptureQualificationStatus.Affected, frozen.Qualification.Status);
            Assert.Equal(1, frozen.Qualification.ReplayEntries);
            Assert.DoesNotContain(frozen.Summary.Records, record => record.Kind == FrameTimingRecordKind.Elapsed);
            Assert.False(renderer.IsCompleted);
        }
        finally
        {
            release.Set();
            await renderer.WaitAsync(Timeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task PendingWriterMakesFrozenCoverageIncompleteAndPinsOnlyTheCaptureSlot()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
        clock.AdvanceTo(clock.GetTimestamp() + 10);
        var pending = recorder.BeginCapturePoint();
        Assert.True(pending.IsActive);
        try
        {
            clock.AdvanceTo(clock.GetTimestamp() + 10);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.False(frozen.Summary.ReadValidated);
            Assert.False(frozen.LeadInCoverageComplete);
            Assert.False(recorder.TryStartCapture(ManualOptions, out _));
            Assert.False(pending.Record(FrameTimingSpan.CaptureControlsVisible));
            Assert.Empty(frozen.Summary.Records);
            Assert.Same(frozen, recorder.FrozenCapture);
        }
        finally
        {
            pending.Dispose();
        }

        Assert.True(recorder.TryStartCapture(ManualOptions, out error), error);
        recorder.Shutdown();
        await WaitForFinalizationAsync(recorder);
        Assert.Null(recorder.FrozenCapture);
    }

    [Fact]
    public async Task FailedStartsAndExportLeaseReleasePreserveAFrozenCapture()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
        clock.AdvanceTo(clock.GetTimestamp() + 10);
        Assert.True(recorder.StopCapture());
        var frozen = await WaitForFrozenAsync(recorder);
        using (var lease = Assert.IsType<FrameTimingCaptureExportLease>(recorder.TryAcquireCaptureExport()))
        {
            Assert.Same(frozen, lease.Capture);
            Assert.False(recorder.TryStartCapture(ManualOptions, out _));
            Assert.Null(recorder.TryAcquireCaptureExport());
        }

        Assert.Same(frozen, recorder.FrozenCapture);
        recorder.SetEnabled(false);
        Assert.False(recorder.TryStartCapture(ManualOptions, out _));
        using var retry = Assert.IsType<FrameTimingCaptureExportLease>(recorder.TryAcquireCaptureExport());
        Assert.Same(frozen, retry.Capture);
    }

    [Fact]
    public async Task ShutdownClearsFrozenCaptureWithoutRevokingItsExportLease()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
        clock.AdvanceTo(1010);
        CompleteUpdate(recorder, clock);
        clock.AdvanceTo(1020);
        Assert.True(recorder.SetEnabled(false));
        var frozen = await WaitForFrozenAsync(recorder);
        using (var lease = Assert.IsType<FrameTimingCaptureExportLease>(recorder.TryAcquireCaptureExport()))
        {
            recorder.Shutdown();
            Assert.Null(recorder.FrozenCapture);
            Assert.Same(frozen, lease.Capture);
            Assert.Equal(2, lease.Capture.Summary.Records.Count);
        }

        Assert.Null(recorder.TryAcquireCaptureExport());
        Assert.False(recorder.SetEnabled(true));
    }

    [Fact]
    public async Task ShutdownDiscardsActiveStorageWithoutFreezingOrWaitingForAWriter()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions, out var error), error);
        clock.AdvanceTo(1010);
        CompleteUpdate(recorder, clock);

        using var pending = recorder.BeginCapturePoint();
        Assert.True(pending.IsActive);
        var frequencyReads = clock.FrequencyReads;
        clock.AdvanceTo(1020);
        recorder.Shutdown();
        await WaitForFinalizationAsync(recorder);

        // With no duration timer, an additional frequency read would mean the summary was built.
        Assert.Equal(frequencyReads, clock.FrequencyReads);
        Assert.Null(recorder.FrozenCapture);
        Assert.Null(recorder.TryAcquireCaptureExport());
    }

    [Fact]
    public async Task FinalizationCannotPublishAFrozenCaptureAfterShutdown()
    {
        var finalizerPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        var clock = new CaptureClock(() =>
        {
            finalizerPaused.TrySetResult();
            Assert.True(resume.Wait(Timeout));
        });
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Duration = TimeSpan.FromSeconds(1) }, out var error), error);

        var shutdown = false;
        try
        {
            await finalizerPaused.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(1010);
            recorder.Shutdown();
            shutdown = true;
            Assert.Equal(FrameTimingCaptureStopReason.Shutdown, recorder.CaptureStatus?.StopReason);
            Assert.Null(recorder.FrozenCapture);
        }
        finally
        {
            if (!shutdown)
                recorder.Shutdown();

            resume.Set();
            await WaitForFinalizationAsync(recorder);
        }

        Assert.Null(recorder.FrozenCapture);
        Assert.Null(recorder.TryAcquireCaptureExport());
    }

    [Fact]
    public void LateKnownCadenceLossChangesGapCoverageButNotCompletedStatistics()
    {
        FrameTimingRecord[] records =
        [
            new(1, 1000, 1000, 1, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence),
            new(2, 17000, 17000, 1, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence),
            new(3, 58000, 58000, 1, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence),
        ];
        var complete = FrameTimingCaptureSummary.Create(1, 0, 60_000, 1000, 8, 0, 0, true, records);
        var incomplete = FrameTimingCaptureSummary.Create(1, 0, 60_000, 1000, 8, 1, 0, true, records,
            cadenceLosses: [new(FrameTimingSource.FrameworkUpdate, 59000, 59000)]);
        var healthy = FrameTimingRange.Create(complete, 0, 60_000, 60, null, TestContext.Current.CancellationToken)
            .Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
        var lossy = FrameTimingRange.Create(incomplete, 0, 60_000, 60, null, TestContext.Current.CancellationToken)
            .Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal(healthy.Samples.Statistics, lossy.Samples.Statistics);
        Assert.Equal(2000, lossy.TrailingGapMilliseconds);
        Assert.True(healthy.TrailingGapIsLowerBound);
        Assert.False(lossy.TrailingGapIsLowerBound);
    }

    private static FrameTimingActiveCapture.Replay RecordEntry(FrameTimingRecorder recorder, FrameTimingProbe root, FrameTimingSnapshot snapshot)
    {
        using var observation = recorder.BeginCapturePoint();
        return observation.RecordReplay(snapshot, observation.SampleReplayEntryTick(), root);
    }

    private static async Task<FrameTimingFrozenCapture> WaitForFrozenAsync(FrameTimingRecorder recorder)
    {
        await WaitForFinalizationAsync(recorder);
        return Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
    }

    private static async Task WaitForFinalizationAsync(FrameTimingRecorder recorder)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (recorder.CaptureStatus is not null)
            await Task.Delay(5, timeout.Token);

        Assert.Null(recorder.CaptureError);
    }

    private static FrameTimingProbe BeginUpdate(FrameTimingRecorder recorder, [UnscopedRef] out FrameTimingProbe.Admission admission) =>
        recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out admission);

    private static FrameTimingSnapshot PublishHiddenSnapshot(FrameTimingRecorder recorder, FrameTimingCaptureControls controls, long tick)
    {
        Assert.True(FrameTimingCaptureControls.IsHidden(controls.State));
        var publisher = recorder.Begin(FrameTimingSpan.Step, out _);
        var snapshot = publisher.CreateSnapshot(tick);
        Assert.True(publisher.RecordCapturePoint(FrameTimingSpan.CaptureHiddenPublication, snapshot, controlsClosedTick: tick,
                                                controlsGeneration: FrameTimingCaptureControls.GetGeneration(controls.State)));
        publisher.End();
        return snapshot;
    }

    private static Task OpenMenuWithClockGate(FrameTimingCaptureControls controls, TaskCompletionSource paused,
                                             ManualResetEventSlim resume, bool pauseBeforeChange = false) =>
        Task.Factory.StartNew(() =>
        {
            if (pauseBeforeChange)
                CaptureClock.AfterNextTimestamp(Pause);
            else
                CaptureClock.BeforeNextTimestamp(PauseAfterChange);

            controls.SetDebugMenuOpen(true);

            void PauseAfterChange()
            {
                if (controls.IsDebugMenuOpen)
                    Pause();
                else
                    CaptureClock.BeforeNextTimestamp(PauseAfterChange);
            }

            void Pause()
            {
                paused.SetResult();
                Assert.True(resume.Wait(Timeout));
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void CompleteUpdate(FrameTimingRecorder recorder, CaptureClock clock)
    {
        var update = BeginUpdate(recorder, out _);
        clock.AdvanceTo(clock.GetTimestamp() + 1);
        update.End();
    }

    private sealed class CaptureClock(Action? beforeTimerCreated = null) : TimeProvider
    {
        [ThreadStatic]
        private static Action? beforeNextTimestamp;

        [ThreadStatic]
        private static Action? afterNextTimestamp;

        private readonly Lock sync = new();
        private long timestamp = 1000;
        private int frequencyReads;
        private CaptureTimer? timer;

        public override long TimestampFrequency
        {
            get
            {
                Interlocked.Increment(ref this.frequencyReads);
                return 1000;
            }
        }

        internal int FrequencyReads => Volatile.Read(ref this.frequencyReads);

        public override long GetTimestamp()
        {
            var callback = beforeNextTimestamp;
            beforeNextTimestamp = null;
            callback?.Invoke();
            var tick = Volatile.Read(ref this.timestamp);
            callback = afterNextTimestamp;
            afterNextTimestamp = null;
            callback?.Invoke();
            return tick;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            beforeTimerCreated?.Invoke();
            var next = new CaptureTimer(this, callback, state);
            next.Change(dueTime, period);
            return next;
        }

        internal static void BeforeNextTimestamp(Action callback) => beforeNextTimestamp = callback;

        internal static void AfterNextTimestamp(Action callback) => afterNextTimestamp = callback;

        internal void AdvanceTo(long tick)
        {
            CaptureTimer? due = null;
            using (this.sync.EnterScope())
            {
                Assert.True(tick >= this.timestamp);
                Volatile.Write(ref this.timestamp, tick);
                if (this.timer is { } pending && pending.DueTick <= tick)
                {
                    due = pending;
                    this.timer = null;
                }
            }

            due?.Signal();
        }

        private sealed class CaptureTimer(CaptureClock clock, TimerCallback callback, object? state) : ITimer
        {
            internal long DueTick { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(global::System.Threading.Timeout.InfiniteTimeSpan, period);
                using var guard = clock.sync.EnterScope();
                this.DueTick = clock.GetTimestamp() + (long)Math.Ceiling(dueTime.TotalMilliseconds);
                clock.timer = this;
                return true;
            }

            public void Dispose()
            {
                using var guard = clock.sync.EnterScope();
                if (clock.timer == this)
                    clock.timer = null;
            }

            public ValueTask DisposeAsync()
            {
                this.Dispose();
                return ValueTask.CompletedTask;
            }

            internal void Signal() => callback(state);
        }
    }
}
