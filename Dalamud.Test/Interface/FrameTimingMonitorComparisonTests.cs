using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.Windows;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Interface;

/// <summary>Exercises the saved-file comparison worker and the lifetime of its results.</summary>
public sealed partial class FrameTimingMonitorComparisonTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly FieldInfo ComparisonJob =
        typeof(FrameTimingMonitorController).GetField("comparisonJob", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo AnalysisJobs =
        typeof(FrameTimingMonitorController).GetField("analysisJobs", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo CaptureLifecycle =
        typeof(FrameTimingRecorder).GetField("captureLifecycle", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public async Task InspectReadsOnlyTheSelectedFileAndCannotPublishAfterSwitchingToCompare()
    {
        var reads = new ConcurrentQueue<string>();
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder, (path, _) =>
        {
            reads.Enqueue(path);
            return FrameTimingCaptureComparison.Analyze(CreateCapture(20, path));
        });
        try
        {
            controller.SetInspectionPath(" ");
            Assert.False(controller.TryStartComparison());
            controller.SetInspectionPath("first.frametime");
            Assert.True(controller.TryStartComparison());
            var worker = Assert.IsAssignableFrom<Task>(ComparisonJob.GetValue(controller));
            await worker.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            controller.SetComparisonPaths("baseline.frametime", "first.frametime");
            controller.UpdateComparison();
            Assert.Null(controller.Inspection);
            Assert.Null(controller.Comparison);

            controller.SetInspectionPath("second.frametime");
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            var result = Assert.IsType<FrameTimingCaptureProjection>(controller.Inspection);
            Assert.Equal(new[] { "first.frametime", "second.frametime" }, reads.ToArray());
            Assert.Equal("second.frametime", result.Metadata.Notes.Workload);
            Assert.Null(controller.Comparison);
            controller.CancelPendingComparison();
            Assert.Same(result, controller.Inspection);
            controller.SetInspectionPath("third.frametime");
            Assert.Null(controller.Inspection);
            Assert.False(controller.IsEnabled);
        }
        finally
        {
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
        }
    }

    [Fact]
    public void AutomaticDestinationCheckDoesNotRequireTheAnalysisTransitionLock()
    {
        var recorder = new FrameTimingRecorder(capacity: 16, captureCapacity: 16);
        var controller = NewController(recorder);
        var transition = typeof(FrameTimingMonitorController).GetField("analysisTransitions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(recorder.SetEnabled(true));
        try
        {
            // Hold the analysis gate. A filesystem collision must still be detected on the start worker.
            using var guard = Assert.IsType<Lock>(transition.GetValue(controller)).EnterScope();
            controller.StartCapture(TimeSpan.Zero, TimeSpan.FromSeconds(60), 60, new("", "", false),
                                    automaticExportPath: typeof(FrameTimingMonitorComparisonTests).Assembly.Location);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                controller.UpdateCaptureControls();
                return !controller.IsStartingCapture;
            }, Timeout));
            var failure = Assert.IsType<string>(controller.CaptureError);
            Assert.Contains("already exists", failure);
            Assert.Contains("No new copy was saved", failure);
            Assert.DoesNotContain(Path.GetFileName(typeof(FrameTimingMonitorComparisonTests).Assembly.Location), failure);
            Assert.Null(recorder.CaptureStatus);
        }
        finally
        {
            recorder.Shutdown();
        }
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticExportKeepsTheSlotWhileHiddenAndSupportsInspectionAndRetryAfterCollision(bool sanitize)
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-frame-automatic-interlock-");
        var path = Path.Combine(directory.FullName, "automatic.frametime");
        var retry = Path.Combine(directory.FullName, "manual.frametime");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var cancellation = TestContext.Current.CancellationToken;
        var clock = new ManualCaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 32, captureClock: clock, beforeAutomaticExport: () =>
        {
            entered.TrySetResult();
            // Keep the lease until the coordinator creates the collision or exits through finally.
            release.Wait(cancellation);
        });
        var controller = NewController(recorder);
        var window = new FrameTimingMonitorWindow(controller);
        try
        {
            Assert.True(recorder.SetEnabled(true));
            var notes = new FrameTimingCaptureNotes("Armed workload", "Fixture", false);
            controller.SanitizeCaptures = sanitize;
            controller.StartCapture(TimeSpan.Zero, TimeSpan.FromSeconds(60), 90, notes, automaticExportPath: path);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsStartingCapture);
            Assert.Null(controller.CaptureError);
            controller.SanitizeCaptures = !sanitize;
            var active = Assert.IsType<FrameTimingCaptureStatus>(controller.CaptureStatus);
            Assert.Equal(sanitize, active.Sanitize);
            var armed = Assert.IsType<FrameTimingAutomaticExport>(controller.AutomaticExport);
            Assert.Equal(active.CaptureId, armed.CaptureId);
            Assert.Equal(sanitize, armed.Sanitize);
            Assert.Equal(path, armed.Path);
            clock.Advance(20);
            RecordUpdate(recorder);
            clock.Advance(20);
            controller.SetEnabled(false);
            await entered.Task.WaitAsync(Timeout, cancellation);
            window.OnClose();
            var frozen = Assert.IsType<FrameTimingFrozenCapture>(controller.FrozenCapture);
            Assert.Equal(armed.CaptureId, frozen.Identity);
            Assert.Equal(sanitize, frozen.Options.Sanitize);
            Assert.Null(controller.CaptureStatus);
            Assert.True(controller.IsExportingCapture);
            controller.SetComparisonPaths(path, retry);
            AssertComparisonBlockedByCapture(controller);
            controller.SetInspectionPath(path);
            AssertComparisonBlockedByCapture(controller);
            controller.StartCapture(TimeSpan.Zero, null, 60, notes);
            Assert.False(controller.IsStartingCapture);
            controller.ExportCapture(frozen, retry, notes);
            await File.WriteAllTextAsync(path, "Existing file", cancellation);
            release.Set();
            await PollAsync(() => { }, () => !recorder.IsExportingCapture);
            Assert.False(controller.IsExportingCapture);
            Assert.False(File.Exists(retry));
            Assert.Equal("Existing file", await File.ReadAllTextAsync(path, cancellation));
            Assert.True(controller.AutomaticExport?.IsCompleted);
            Assert.NotNull(controller.AutomaticExport?.Error);
            Assert.Same(frozen, controller.FrozenCapture);
            Assert.True(controller.CanStartComparison);

            var updated = notes with { Workload = "Revised after the run" };
            controller.ExportCapture(frozen, retry, updated);
            Assert.Null(controller.AutomaticExport);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsExportingCapture);
            Assert.Equal(sanitize, controller.ExportSanitized);
            Assert.Equal(retry, controller.ExportedCapturePath);
            Assert.Null(controller.CaptureExportError);
            controller.SetInspectionPath(retry);
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            var inspected = Assert.IsType<FrameTimingCaptureProjection>(controller.Inspection);
            Assert.Equal(sanitize, inspected.Metadata.IsSanitized);
            Assert.Equal(sanitize ? updated with { Workload = "", Machine = "" } : updated, inspected.Metadata.Notes);
            Assert.Equal(!sanitize, controller.CanConvertInspection);
            Assert.Equal(notes, frozen.Options.Notes);
            Assert.Equal(FrameTimingCaptureStopReason.Disabled, inspected.Metadata.StopReason);
            Assert.Equal(frozen.Recovery, inspected.Metadata.Recovery);
            Assert.False(controller.IsEnabled);
        }
        finally
        {
            release.Set();
            window.Shutdown();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
            await PollAsync(controller.UpdateCaptureControls, () => !controller.HasCaptureWork);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MonitoringOffCanCompareSavedCapturesAndRetryAfterErrors()
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-frame-comparison-");
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder);
        try
        {
            var baselinePath = Path.Combine(directory.FullName, "baseline.frametime");
            var candidatePath = Path.Combine(directory.FullName, "candidate.frametime");
            var malformedPath = Path.Combine(directory.FullName, "bad.frametime");
            FrameTimingCaptureFile.Write(baselinePath, CreateCapture(20, "baseline"));
            FrameTimingCaptureFile.Write(candidatePath, CreateCapture(32, "candidate"));
            File.WriteAllText(malformedPath, "Not a frame timing capture.\n");

            Assert.False(controller.IsEnabled);
            controller.SetComparisonPaths(baselinePath, string.Empty);
            Assert.False(controller.TryStartComparison());

            controller.SetComparisonPaths(Path.Combine(directory.FullName, "missing.frametime"), candidatePath);
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            Assert.StartsWith("Baseline:", Assert.IsType<string>(controller.ComparisonError));
            Assert.Null(controller.Comparison);

            controller.SetComparisonPaths(baselinePath, malformedPath);
            Assert.Null(controller.ComparisonError);
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            Assert.StartsWith("Candidate:", Assert.IsType<string>(controller.ComparisonError));
            Assert.Null(controller.Comparison);

            controller.SetComparisonPaths(baselinePath, candidatePath);
            Assert.Null(controller.ComparisonError);
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);

            var result = Assert.IsType<FrameTimingCaptureComparisonResult>(controller.Comparison);
            Assert.Equal("baseline", result.Baseline.Notes.Workload);
            Assert.Equal("candidate", result.Candidate.Notes.Workload);
            var update = Assert.Single(result.Cadence, row => row.Source == FrameTimingSource.FrameworkUpdate);
            Assert.Equal(20d, update.Statistics.P50.Baseline);
            Assert.Equal(32d, update.Statistics.P50.Candidate);
            Assert.Equal(12d, update.Statistics.P50.Delta);
            Assert.Null(controller.ComparisonError);
            Assert.False(controller.IsEnabled);
        }
        finally
        {
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CandidateFailureLeavesLiveHistoryAndTheFrozenExportUsable()
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-frame-comparison-");
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder);
        try
        {
            Assert.True(recorder.SetEnabled(true));
            var notes = new FrameTimingCaptureNotes("Fixed scene", "Fixture host", false);
            controller.StartCapture(TimeSpan.Zero, null, 60, notes);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsStartingCapture);
            Assert.Null(controller.CaptureError);
            Assert.NotNull(controller.CaptureStatus);

            var update = recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
            Assert.True(update.End() > 0);
            controller.StopCapture();
            await PollAsync(controller.UpdateCaptureControls, () => controller.FrozenCapture is not null);
            var frozen = Assert.IsType<FrameTimingFrozenCapture>(controller.FrozenCapture);

            await PollAsync(() => controller.RequestReadout(5, 60), () => controller.Readout is not null);
            var live = Assert.IsType<FrameTimingRange>(controller.Readout);
            Assert.Contains(live.Summary.Records, record => record.Span == FrameTimingSpan.FrameworkUpdate);

            var baselinePath = Path.Combine(directory.FullName, "baseline.frametime");
            FrameTimingCaptureFile.Write(baselinePath, CreateCapture(20, "baseline"));
            controller.SetComparisonPaths(baselinePath, Path.Combine(directory.FullName, "missing.frametime"));
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            Assert.StartsWith("Candidate:", Assert.IsType<string>(controller.ComparisonError));
            Assert.Null(controller.Comparison);
            Assert.True(controller.IsEnabled);
            Assert.Same(live, controller.Readout);
            Assert.Same(frozen, controller.FrozenCapture);

            var exportedPath = Path.Combine(directory.FullName, "frozen.frametime");
            var exportNotes = notes with { ConfirmClosedControls = true };
            controller.ExportCapture(frozen, exportedPath, exportNotes);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsExportingCapture);
            Assert.Null(controller.CaptureExportError);
            Assert.Equal(exportedPath, controller.ExportedCapturePath);
            Assert.Equal(exportNotes, FrameTimingCaptureFile.Read(exportedPath, TestContext.Current.CancellationToken).Capture.Options.Notes);
            Assert.Same(frozen, controller.FrozenCapture);
        }
        finally
        {
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            controller.StopReadout();
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ABlockedBaselineRetainsTheSlotAndCannotPublishAfterPathsChangeAwayAndBack()
    {
        const string baseline = "baseline.frametime";
        const string candidate = "candidate.frametime";
        var reads = new ConcurrentQueue<string>();
        var baselineEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var testCancellation = TestContext.Current.CancellationToken;
        using var releaseFirst = new ManualResetEventSlim();
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder, (path, token) =>
        {
            reads.Enqueue(path);
            if (baselineEntered.TrySetResult(token))
            {
                // Simulate an open or read that ignores cancellation until the file system returns.
                Assert.True(releaseFirst.Wait(Timeout, testCancellation), "The test did not release the blocked baseline.");
            }

            return FrameTimingCaptureComparison.Analyze(CreateCapture(20, path));
        });

        try
        {
            controller.SetComparisonPaths(baseline, candidate);
            Assert.True(controller.TryStartComparison());
            var token = await baselineEntered.Task.WaitAsync(Timeout, testCancellation);
            Assert.Equal(new[] { baseline }, reads.ToArray());
            Assert.False(token.IsCancellationRequested);

            controller.SetComparisonPaths(baseline, candidate);
            Assert.False(token.IsCancellationRequested);
            controller.SetComparisonPaths("edited.frametime", candidate);
            controller.SetComparisonPaths(baseline, candidate);
            Assert.True(token.IsCancellationRequested);
            Assert.True(controller.IsComparingCaptures);
            controller.UpdateComparison();
            Assert.False(controller.TryStartComparison());
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);

            releaseFirst.Set();
            await PollComparisonAsync(controller);
            Assert.Equal(new[] { baseline }, reads.ToArray());
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);

            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            Assert.Equal(new[] { baseline, baseline, candidate }, reads.ToArray());
            Assert.IsType<FrameTimingCaptureComparisonResult>(controller.Comparison);
            Assert.Null(controller.ComparisonError);
        }
        finally
        {
            releaseFirst.Set();
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
        }
    }

    [Theory]
    [InlineData("close")]
    [InlineData("suppression")]
    [InlineData("shutdown")]
    public async Task WindowLifecycleCancelsButDoesNotWaitForABlockedCandidate(string action)
    {
        const string baseline = "baseline.frametime";
        const string candidate = "candidate.frametime";
        var candidateEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var testCancellation = TestContext.Current.CancellationToken;
        using var releaseCandidate = new ManualResetEventSlim();
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder, (path, token) =>
        {
            if (path == candidate && candidateEntered.TrySetResult(token))
                Assert.True(releaseCandidate.Wait(Timeout, testCancellation), "The test did not release the blocked candidate.");

            return FrameTimingCaptureComparison.Analyze(CreateCapture(20, path));
        });
        var window = new FrameTimingMonitorWindow(controller) { IsOpen = true };
        try
        {
            controller.SetComparisonPaths(baseline, candidate);
            Assert.True(controller.TryStartComparison());
            var token = await candidateEntered.Task.WaitAsync(Timeout, testCancellation);
            switch (action)
            {
                case "close":
                    window.IsOpen = false;
                    window.OnClose();
                    break;
                case "suppression":
                    // The interface manager's DrawSuppressed event calls this same window method.
                    window.StopReadout();
                    break;
                case "shutdown":
                    window.Shutdown();
                    Assert.False(window.DrawConditions());
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }

            Assert.True(token.IsCancellationRequested);
            Assert.True(controller.IsComparingCaptures);
            Assert.False(controller.TryStartComparison());
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);

            releaseCandidate.Set();
            await PollComparisonAsync(controller);
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);

            if (action == "shutdown")
            {
                controller.SetComparisonPaths(candidate, baseline);
                Assert.False(controller.TryStartComparison());
                return;
            }

            window.IsOpen = true;
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            Assert.IsType<FrameTimingCaptureComparisonResult>(controller.Comparison);
        }
        finally
        {
            releaseCandidate.Set();
            window.Shutdown();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuppressionRetainsOnlyAlreadyPublishedComparison(bool publishBeforeSuppression)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Utility", "Fixtures", "frame-timing-v1-smoke.frametime");
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder);
        var window = new FrameTimingMonitorWindow(controller) { IsOpen = true };
        try
        {
            controller.SetComparisonPaths(path, path);
            Assert.True(controller.TryStartComparison());
            var worker = Assert.IsAssignableFrom<Task>(ComparisonJob.GetValue(controller));
            await worker.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            if (publishBeforeSuppression)
            {
                controller.UpdateComparison();
                Assert.IsType<FrameTimingCaptureComparisonResult>(controller.Comparison);
            }

            var published = controller.Comparison;
            // The interface manager calls this method when game UI drawing is suppressed.
            window.StopReadout();
            controller.SetComparisonPaths(path, path);
            controller.UpdateComparison();
            Assert.False(controller.IsComparingCaptures);
            Assert.Same(published, controller.Comparison);
            Assert.Null(controller.ComparisonError);

            controller.SetComparisonPaths(path, path + ".different");
            Assert.Null(controller.Comparison);
        }
        finally
        {
            window.Shutdown();
            recorder.Shutdown();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PathEditsInvalidateCompletedResultsAndErrorsBeforeTheyCanPublish(bool failCandidate)
    {
        const string baseline = "baseline.frametime";
        const string candidate = "candidate.frametime";
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder, (path, _) =>
            failCandidate && path == candidate
                ? throw new InvalidDataException("Malformed test capture.")
                : FrameTimingCaptureComparison.Analyze(CreateCapture(20, path)));
        try
        {
            controller.SetComparisonPaths(baseline, candidate);
            Assert.True(controller.TryStartComparison());
            var job = Assert.IsAssignableFrom<Task>(ComparisonJob.GetValue(controller));
            await job.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);

            controller.SetComparisonPaths(baseline, "replacement.frametime");
            controller.SetComparisonPaths(baseline, candidate);
            await PollComparisonAsync(controller);
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);

            controller.SetComparisonPaths(baseline, "replacement.frametime");
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            Assert.Equal("replacement.frametime", controller.Comparison?.Candidate.Notes.Workload);
            Assert.Null(controller.ComparisonError);
        }
        finally
        {
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
        }
    }

    [Fact]
    public async Task ComparisonIsNotAdmittedDuringArmingLeadInMeasurementFinalizationOrExport()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var clock = new ManualCaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 32, captureClock: clock);
        var arming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseArming = new ManualResetEventSlim();
        var directory = Directory.CreateTempSubdirectory("dalamud-frame-comparison-interlock-");
        var controller = NewController(
            recorder,
            (path, _) => FrameTimingCaptureComparison.Analyze(CreateCapture(20, path)),
            () =>
            {
                arming.TrySetResult();
                Assert.True(releaseArming.Wait(Timeout, cancellation), "Arming was not released.");
                return FrameTimingSource.DxgiPresent;
            });
        try
        {
            var notes = new FrameTimingCaptureNotes("Fixture scene", "", false);
            Assert.True(recorder.SetEnabled(true));
            controller.SetComparisonPaths("baseline.frametime", "candidate.frametime");
            Assert.True(controller.CanStartComparison);

            controller.StartCapture(TimeSpan.FromMilliseconds(500), null, 60, notes);
            await arming.Task.WaitAsync(Timeout, cancellation);
            Assert.True(controller.IsStartingCapture);
            Assert.Null(controller.CaptureStatus);
            AssertComparisonBlockedByCapture(controller);

            releaseArming.Set();
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsStartingCapture);
            Assert.Null(controller.CaptureError);
            var leadIn = Assert.IsType<FrameTimingCaptureStatus>(controller.CaptureStatus);
            Assert.True(controller.CaptureNow < leadIn.StartTick);
            AssertComparisonBlockedByCapture(controller);

            clock.Advance(600);
            var measuring = Assert.IsType<FrameTimingCaptureStatus>(controller.CaptureStatus);
            Assert.True(controller.CaptureNow >= measuring.StartTick);
            Assert.Null(measuring.CutoffTick);
            RecordUpdate(recorder);
            AssertComparisonBlockedByCapture(controller);

            // The finalizer takes the lifecycle lock only when publishing the frozen slot.
            var lifecycle = Assert.IsType<Lock>(CaptureLifecycle.GetValue(recorder));
            using (lifecycle.EnterScope())
            {
                clock.Advance(20);
                controller.StopCapture();
                Assert.Equal(FrameTimingCaptureStopReason.Manual, controller.CaptureStatus?.StopReason);
                Assert.NotNull(controller.CaptureStatus?.CutoffTick);
                Assert.Null(controller.FrozenCapture);
                AssertComparisonBlockedByCapture(controller);
            }

            await PollAsync(controller.UpdateCaptureControls, () => controller.FrozenCapture is not null && controller.CaptureStatus is null);
            var frozen = Assert.IsType<FrameTimingFrozenCapture>(controller.FrozenCapture);
            Assert.True(controller.CanStartComparison);

            // The same gate keeps the export worker pending before it acquires its lease.
            var path = Path.Combine(directory.FullName, "capture.frametime");
            using (lifecycle.EnterScope())
            {
                controller.ExportCapture(frozen, path, notes);
                Assert.True(controller.IsExportingCapture);
                AssertComparisonBlockedByCapture(controller);
            }

            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsExportingCapture);
            Assert.Null(controller.CaptureExportError);
            Assert.Equal(path, controller.ExportedCapturePath);
            Assert.False(controller.HasCaptureWork);
            Assert.True(controller.CanStartComparison);
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            Assert.NotNull(controller.Comparison);
        }
        finally
        {
            releaseArming.Set();
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsStartingCapture && !controller.IsExportingCapture);
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HidingAnActiveComparisonKeepsAnalysisActiveAndBlocksStartAndExportUntilWorkerExit()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var clock = new ManualCaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 32, captureClock: clock);
        var reading = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRead = new ManualResetEventSlim();
        var directory = Directory.CreateTempSubdirectory("dalamud-frame-comparison-activity-");
        var controller = NewController(recorder, (path, token) =>
        {
            reading.TrySetResult(token);
            Assert.True(releaseRead.Wait(Timeout, cancellation), "The comparison reader was not released.");
            return FrameTimingCaptureComparison.Analyze(CreateCapture(20, path));
        });
        var window = new FrameTimingMonitorWindow(controller) { IsOpen = true };
        try
        {
            var notes = new FrameTimingCaptureNotes("Preexisting capture", "", false);
            Assert.True(recorder.SetEnabled(true));
            var frozen = await FreezeCaptureAsync(controller, recorder, clock, notes);
            var exportPath = Path.Combine(directory.FullName, "capture.frametime");

            controller.SetComparisonPaths("baseline.frametime", "candidate.frametime");
            Assert.True(controller.TryStartComparison());
            var token = await reading.Task.WaitAsync(Timeout, cancellation);
            var job = Assert.IsAssignableFrom<Task>(ComparisonJob.GetValue(controller));
            Assert.Equal(1, Assert.IsType<int>(AnalysisJobs.GetValue(controller)));
            AssertCaptureWorkRejected();

            window.IsOpen = false;
            window.OnClose();
            Assert.True(token.IsCancellationRequested);
            Assert.False(job.IsCompleted);
            Assert.Equal(1, Assert.IsType<int>(AnalysisJobs.GetValue(controller)));
            AssertCaptureWorkRejected();

            releaseRead.Set();
            await job.WaitAsync(Timeout, cancellation);
            Assert.Equal(0, Assert.IsType<int>(AnalysisJobs.GetValue(controller)));
            await PollComparisonAsync(controller);
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);

            controller.ExportCapture(frozen, exportPath, notes);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsExportingCapture);
            Assert.Null(controller.CaptureExportError);
            Assert.Equal(exportPath, controller.ExportedCapturePath);
            var next = await FreezeCaptureAsync(controller, recorder, clock, notes);
            Assert.NotEqual(frozen.Identity, next.Identity);

            void AssertCaptureWorkRejected()
            {
                controller.StartCapture(TimeSpan.Zero, null, 60, notes);
                controller.ExportCapture(frozen, exportPath, notes);
                Assert.False(controller.HasCaptureWork);
                Assert.False(controller.IsStartingCapture);
                Assert.False(controller.IsExportingCapture);
                Assert.Null(controller.CaptureStatus);
                Assert.Same(frozen, controller.FrozenCapture);
            }
        }
        finally
        {
            releaseRead.Set();
            window.Shutdown();
            await PollComparisonAsync(controller);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsStartingCapture && !controller.IsExportingCapture);
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FrozenCandidateMatchesItsExportUsingTheSamePostRunNotes()
    {
        var clock = new ManualCaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 32, captureClock: clock);
        var controller = NewController(recorder);
        var directory = Directory.CreateTempSubdirectory("dalamud-frame-comparison-frozen-");
        try
        {
            var notes = new FrameTimingCaptureNotes("Before the run", "", false);
            Assert.True(recorder.SetEnabled(true));
            var frozen = await FreezeCaptureAsync(controller, recorder, clock, notes);
            Assert.True(frozen.Identity > 0);
            controller.SetEnabled(false);

            var baselinePath = Path.Combine(directory.FullName, "baseline.frametime");
            FrameTimingCaptureFile.Write(baselinePath, CreateCapture(20, "baseline"));
            var exportedPath = Path.Combine(directory.FullName, "candidate.frametime");
            var postRunNotes = new FrameTimingCaptureNotes("After the run", "Test host and graphics driver", true);
            controller.ExportCapture(frozen, exportedPath, postRunNotes);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsExportingCapture);
            Assert.Null(controller.CaptureExportError);
            Assert.Equal(0, FrameTimingCaptureFile.Read(exportedPath, TestContext.Current.CancellationToken).Capture.Identity);

            controller.SetComparisonPaths(baselinePath, exportedPath);
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            var fromFile = Assert.IsType<FrameTimingCaptureComparisonResult>(controller.Comparison);

            controller.SetComparisonPaths(baselinePath, string.Empty, frozen.Identity, postRunNotes);
            Assert.True(controller.CanStartComparison);
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            var fromSlot = Assert.IsType<FrameTimingCaptureComparisonResult>(controller.Comparison);
            Assert.Null(controller.ComparisonError);
            Assert.False(fromFile.CandidateIsLocalOriginal);
            Assert.True(fromSlot.CandidateIsLocalOriginal);
            Assert.Equal(fromFile.Baseline, fromSlot.Baseline);
            Assert.Equal(fromFile.Candidate, fromSlot.Candidate);
            Assert.Equal<FrameTimingComparisonCadenceRow>(fromFile.Cadence, fromSlot.Cadence);
            Assert.Equal<FrameTimingComparisonPhaseRow>(fromFile.Phases, fromSlot.Phases);
            Assert.Equal(fromFile.Replay, fromSlot.Replay);
            Assert.Equal<FrameTimingComparisonLimit>(fromFile.Limits, fromSlot.Limits);
            Assert.Equal(postRunNotes, fromSlot.Candidate.Notes);
            Assert.Equal(notes, frozen.Options.Notes);
            Assert.Same(frozen, controller.FrozenCapture);
        }
        finally
        {
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsExportingCapture);
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FrozenCandidateIsResolvedAfterTheBaselineAndRejectsAReplacedIdentity()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var clock = new ManualCaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 32, captureClock: clock);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseBaseline = new ManualResetEventSlim();
        var controller = NewController(recorder, (path, _) =>
        {
            Assert.Equal("baseline.frametime", path);
            reading.TrySetResult();
            Assert.True(releaseBaseline.Wait(Timeout, cancellation), "The baseline was not released.");
            return FrameTimingCaptureComparison.Analyze(CreateCapture(20, path));
        });
        try
        {
            Assert.True(recorder.SetEnabled(true));
            var notes = new FrameTimingCaptureNotes("First capture", "", false);
            var first = await FreezeCaptureAsync(controller, recorder, clock, notes);
            controller.SetComparisonPaths("baseline.frametime", string.Empty, first.Identity, notes);
            Assert.True(controller.TryStartComparison());
            await reading.Task.WaitAsync(Timeout, cancellation);

            // Bypass the controller interlock solely to force a stale capture ID while the baseline loads.
            clock.Advance(10);
            var options = first.Options with { Notes = notes with { Workload = "Replacement capture" } };
            Assert.True(recorder.TryStartCapture(options, out var error), error);
            Assert.Null(recorder.FrozenCapture);
            clock.Advance(20);
            RecordUpdate(recorder);
            clock.Advance(10);
            Assert.True(recorder.StopCapture());
            await PollAsync(() => { }, () => recorder.FrozenCapture is not null && recorder.CaptureStatus is null);
            var replacement = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
            Assert.Equal(first.Summary.SessionId, replacement.Summary.SessionId);
            Assert.NotEqual(first.Identity, replacement.Identity);

            releaseBaseline.Set();
            await PollComparisonAsync(controller);
            Assert.Null(controller.Comparison);
            Assert.StartsWith("Candidate:", Assert.IsType<string>(controller.ComparisonError));
            Assert.Same(replacement, controller.FrozenCapture);

            controller.SetComparisonPaths("baseline.frametime", string.Empty, replacement.Identity, options.Notes);
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            Assert.Null(controller.ComparisonError);
            Assert.Equal(options.Notes, controller.Comparison?.Candidate.Notes);
        }
        finally
        {
            releaseBaseline.Set();
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecorderShutdownDiscardsCompletedComparisonBeforeItCanPublish(bool failCandidate)
    {
        const string baselinePath = "baseline.frametime";
        const string candidatePath = "candidate.frametime";
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder, (path, _) =>
            failCandidate && path == candidatePath
                ? throw new InvalidDataException("Malformed test capture.")
                : FrameTimingCaptureComparison.Analyze(CreateCapture(20, path)));
        try
        {
            controller.SetComparisonPaths(baselinePath, candidatePath);
            Assert.True(controller.TryStartComparison());
            var job = Assert.IsAssignableFrom<Task>(ComparisonJob.GetValue(controller));
            await job.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);

            // The recorder can close its review slot before the monitor window shuts down.
            recorder.Shutdown();
            controller.UpdateComparison();
            Assert.False(controller.IsComparingCaptures);
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);
            Assert.False(controller.TryStartComparison());
        }
        finally
        {
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
        }
    }

    [Fact]
    public async Task RecorderShutdownCancelsABlockedComparisonWithoutReleasingTheSlotEarly()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder, (path, token) =>
        {
            Assert.Equal("baseline.frametime", path);
            entered.TrySetResult(token);
            // Simulate a filesystem operation that cannot return immediately after cancellation.
            Assert.True(release.Wait(Timeout, cancellation), "The blocked comparison was not released.");
            return FrameTimingCaptureComparison.Analyze(CreateCapture(20, path));
        });
        try
        {
            controller.SetComparisonPaths("baseline.frametime", "candidate.frametime");
            Assert.True(controller.TryStartComparison());
            var token = await entered.Task.WaitAsync(Timeout, cancellation);
            var job = Assert.IsAssignableFrom<Task>(ComparisonJob.GetValue(controller));

            recorder.Shutdown();
            controller.UpdateComparison();
            Assert.True(token.IsCancellationRequested);
            Assert.True(controller.IsComparingCaptures);
            Assert.False(job.IsCompleted);
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);

            release.Set();
            await job.WaitAsync(Timeout, cancellation);
            await PollComparisonAsync(controller);
            Assert.Null(controller.Comparison);
            Assert.Null(controller.ComparisonError);
            Assert.False(controller.TryStartComparison());
        }
        finally
        {
            release.Set();
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
        }
    }

    /// <summary>Runs the same malformed file through all three inputs of the monitor.</summary>
    /// <param name="path">The invalid fixture, retained until all three requests finish.</param>
    /// <returns>The asynchronous assertions on the controller's published results.</returns>
    internal static async Task AssertRejectedInAllPositionsAsync(string path)
    {
        var valid = Path.Combine(AppContext.BaseDirectory, "Utility", "Fixtures", "frame-timing-v1-smoke.frametime");
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder);
        try
        {
            controller.SetInspectionPath(path);
            await AssertRejectedAsync("Capture");
            controller.SetComparisonPaths(path, valid);
            await AssertRejectedAsync("Baseline");
            controller.SetComparisonPaths(valid, path);
            await AssertRejectedAsync("Candidate");
        }
        finally
        {
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
        }

        async Task AssertRejectedAsync(string input)
        {
            Assert.Null(controller.ComparisonError);
            Assert.True(controller.TryStartComparison());
            var worker = Assert.IsAssignableFrom<Task>(ComparisonJob.GetValue(controller));
            await worker.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            controller.UpdateComparison();
            var error = Assert.IsType<string>(controller.ComparisonError);
            Assert.StartsWith(input + ":", error);
            Assert.DoesNotContain(Path.GetFileName(path), error);
            Assert.DoesNotContain("private", error);
            Assert.Null(controller.Inspection);
            Assert.Null(controller.Comparison);
            Assert.False(controller.CanConvertInspection);
        }
    }

    private static void AssertComparisonBlockedByCapture(FrameTimingMonitorController controller)
    {
        Assert.True(controller.HasCaptureWork);
        Assert.False(controller.CanStartComparison);
        Assert.False(controller.TryStartComparison());
        Assert.False(controller.IsComparingCaptures);
    }

    private static void RecordUpdate(FrameTimingRecorder recorder)
    {
        var update = recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        Assert.True(update.End() > 0);
    }

    private static async Task<FrameTimingFrozenCapture> FreezeCaptureAsync(
        FrameTimingMonitorController controller, FrameTimingRecorder recorder, ManualCaptureClock clock, FrameTimingCaptureNotes notes)
    {
        clock.Advance(10);
        controller.StartCapture(TimeSpan.Zero, null, 60, notes);
        await PollAsync(controller.UpdateCaptureControls, () => !controller.IsStartingCapture);
        Assert.Null(controller.CaptureError);
        Assert.NotNull(controller.CaptureStatus);
        clock.Advance(10);
        RecordUpdate(recorder);
        clock.Advance(20);
        RecordUpdate(recorder);
        clock.Advance(10);
        controller.StopCapture();
        await PollAsync(controller.UpdateCaptureControls, () => controller.FrozenCapture is not null && controller.CaptureStatus is null);
        return Assert.IsType<FrameTimingFrozenCapture>(controller.FrozenCapture);
    }

    private static FrameTimingMonitorController NewController(
        FrameTimingRecorder recorder, Func<string, CancellationToken, FrameTimingCaptureProjection>? read = null,
        Func<FrameTimingSource>? getOverlaySource = null) =>
        new(new DalamudConfiguration(), recorder, getOverlaySource ?? (() => FrameTimingSource.DxgiPresent), readComparisonCapture: read);

    private static Task PollComparisonAsync(FrameTimingMonitorController controller) =>
        PollAsync(controller.UpdateComparison, () => !controller.IsComparingCaptures);

    private static async Task PollAsync(Action update, Func<bool> isComplete)
    {
        var started = Stopwatch.GetTimestamp();
        do
        {
            update();
            if (isComplete())
                return;

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        while (Stopwatch.GetElapsedTime(started) < Timeout);

        Assert.Fail("The frame timing job did not finish.");
    }

    private static FrameTimingFrozenCapture CreateCapture(int intervalTicks, string workload)
    {
        const long start = 1000;
        const long cutoff = 2000;
        var first = new FrameTimingRecord(1, 1100, 1100, 1, FrameTimingSource.FrameworkUpdate,
                                          FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence);
        var second = first with { OperationId = 2, StartTick = 1100 + intervalTicks, EndTick = 1100 + intervalTicks };
        var summary = FrameTimingCaptureSummary.Create(
            1, start, cutoff, 1000, 8, 0, 0, true,
            [first, first with { EndTick = first.StartTick + 1, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed },
             second, second with { EndTick = second.StartTick + 1, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed }]);
        var options = new FrameTimingCaptureOptions(
            TimeSpan.Zero, null, new(60, FrameTimingSource.DxgiPresent, false, false, "test", "test", null), new(workload, "", false));
        return new(options, FrameTimingCaptureStopReason.Manual, summary, start, [], true);
    }

    private sealed class ManualCaptureClock : TimeProvider
    {
        private long timestamp = 1000;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Volatile.Read(ref this.timestamp);

        internal void Advance(long ticks) => Interlocked.Add(ref this.timestamp, ticks);
    }
}
