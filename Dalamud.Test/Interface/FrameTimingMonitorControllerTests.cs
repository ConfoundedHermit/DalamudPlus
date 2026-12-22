using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Newtonsoft.Json;

using Xunit;

namespace Dalamud.Test.Interface;

/// <summary>Exercises collection controls and asynchronous readout with a dedicated recorder.</summary>
public class FrameTimingMonitorControllerTests
{
    private static readonly FieldInfo HitchJob =
        typeof(FrameTimingMonitorController).GetField("hitchJob", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly PropertyInfo HitchJobResult = HitchJob.FieldType.GetProperty(nameof(Task<int>.Result))!;
    private static readonly FieldInfo ReadoutJob =
        typeof(FrameTimingMonitorController).GetField("readoutJob", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SanitizeCapturesDefaultsOffAndSavesIndependentlyOfStartupAndMonitoring(bool startup)
    {
        Assert.False(new DalamudConfiguration().SanitizeFrameTimingCaptures);
        var previous = JsonConvert.SerializeObject(new { EnableFrameTimingOnStartup = startup });
        var configuration = JsonConvert.DeserializeObject<DalamudConfiguration>(previous)!;
        var pending = typeof(DalamudConfiguration).GetField("isSaveQueued", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var recorder = new FrameTimingRecorder(capacity: 32);
        try
        {
            var controller = new FrameTimingMonitorController(configuration, recorder, () => FrameTimingSource.None);
            Assert.False(controller.SanitizeCaptures);
            Assert.False(Assert.IsType<bool>(pending.GetValue(configuration)));
            controller.SanitizeCaptures = true;
            Assert.True(Assert.IsType<bool>(pending.GetValue(configuration)));
            Assert.True(configuration.SanitizeFrameTimingCaptures);
            Assert.False(controller.IsEnabled);

            var restored = JsonConvert.DeserializeObject<DalamudConfiguration>(JsonConvert.SerializeObject(configuration))!;
            Assert.True(recorder.ApplyStartupPreference(restored.EnableFrameTimingOnStartup));
            var restarted = new FrameTimingMonitorController(restored, recorder, () => FrameTimingSource.None);
            Assert.True(restarted.SanitizeCaptures);
            Assert.Equal(startup, restarted.EnableOnStartup);
            Assert.Equal(startup, restarted.IsEnabled);
            Assert.Null(restarted.AutomaticExport);
            restarted.SanitizeCaptures = false;
            Assert.False(restored.SanitizeFrameTimingCaptures);
            Assert.Equal(startup, restarted.IsEnabled);
        }
        finally
        {
            recorder.Shutdown();
        }
    }

    [Fact]
    public async Task ClosingTheReadoutKeepsTheSessionAndTheStartupPreferenceIsIndependent()
    {
        var configuration = new DalamudConfiguration();
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = new FrameTimingMonitorController(configuration, recorder, () => FrameTimingSource.ReShadeOverlay);
        try
        {
            controller.RequestReadout(5, 60);
            Assert.False(controller.IsEnabled);
            Assert.False(controller.EnableOnStartup);
            Assert.Equal(FrameTimingSource.ReShadeOverlay, controller.ActiveOverlaySource);

            controller.EnableOnStartup = true;
            Assert.True(configuration.EnableFrameTimingOnStartup);
            Assert.False(controller.IsEnabled);

            controller.SetEnabled(true);
            await UpdateUntilAsync(controller, () => !controller.IsChangingCollection);
            Assert.True(controller.IsEnabled);
            controller.EnableOnStartup = false;
            Assert.False(configuration.EnableFrameTimingOnStartup);
            Assert.True(controller.IsEnabled);

            RecordUpdate(recorder);
            await UpdateUntilAsync(controller, () => Entries(controller) == 1);
            var sessionId = controller.Readout!.Summary.SessionId;
            controller.StopReadout();
            Assert.Null(controller.Readout);
            Assert.True(controller.IsEnabled);

            RecordUpdate(recorder);
            await UpdateUntilAsync(controller, () => Entries(controller) == 2);
            Assert.Equal(sessionId, controller.Readout!.Summary.SessionId);

            controller.SetEnabled(false);
            await UpdateUntilAsync(controller, () => !controller.IsChangingCollection && controller.Readout?.Summary.IsFinal == true);
            Assert.False(controller.IsEnabled);
            Assert.False(controller.Readout!.Summary.Collecting);
            Assert.Equal(sessionId, controller.Readout.Summary.SessionId);
            Assert.Equal(2, Entries(controller));
        }
        finally
        {
            controller.StopReadout();
            recorder.Shutdown();
        }
    }

    [Fact]
    public async Task ManualCaptureStopsWithTheReadoutHiddenAndUsesTheRecordedBudget()
    {
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = new FrameTimingMonitorController(new DalamudConfiguration(), recorder, () => FrameTimingSource.ReShadeOverlay);
        try
        {
            Assert.True(recorder.SetEnabled(true));
            controller.StartCapture(TimeSpan.Zero, null, 90, new("Rotating camera", "Windows", false));
            await UpdateCaptureUntilAsync(controller, () => !controller.IsStartingCapture);
            Assert.Null(controller.CaptureError);
            var active = Assert.IsType<FrameTimingCaptureStatus>(controller.CaptureStatus);
            Assert.Null(active.DeadlineTick);
            Assert.True(RecordUpdate(recorder) > 0);

            controller.StopReadout();
            controller.StopCapture();
            await UpdateCaptureUntilAsync(controller, () => controller.FrozenCapture is not null);
            Assert.True(controller.IsEnabled);
            var frozen = Assert.IsType<FrameTimingFrozenCapture>(controller.FrozenCapture);
            Assert.Equal(FrameTimingCaptureStopReason.Manual, frozen.StopReason);
            Assert.Equal(FrameTimingSource.ReShadeOverlay, frozen.Options.Settings.EffectivePresentationSource);

            controller.RequestReadout(1, 240, capture: frozen);
            await Assert.IsAssignableFrom<Task>(ReadoutJob.GetValue(controller)).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            controller.RequestReadout(1, 240, capture: frozen);
            var range = Assert.IsType<FrameTimingRange>(controller.Readout);
            Assert.Same(frozen.Summary, range.Summary);
            Assert.Equal(1000.0 / 90, range.BudgetMilliseconds);
            Assert.Equal(1, Entries(controller));

            controller.SetEnabled(false);
            Assert.Same(frozen, controller.FrozenCapture);
        }
        finally
        {
            controller.StopReadout();
            recorder.Shutdown();
        }
    }

    [Fact]
    public async Task FailedExportPreservesTheFrozenCaptureAndASecondExportCanAddOperatorNotes()
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-frame-timing-");
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = new FrameTimingMonitorController(new DalamudConfiguration(), recorder, () => FrameTimingSource.DxgiPresent);
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            Assert.True(recorder.SetEnabled(true));
            var startNotes = new FrameTimingCaptureNotes("Fixture workload", "", false);
            controller.StartCapture(TimeSpan.Zero, null, 60, startNotes);
            await UpdateCaptureUntilAsync(controller, () => !controller.IsStartingCapture);
            Assert.Null(controller.CaptureError);
            Assert.True(RecordUpdate(recorder) > 0);
            controller.StopCapture();
            await UpdateCaptureUntilAsync(controller, () => controller.FrozenCapture is not null);
            var frozen = Assert.IsType<FrameTimingFrozenCapture>(controller.FrozenCapture);
            controller.SetEnabled(false);

            var existingPath = Path.Combine(directory.FullName, "existing.frametime");
            await File.WriteAllTextAsync(existingPath, "Keep this file", cancellationToken);
            controller.ExportCapture(frozen, existingPath, startNotes);
            await UpdateCaptureUntilAsync(controller, () => !controller.IsExportingCapture);
            Assert.NotNull(controller.CaptureExportError);
            Assert.Null(controller.ExportedCapturePath);
            Assert.Same(frozen, controller.FrozenCapture);
            Assert.Equal("Keep this file", await File.ReadAllTextAsync(existingPath, cancellationToken));

            var path = Path.Combine(directory.FullName, "capture.frametime");
            var revisedNotes = startNotes with { Machine = "Windows, D3D11" };
            controller.ExportCapture(frozen, path, revisedNotes);
            await UpdateCaptureUntilAsync(controller, () => !controller.IsExportingCapture);
            Assert.Null(controller.CaptureExportError);
            Assert.Equal(path, controller.ExportedCapturePath);
            Assert.Same(frozen, controller.FrozenCapture);
            Assert.Equal(revisedNotes, FrameTimingCaptureFile.Read(path, cancellationToken).Capture.Options.Notes);
            Assert.Equal(startNotes, frozen.Options.Notes);

            var original = await File.ReadAllBytesAsync(path, cancellationToken);
            controller.ExportCapture(frozen, path, revisedNotes, sanitize: true);
            Assert.Null(controller.ExportedCapturePath);
            Assert.True(controller.ExportSanitized);
            await UpdateCaptureUntilAsync(controller, () => !controller.IsExportingCapture);
            var error = Assert.IsType<string>(controller.CaptureExportError);
            Assert.Contains("No new copy was saved", error);
            Assert.DoesNotContain(Path.GetFileName(path), error);
            Assert.Null(controller.ExportedCapturePath);
            Assert.Equal(original, await File.ReadAllBytesAsync(path, cancellationToken));

            var copyPath = Path.Combine(directory.FullName, "copy.frametime");
            controller.ExportCapture(frozen, copyPath, revisedNotes, sanitize: true);
            Assert.Null(controller.CaptureExportError);
            Assert.Null(controller.ExportedCapturePath);
            await UpdateCaptureUntilAsync(controller, () => !controller.IsExportingCapture);
            Assert.Equal(copyPath, controller.ExportedCapturePath);
            Assert.True(FrameTimingCaptureFile.Read(copyPath, cancellationToken).IsSanitized);
            Assert.False(controller.SanitizeCaptures);
            Assert.Equal(startNotes, frozen.Options.Notes);
        }
        finally
        {
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task FrozenReadoutRetainsOnlyPlotExtremaAndRebuildsOnResize(int bucketCount)
    {
        const int sampleCount = 36;
        const long startTick = 1000;
        const long cutoffTick = startTick + (20 * sampleCount);
        var records = new FrameTimingRecord[3 * sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            var tick = startTick + (20 * i) + (i % 5);
            var update = new FrameTimingRecord((2 * i) + 1, tick, tick, 1, FrameTimingSource.FrameworkUpdate,
                                               FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence);
            records[3 * i] = update;
            records[(3 * i) + 1] = update with { EndTick = tick + 1, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
            records[(3 * i) + 2] = new((2 * i) + 2, tick + 2, tick + (i == 5 ? 15 : 3 + (i % 3)), 1, FrameTimingSource.None,
                                       FrameTimingSpan.MainReplay, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                       SnapshotId: i + 1, SnapshotAgeTicks: 2 + (i % 7));
        }

        var summary = FrameTimingCaptureSummary.Create(1, startTick, cutoffTick, 1000, records.Length, 0, 0, true, records);
        var options = new FrameTimingCaptureOptions(TimeSpan.Zero, null, new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null),
                                                    new("", "", false));
        var frozen = new FrameTimingFrozenCapture(options, FrameTimingCaptureStopReason.Manual, summary, startTick, [], true);
        var cancellationToken = TestContext.Current.CancellationToken;
        var exact = FrameTimingRange.Create(summary, startTick, cutoffTick, 60, null, cancellationToken);
        var recorder = new FrameTimingRecorder(capacity: 32);
        var clock = new ManualClock();
        var scheduler = new ThreadBoundTaskScheduler();
        var controller = new FrameTimingMonitorController(new DalamudConfiguration(), recorder, () => FrameTimingSource.None, clock, scheduler);
        var narrowBuckets = new FrameTimingPlotBuckets(bucketCount, bucketCount, bucketCount);
        var wideBuckets = new FrameTimingPlotBuckets(sampleCount, sampleCount, sampleCount);
        var timeout = TimeSpan.FromSeconds(10);

        try
        {
            controller.RequestReadout(5, 60, plotBuckets: narrowBuckets, capture: frozen);
            await Assert.IsAssignableFrom<Task>(ReadoutJob.GetValue(controller)).WaitAsync(timeout, cancellationToken);
            controller.RequestReadout(5, 60, plotBuckets: narrowBuckets, capture: frozen);
            var narrow = Assert.IsType<FrameTimingPlotReadout>(controller.PlotReadout);
            Assert.Equal(narrowBuckets, narrow.Buckets);
            Assert.Same(summary, narrow.Range.Summary);
            AssertPlot(Cadence(narrow.Range), Cadence(exact));
            AssertPlot(Replay(narrow.Range), Replay(exact));
            AssertPlot(narrow.Range.MainUiAge, exact.MainUiAge);

            var spikeIndex = Replay(exact).Milliseconds.IndexOf(13);
            Assert.InRange(spikeIndex, 0, sampleCount - 1);
            var spike = Replay(exact).Hitches[spikeIndex];
            Assert.Contains(spike, Replay(narrow.Range).Hitches);
            controller.RequestHitch(narrow.Range, spike);
            scheduler.Run();
            controller.RequestReadout(5, 60, plotBuckets: narrowBuckets, capture: frozen);
            var detail = Assert.IsType<FrameTimingHitchDetail>(controller.HitchDetail);
            Assert.Contains(detail.Records, record => record.OperationId == spike.OperationId && record.Span == spike.Span);
            Assert.Same(narrow, controller.PlotReadout);
            Assert.Null(ReadoutJob.GetValue(controller));

            clock.AdvanceRefreshInterval();
            controller.RequestReadout(5, 60, plotBuckets: wideBuckets, deferPublication: true, capture: frozen);
            await Assert.IsAssignableFrom<Task>(ReadoutJob.GetValue(controller)).WaitAsync(timeout, cancellationToken);
            controller.RequestReadout(5, 60, plotBuckets: wideBuckets, deferPublication: true, capture: frozen);
            Assert.Same(narrow, controller.PlotReadout);
            controller.RequestReadout(5, 60, plotBuckets: wideBuckets, capture: frozen);
            var wide = Assert.IsType<FrameTimingPlotReadout>(controller.PlotReadout);
            Assert.Equal(wideBuckets, wide.Buckets);
            Assert.NotSame(narrow.Range, wide.Range);
            Assert.Same(summary, wide.Range.Summary);
            Assert.Equal(records.Length, wide.Range.Summary.Records.Count);
            AssertFullPlot(Cadence(wide.Range), Cadence(exact));
            AssertFullPlot(Replay(wide.Range), Replay(exact));
            AssertFullPlot(wide.Range.MainUiAge, exact.MainUiAge);
            Assert.Same(detail, controller.HitchDetail);
        }
        finally
        {
            controller.StopReadout();
            recorder.Shutdown();
        }

        void AssertPlot(FrameTimingPlotSeries retained, FrameTimingPlotSeries full)
        {
            Assert.Equal(full.Statistics, retained.Statistics);
            Assert.InRange(retained.Hitches.Length, 1, 2 * Math.Max(1, bucketCount));
            Assert.Equal(retained.Hitches.Length, retained.Seconds.Length);
            Assert.Equal(retained.Hitches.Length, retained.Milliseconds.Length);
            Assert.All(retained.Hitches, hitch => Assert.Contains(hitch, full.Hitches));
        }

        static void AssertFullPlot(FrameTimingPlotSeries resized, FrameTimingPlotSeries full)
        {
            Assert.Equal(full.Statistics, resized.Statistics);
            Assert.Equal<FrameTimingHitch>(full.Hitches, resized.Hitches);
        }

        static FrameTimingPlotSeries Cadence(FrameTimingRange range) =>
            range.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate).Samples;

        static FrameTimingPlotSeries Replay(FrameTimingRange range) =>
            range.Phases.Single(phase => phase.Span == FrameTimingSpan.MainReplay).Samples;
    }

    [Fact]
    public async Task TurningCollectionOffClosesAdmissionWhileTheLifecycleLockIsHeld()
    {
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = new FrameTimingMonitorController(new DalamudConfiguration(), recorder, () => FrameTimingSource.None);
        var timeout = TimeSpan.FromSeconds(10);
        var cancellationToken = TestContext.Current.CancellationToken;
        var admissionPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseEnable = new ManualResetEventSlim();
        // Keep the lifecycle lock held after admission opens to verify that stopping bypasses it.
        var enable = Task.Factory.StartNew(
            () => recorder.SetEnabled(true, afterEnableCommit: () =>
            {
                admissionPublished.SetResult();
                Assert.True(releaseEnable.Wait(timeout, cancellationToken), "Enable was not released.");
            }),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        long beforeStop;
        long afterStop;
        try
        {
            await admissionPublished.Task.WaitAsync(timeout, cancellationToken);
            Assert.True(RecordUpdate(recorder) > 0);

            beforeStop = Stopwatch.GetTimestamp();
            controller.SetEnabled(false);
            afterStop = Stopwatch.GetTimestamp();

            Assert.False(controller.IsEnabled);
            Assert.False(controller.IsChangingCollection);
            Assert.Equal(0, RecordUpdate(recorder));
            Assert.False(enable.IsCompleted);
        }
        finally
        {
            releaseEnable.Set();
            Assert.True(await enable.WaitAsync(timeout, CancellationToken.None));
        }

        controller.RequestReadout(5, 60);
        await Assert.IsAssignableFrom<Task>(ReadoutJob.GetValue(controller)).WaitAsync(timeout, cancellationToken);
        controller.RequestReadout(5, 60);
        var stopped = Assert.IsType<FrameTimingSummary>(controller.Readout?.Summary);
        Assert.True(stopped.IsFinal);
        Assert.False(stopped.Collecting);
        Assert.InRange(stopped.CutoffTick, beforeStop, afterStop);
        Assert.Equal(1, Entries(controller));
    }

    [Fact]
    public async Task ChangedSettingsShareTheRefreshIntervalAndASupersededViewCanBeRequestedAgain()
    {
        var recorder = new FrameTimingRecorder(capacity: 32);
        var clock = new ManualClock();
        var controller = new FrameTimingMonitorController(new DalamudConfiguration(), recorder, () => FrameTimingSource.None, clock);
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            Assert.True(recorder.SetEnabled(true));
            RecordUpdate(recorder);
            Assert.True(recorder.SetEnabled(false));
            await UpdateUntilAsync(controller, () => controller.Readout?.Summary.IsFinal == true);
            var initialRange = controller.Readout!;

            controller.RequestReadout(7, 60);
            Assert.Null(controller.PlotReadout);
            controller.RequestReadout(5, 60, includeUncertainStopBoundary: true);
            Assert.Null(controller.PlotReadout);
            controller.RequestReadout(8, 180);
            Assert.Null(controller.PlotReadout);
            Assert.Same(initialRange.Summary, controller.LatestSummary);
            Assert.Null(ReadoutJob.GetValue(controller));

            clock.AdvanceRefreshInterval();
            controller.RequestReadout(8, 180);
            await Assert.IsAssignableFrom<Task>(ReadoutJob.GetValue(controller)).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            controller.RequestReadout(5, 60);
            Assert.Same(initialRange, controller.Readout);

            controller.RequestReadout(8, 180);
            Assert.Null(ReadoutJob.GetValue(controller));
            clock.AdvanceRefreshInterval();
            controller.RequestReadout(8, 180);
            await Assert.IsAssignableFrom<Task>(ReadoutJob.GetValue(controller)).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            controller.RequestReadout(8, 180);
            Assert.Equal(1000.0 / 180, controller.Readout!.BudgetMilliseconds);
            Assert.Same(initialRange.Summary, controller.Readout.Summary);
        }
        finally
        {
            controller.StopReadout();
            recorder.Shutdown();
        }
    }

    [Fact]
    public async Task FailedSettingsRefreshKeepsTheOldPlotHiddenAndDoesNotReportAnErrorForNewSettings()
    {
        var recorder = new FrameTimingRecorder(capacity: 32);
        var clock = new ManualClock();
        var controller = new FrameTimingMonitorController(new DalamudConfiguration(), recorder, () => FrameTimingSource.None, clock);
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            Assert.True(recorder.SetEnabled(true));
            RecordUpdate(recorder);
            Assert.True(recorder.SetEnabled(false));
            await UpdateUntilAsync(controller, () => controller.Readout?.Summary.IsFinal == true);
            var original = controller.PlotReadout!;

            // Use a zero target rate to force range construction to fail in the worker.
            clock.AdvanceRefreshInterval();
            controller.RequestReadout(5, 0);
            await Assert.IsAssignableFrom<Task>(ReadoutJob.GetValue(controller)).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            controller.RequestReadout(5, 0);
            Assert.NotNull(controller.ReadoutError);
            Assert.Null(controller.PlotReadout);
            Assert.False(controller.HasConfirmedNoSession);

            controller.RequestReadout(5, 120);
            Assert.Null(controller.ReadoutError);
            Assert.Null(controller.PlotReadout);

            controller.RequestReadout(5, 60);
            Assert.Same(original, controller.PlotReadout);
        }
        finally
        {
            controller.StopReadout();
            recorder.Shutdown();
        }
    }

    [Fact]
    public async Task ClosingTheReadoutDiscardsQueuedHitchAnalysisBeforeItStarts()
    {
        var recorder = new FrameTimingRecorder(capacity: 32);
        var scheduler = new ThreadBoundTaskScheduler();
        var controller = new FrameTimingMonitorController(
            new DalamudConfiguration(), recorder, () => FrameTimingSource.None, hitchScheduler: scheduler);
        try
        {
            Assert.True(recorder.SetEnabled(true));
            RecordUpdate(recorder);
            Assert.True(recorder.SetEnabled(false));
            await UpdateUntilAsync(controller, () => controller.Readout?.Summary.IsFinal == true);

            var range = controller.Readout!;
            var update = Assert.Single(range.Summary.Records, record => record.Kind == FrameTimingRecordKind.Elapsed);
            var hitch = new FrameTimingHitch(update.Source, update.StartTick, update.EndTick, update.Span, update.OperationId);
            controller.RequestHitch(range, hitch);
            var queuedJob = Assert.IsAssignableFrom<Task>(HitchJob.GetValue(controller));
            Assert.False(queuedJob.IsCompleted);

            controller.StopReadout();
            scheduler.Run();
            Assert.True(queuedJob.IsCompletedSuccessfully);
            Assert.Null(HitchJobResult.GetValue(queuedJob));
            Assert.Null(controller.HitchDetail);

            controller.RequestReadout(5, 60);
            controller.RequestHitch(range, hitch);
            scheduler.Run();
            controller.RequestReadout(5, 60);

            var detail = Assert.IsType<FrameTimingHitchDetail>(controller.HitchDetail);
            Assert.Equal(hitch, detail.Hitch);
            Assert.Contains(update, detail.Records);
        }
        finally
        {
            controller.StopReadout();
            recorder.Shutdown();
        }
    }

    private static long RecordUpdate(FrameTimingRecorder recorder)
    {
        var update = recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        return update.End();
    }

    private static int? Entries(FrameTimingMonitorController controller) =>
        controller.Readout?.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate).EntryCount;

    private static async Task UpdateUntilAsync(FrameTimingMonitorController controller, Func<bool> condition)
    {
        var started = Stopwatch.GetTimestamp();
        do
        {
            controller.UpdateCollectionControls();
            controller.RequestReadout(5, 60);
            if (condition())
                return;

            await Task.Delay(10);
        }
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10));

        Assert.Fail(controller.ReadoutError ?? controller.CollectionError ?? "The requested frame timing readout did not arrive.");
    }

    private static async Task UpdateCaptureUntilAsync(FrameTimingMonitorController controller, Func<bool> condition)
    {
        var started = Stopwatch.GetTimestamp();
        do
        {
            controller.UpdateCaptureControls();
            if (condition())
                return;

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10));

        Assert.Fail(controller.CaptureError ?? controller.CaptureExportError ?? "The capture job did not finish.");
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => this.ticks;

        internal void AdvanceRefreshInterval() => this.ticks += TimeSpan.FromMilliseconds(500).Ticks;
    }
}
