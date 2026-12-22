using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImPlot;
using Dalamud.Configuration.Internal;
using Dalamud.Game;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Interface.Internal.Windows;
using Dalamud.Interface.Windowing;
using Dalamud.IoC.Internal;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class FrameTimingMonitorWindowTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrackingFollowsAMonitorOpenedByAnEarlierWindowInTheSameDraw(bool closeInSameDraw)
    {
        await Task.Factory.StartNew(
            () =>
            {
                using var services = new WindowSystemServiceScope();
                Action? duringMonitorDraw = null;
                using var fixture = new NativeFixture(getOverlaySource: () =>
                {
                    duringMonitorDraw?.Invoke();
                    return FrameTimingSource.DxgiPresent;
                });
                var controls = new FrameTimingCaptureControls(fixture.Recorder);
                controls.Initialize(debugMenuOpen: false);
                var monitor = fixture.Window;
                monitor.IsOpen = false;
                var sawVisibleMonitor = false;
                duringMonitorDraw = () =>
                {
                    sawVisibleMonitor = monitor.IsOpen && FrameTimingCaptureControls.IsVisible(controls.State);
                    if (closeInSameDraw)
                        monitor.IsOpen = false;
                    duringMonitorDraw = null;
                };

                var windowSystem = new WindowSystem();
                windowSystem.AddWindow(new ActionWindow(() =>
                {
                    controls.SetMonitorOpen(true);
                    monitor.IsOpen = true;
                    monitor.BringToFront();
                }) { IsOpen = true });
                windowSystem.AddWindow(monitor);

                ImGui.NewFrame();
                try
                {
                    DalamudInterface.DrawWindowsAndTrackFrameTimingMonitor(windowSystem, monitor, controls);
                }
                finally
                {
                    ImGui.Render();
                }

                Assert.True(sawVisibleMonitor);
                Assert.Equal(!closeInSameDraw, monitor.IsOpen);
                Assert.Equal(closeInSameDraw, FrameTimingCaptureControls.IsHidden(controls.State));
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public void OverlayLabelsAndTooltipsDistinguishTheGameAndBothReShadeEvents()
    {
        Check(FrameTimingSource.GameOverlay, "Game overlay", "before native Present");
        Check(FrameTimingSource.ReShadePresent, "ReShade Present (event 74)", "before the normal effects stage");
        Check(FrameTimingSource.ReShadeLatePresent, "ReShade event 75 (late)", "after the normal effects stage");

        static void Check(FrameTimingSource source, string label, string ordering)
        {
            Assert.Equal(label, FrameTimingMonitorWindow.SourceLabel(source));
            Assert.Contains(ordering, Encoding.UTF8.GetString(FrameTimingMonitorWindow.SourceDescription(source)));
        }
    }

    [Fact]
    public async Task StoppedViewsKeepTheMeasuredRoutesAndSeparateTheCurrentSource()
    {
        await Task.Factory.StartNew(
            () =>
            {
                var clock = new ManualClock();
                clock.Advance(TimeSpan.FromSeconds(1));
                var route = new ReShadeRoute(SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Game, RouteReason.Observing);
                using var fixture = new NativeFixture(getOverlaySource: () => route.Source, captureClock: clock);
                var recorder = fixture.Recorder;
                recorder.SetRoute(route);
                Assert.True(recorder.SetEnabled(true));
                RecordDelivery();
                RecordDelivery();
                route = route with { Route = PresentationRoute.Late, Reason = RouteReason.Ready };
                recorder.SetRoute(route);
                RecordDelivery();
                RecordDelivery();
                Assert.True(recorder.SetEnabled(false));
                fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });
                var readout = fixture.Controller.Readout!;
                Assert.Equal(4, readout.Presentation.Deliveries);
                Assert.Equal(2, readout.Cadence.Count(row => row.Samples.Statistics.Count == 1));

                route = route with { Route = PresentationRoute.Present };
                recorder.SetRoute(route);
                var text = fixture.LoggedFrame();
                Assert.Same(readout, fixture.Controller.Readout);
                Assert.Contains("Session now · ReShade Present (event 74)", text);
                Assert.Contains("Measured overlay · Mixed routes", text);
                Assert.Contains("Range start · Game overlay", text);
                Assert.Contains("At cutoff · ReShade event 75 (late)", text);
                Assert.Contains("Matched deliveries 4", text);

                void RecordDelivery()
                {
                    var callback = recorder.Begin(route.Source, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw);
                    callback.RecordPoint(FrameTimingSpan.MainDelivery, FrameTimingTarget.Display);
                    callback.End(target: FrameTimingTarget.Display);
                    clock.Advance(TimeSpan.FromMilliseconds(10));
                }
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativePlotsDrawAndSelectTheKnownCadenceSpike()
    {
        await Task.Factory.StartNew(
            RunNativePlotTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeGuideOpensBeforeMonitoringAndLeavesCollectionOff()
    {
        await Task.Factory.StartNew(
            () =>
            {
                using var fixture = new NativeFixture();
                fixture.ClickControl("Guide");
                fixture.Frame(() => Assert.True(ImGui.IsPopupOpen("Frame timing guide"u8)));
                fixture.ClickControl("Close guide", inPopup: true);
                fixture.Frame(() => Assert.False(ImGui.IsPopupOpen("Frame timing guide"u8)));
                Assert.False(fixture.Controller.IsEnabled);
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task SelectedPhaseHeadingKeepsItsBoundaryWhenThePlottedPhaseChanges()
    {
        await Task.Factory.StartNew(
            RunRetainedPhaseSelectionTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task ClearingTheSelectionReleasesHitchDetailsAndKeepsRefreshing()
    {
        await Task.Factory.StartNew(
            RunClearSelectionTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeHitchTableClipsDenseDetailsAndKeepsTheFullScrollRange()
    {
        await Task.Factory.StartNew(
            RunDenseHitchTableTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Theory]
    [InlineData("Callback cadence")]
    [InlineData("Phase elapsed")]
    [InlineData("Main UI age at replay entry")]
    public async Task NativeMouseWheelOverPlotScrollsTheMonitor(string plotName)
    {
        await Task.Factory.StartNew(
            () => RunPlotWheelTest(plotName),
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Theory]
    [InlineData(false, "Incomplete (4 unconfirmed intervals)")]
    [InlineData(true, "Incomplete")]
    public async Task NativeCadenceCoverageDescribesUnconfirmedIntervals(bool dropTrailingEntry, string expectedCoverage)
    {
        await Task.Factory.StartNew(
            () => RunCadenceCoverageTest(dropTrailingEntry, expectedCoverage),
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryShowsPreparingUntilAReadConfirmsWhetherASessionExists(bool reopenStoppedSession)
    {
        await Task.Factory.StartNew(
            () => RunHistoryReadoutStatusTest(reopenStoppedSession),
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task ChangingTargetRateHidesStatisticsUntilTheMatchingReadoutArrives()
    {
        await Task.Factory.StartNew(
            RunChangedTargetRateTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task StoppedHistoryShowsConfirmedCoverageAndCanIncludeTheUncertainBoundary()
    {
        await Task.Factory.StartNew(
            RunStoppedHistoryTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeCapturePreviewsDistinguishManualAndTimedCapacity()
    {
        await Task.Factory.StartNew(
            RunCaptureCapacityPreviewTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task MeasureVisibleContributorControlsWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("DALAMUD_FRAME_TIMING_COST") != "1")
            return;

        await Task.Factory.StartNew(() =>
        {
            using var fixture = new NativeFixture { WindowHeight = 1350 };
            ImGui.GetIO().DisplaySize = new Vector2(1050, 1450);
            Assert.True(fixture.Recorder.SetEnabled(true));
            fixture.ClickControl("Captures###FrameTimingCaptures");
            foreach (var mode in new[] { "Off", "Core", "All", "AllGpu" })
            {
                fixture.ClickControl("Contributor probes");
                fixture.ClickControl(mode == "AllGpu" ? "All" : mode, inPopup: true);
                fixture.ClickControl("Done", inPopup: true);
                if (mode == "AllGpu")
                    fixture.ClickControl("GPU timing");

                for (var i = 0; i < 100; i++)
                    fixture.Frame();

                for (var round = 0; round < 5; round++)
                {
                    var ticks = new long[500];
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < ticks.Length; i++)
                    {
                        var start = Stopwatch.GetTimestamp();
                        fixture.Frame();
                        ticks[i] = Stopwatch.GetTimestamp() - start;
                    }

                    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    Array.Sort(ticks);
                    var scale = 1_000_000d / Stopwatch.Frequency;
                    output.WriteLine($"visible={mode} round={round + 1} mean_us={ticks.Average() * scale:F3} p99_us={ticks[494] * scale:F3} bytes_per_frame={allocated / ticks.Length}");
                }
            }
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeContributorControlsOptInOnlyForCaptureAndDisplayFrozenProgress()
    {
        await Task.Factory.StartNew(
            () =>
            {
                var clock = new ManualClock();
                clock.AdvanceRefreshInterval();
                using var fixture = new NativeFixture(captureClock: clock) { WindowHeight = 1350 };
                ImGui.GetIO().DisplaySize = new Vector2(1050, 1450);
                Assert.True(fixture.Recorder.SetEnabled(true));
                fixture.ClickControl("Captures###FrameTimingCaptures");
                Assert.DoesNotContain("operations · ~", fixture.LoggedFrame());
                fixture.ClickControl("Contributor probes");
                fixture.ClickControl("Core", inPopup: true);
                fixture.ClickControl("Done", inPopup: true);
                Assert.Contains("Core ·", fixture.LoggedFrame());
                fixture.EnterText("Run workload / warmup", "Private notes");
                fixture.EnterText("Run machine / graphics", @"C:\private-machine\logs");
                fixture.ClickControl("Start manual capture");
                fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
                Assert.Null(fixture.Controller.CaptureError);
                clock.Advance(TimeSpan.FromSeconds(11));
                var update = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
                try
                {
                    using var completed = FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, new("Test plugin", 1), ordinal: 0);
                    clock.Advance(TimeSpan.FromMilliseconds(1));
                    completed.End();
                    using (var open = FrameTimingDetail.BeginStage(CallbackPhase.OpenConfig, new("Local plugin", 21), ordinal: 5))
                    {
                        clock.Advance(TimeSpan.FromMilliseconds(25));
                        open.End(DetailResult.Failed);
                    }

                    using var child = FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, new("Test plugin", 1));
                    clock.Advance(TimeSpan.FromSeconds(1));
                    fixture.Controller.StopCapture();
                    fixture.FrameUntil(() => fixture.Controller.FrozenCapture is not null);
                    var view = Assert.IsType<FrameTimingDetailProjection>(fixture.Controller.FrozenCapture!.DetailView);
                    Assert.Equal(DetailGroup.Core, view.Groups);
                    Assert.Equal(3, view.Progress.Length);
                    Assert.Equal(view.Progress[0].Id, view.Progress[2].ParentId);
                    fixture.ClickControl("Frozen capture · Contributor evidence");
                    var report = fixture.LoggedFrame();
                    Assert.Contains("Test plugin", report);
                    Assert.Contains("PluginUpdateHandler", report);
                    Assert.Contains("Outstanding at cutoff", report);
                    Assert.Contains("Last · Completed", report);
                    fixture.ClickControl("Contributor probes");
                    fixture.ClickControl("Off", inPopup: true);
                    fixture.ClickControl("Done", inPopup: true);
                    Assert.DoesNotContain("operations · ~", fixture.LoggedFrame());
                    Assert.Same(view, fixture.Controller.FrozenCapture!.DetailView);

                    fixture.ClickControl("Frozen capture · Contributor evidence");
                    Assert.DoesNotContain("Copy slow callbacks", fixture.LoggedFrame());
                    fixture.ClickControl("Frozen capture · Slow callbacks");
                    var local = fixture.LoggedFrame();
                    Assert.Contains("Local only", local);
                    Assert.Contains("plugin names and load IDs", local);
                    Assert.Contains("Discarded by rank 0", local);
                    Assert.Contains("Lost observations 1", local);
                    Assert.Contains("Inclusive / start (ms)", local);
                    Assert.Contains("OpenConfig", local);
                    Assert.Contains("Failed", local);
                    Assert.Contains("Local plugin", local);
                    Assert.Contains("Load 21", local);
                    Assert.Contains("#5", local);
                    Assert.Contains("25 ms", local);
                    Assert.Contains($"+{1001d:F3} ms", local);
                    Assert.Contains($"Parent #{view.Progress[0].Id}", local);
                    Assert.Contains($"Root #{view.Progress[0].Id}", local);
                    Assert.Contains($"Summary #{view.Progress[0].Link}", local);
                    AssertCopiedSlowCallbacks(fixture, view);
                    fixture.ClickControl("Compare##FrameTimingView");
                    var compare = fixture.LoggedFrame();
                    Assert.DoesNotContain("Local plugin", compare);
                    Assert.DoesNotContain("Copy slow callbacks", compare);
                    fixture.ClickControl("Inspect##FrameTimingView");
                    Assert.DoesNotContain("Copy slow callbacks", fixture.LoggedFrame());
                    fixture.ClickControl("Charts##FrameTimingView");
                    fixture.ClickControl("Frozen capture · Slow callbacks");
                    var path = Path.Combine(Path.GetTempPath(), $"dalamud-plugins-{Guid.NewGuid():N}.frametime");
                    try
                    {
                        Assert.Contains("keep recorded plugin names", fixture.LoggedFrame());
                        fixture.EnterText("Sanitized export path", path, replace: true);
                        fixture.ClickControl("Export sanitized copy");
                        fixture.FrameUntil(() => !fixture.Controller.IsExportingCapture);
                        Assert.Null(fixture.Controller.CaptureExportError);
                        fixture.ClickControl("Captures###FrameTimingCaptures");
                        fixture.ClickControl("Inspect##FrameTimingView");
                        fixture.EnterText("Saved capture", path);
                        fixture.ClickControl("Inspect");
                        fixture.FrameUntil(() => !fixture.Controller.IsComparingCaptures);
                        Assert.Null(fixture.Controller.ComparisonError);
                        var shared = fixture.LoggedFrame();
                        Assert.Contains("Sanitized v1", shared);
                        Assert.Contains("Review the plugin names", shared);
                        Assert.Contains("Test plugin", shared);
                        Assert.Contains("Slow callbacks are unavailable in saved captures", shared);
                        Assert.DoesNotContain("Local plugin", shared);
                        Assert.DoesNotContain("Copy slow callbacks", shared);
                        Assert.Single(fixture.ClipboardWrites);
                    }
                    finally
                    {
                        File.Delete(path);
                    }
                }
                finally
                {
                    update.End();
                }
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public void SlowCallbackReportPreservesFrozenOrderAndOwnerLabelsAcrossCultures()
    {
        const string name = "Plugin \"A\"\tB\r\nC\0D";
        const string displayed = "Plugin \"A\"\tB  C\0D";
        var callbacks = new SlowCallbackSummary(
            [
                new(10, 2, 1, 800, 1001, 1022, new(name, 21), 0, CallbackPhase.PluginDrawHandler, DetailResult.Completed),
                new(12, 2, 1, 800, 1003, 1024, new(name, 22), 1, CallbackPhase.PluginDrawHandler, DetailResult.Failed),
                new(11, 0, 11, 0, 1002, 1019, default, -1, CallbackPhase.PluginDraw, DetailResult.Completed),
                new(17, 0, 0, 0, 1090, 1101, new("", -1), -1, CallbackPhase.OpenMain, DetailResult.Completed),
                new(15, 0, 15, 0, 1050, 1057, new("", -2), 2, CallbackPhase.PluginUpdateHandler, DetailResult.Completed),
                new(14, 0, 14, 0, 1030, 1035, new("", -3), -1, CallbackPhase.OpenConfig, DetailResult.Failed),
                new(16, 0, 16, 0, 1060, 1061, new("Last", 23), -1, CallbackPhase.PluginDraw, DetailResult.Completed),
            ],
            CapacityPerGroup: 3, Discarded: 5, Lost: 2);
        var previous = CultureInfo.CurrentCulture;
        string text;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE", useUserOverride: false);
            text = FrameTimingMonitorWindow.FormatSlowCallbacks(callbacks, retainedFromTick: 1000, clockFrequency: 4000);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        using var document = JsonDocument.Parse(text);
        var report = document.RootElement;
        Assert.Equal(3, report.GetProperty("capacityPerGroup").GetInt32());
        Assert.Equal(5, report.GetProperty("discarded").GetInt64());
        Assert.Equal(2, report.GetProperty("lost").GetInt64());
        var rows = report.GetProperty("records");
        Assert.Equal([displayed, displayed, "Unknown", "Ambiguous", "Unmapped", "Unloaded", "Last"],
                     rows.EnumerateArray().Select(row => row.GetProperty("plugin").GetString()));
        Assert.All(callbacks.Records, (row, index) =>
        {
            var copied = rows[index];
            Assert.Equal(row.Phase.ToString(), copied.GetProperty("phase").GetString());
            Assert.Equal(row.Result.ToString(), copied.GetProperty("result").GetString());
            Assert.Equal((row.StartTick - 1000) / 4d, copied.GetProperty("startMs").GetDouble());
            Assert.Equal((row.EndTick - row.StartTick) / 4d, copied.GetProperty("inclusiveMs").GetDouble());
            Assert.Equal(row.Owner.Generation > 0 ? row.Owner.Generation : null, copied.GetProperty("load").Deserialize<long?>());
            Assert.Equal(row.Ordinal >= 0 ? row.Ordinal : null, copied.GetProperty("ordinal").Deserialize<int?>());
            Assert.Equal(row.Id, copied.GetProperty("id").GetInt64());
            Assert.Equal(row.ParentId == 0 ? null : row.ParentId, copied.GetProperty("parentId").Deserialize<long?>());
            Assert.Equal(row.RootId == 0 ? null : row.RootId, copied.GetProperty("rootId").Deserialize<long?>());
            Assert.Equal(row.OperationId == 0 ? null : row.OperationId, copied.GetProperty("operationId").Deserialize<long?>());
        });
    }

    [Fact]
    public async Task SlowCallbackCopyRetriesAndUsesTheCurrentRankingRegardlessOfScroll()
    {
        await Task.Factory.StartNew(
            () =>
            {
                var clock = new ManualClock();
                clock.AdvanceRefreshInterval();
                using var fixture = new NativeFixture(captureClock: clock, captureCapacity: 64) { WindowHeight = 1550 };
                ImGui.GetIO().DisplaySize = new Vector2(1050, 1650);
                Assert.True(fixture.Recorder.SetEnabled(true));
                fixture.Controller.SanitizeCaptures = true;
                var first = Freeze("First", 11);
                fixture.ClickControl("Captures###FrameTimingCaptures");
                fixture.ClickControl("Frozen capture · Slow callbacks");
                fixture.Frame(() =>
                {
                    var child = CallbackTableWindow();
                    Assert.True(child.ScrollMax.Y > 0);
                    ImGuiP.SetScrollY(child, child.ScrollMax.Y);
                });
                fixture.Frame(() => Assert.True(CallbackTableWindow().Scroll.Y > 0));
                Assert.Empty(fixture.ClipboardWrites);

                fixture.FailClipboardWrite = true;
                fixture.ClickControl("Copy slow callbacks");
                var attempted = Assert.Single(fixture.ClipboardWrites);
                var error = fixture.LoggedFrame();
                Assert.Contains("Could not copy slow callbacks", error);
                Assert.DoesNotContain("Private clipboard error", error);
                Assert.Same(first, fixture.Controller.FrozenCapture);

                fixture.FailClipboardWrite = false;
                fixture.ClickControl("Copy slow callbacks");
                Assert.DoesNotContain("Could not copy slow callbacks", fixture.LoggedFrame());
                Assert.Equal([attempted, attempted], fixture.ClipboardWrites);
                using var copied = JsonDocument.Parse(fixture.ClipboardWrites[1]);
                var rows = copied.RootElement.GetProperty("records").EnumerateArray();
                Assert.Equal(first.SlowCallbacks!.Records.Select(r => r.Id), rows.Select(r => r.GetProperty("id").GetInt64()));
                Assert.All(rows, row => Assert.Equal(11, row.GetProperty("load").GetInt64()));

                fixture.ClipboardWrites.Clear();
                var next = Freeze("Second", 22);
                Assert.Empty(fixture.ClipboardWrites);
                fixture.ClickControl("Copy slow callbacks");
                using var replacement = JsonDocument.Parse(Assert.Single(fixture.ClipboardWrites));
                var updated = replacement.RootElement.GetProperty("records").EnumerateArray();
                Assert.Equal(next.SlowCallbacks!.Records.Select(r => r.Id), updated.Select(r => r.GetProperty("id").GetInt64()));
                Assert.All(updated, row => Assert.Equal("Second", row.GetProperty("plugin").GetString()));

                static ImGuiWindowPtr CallbackTableWindow()
                {
                    var table = ImGuiP.TableFindByID(ImGui.GetID("Slow callbacks"u8));
                    Assert.False(table.IsNull);
                    return table.InnerWindow;
                }

                FrameTimingFrozenCapture Freeze(string plugin, long load)
                {
                    fixture.Controller.StartCapture(TimeSpan.Zero, null, 60, new("", "", false), details: DetailGroup.Plugins);
                    fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
                    Assert.Null(fixture.Controller.CaptureError);
                    var buffer = fixture.Recorder.Details!;
                    for (var i = 0; i < SlowCallbackTable.DefaultCapacity; i++)
                    {
                        using var handler = buffer.Begin(DetailPhase.PluginUpdateHandler, ordinal: i, plugin: new(plugin, load));
                        clock.Advance(TimeSpan.FromMilliseconds(i + 1));
                        handler.End();
                    }

                    clock.AdvanceRefreshInterval();
                    fixture.Controller.StopCapture();
                    fixture.FrameUntil(() => fixture.Controller.FrozenCapture is not null && fixture.Controller.CaptureStatus is null);
                    return fixture.Controller.FrozenCapture!;
                }
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Theory]
    [InlineData(false, "No completed callbacks retained")]
    [InlineData(true, "Slow callbacks unavailable for this capture")]
    public async Task PluginTimingWithoutLocalRowsOffersNoCopyAction(bool detachRanking, string message)
    {
        await Task.Factory.StartNew(
            () =>
            {
                var clock = new ManualClock();
                clock.AdvanceRefreshInterval();
                using var fixture = new NativeFixture(captureClock: clock, captureCapacity: 64);
                Assert.True(fixture.Recorder.SetEnabled(true));
                fixture.Controller.StartCapture(TimeSpan.Zero, null, 60, new("", "", false), details: DetailGroup.Plugins);
                fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
                Assert.Null(fixture.Controller.CaptureError);
                clock.AdvanceRefreshInterval();
                if (detachRanking)
                    fixture.Recorder.Details!.FreezeSlowCallbacks(fixture.Controller.CaptureStatus!.Value.StartTick, clock.GetTimestamp());
                fixture.Controller.StopCapture();
                fixture.FrameUntil(() => fixture.Controller.FrozenCapture is not null);
                fixture.ClickControl("Captures###FrameTimingCaptures");
                var report = fixture.LoggedFrame();
                Assert.Contains(message, report);
                Assert.DoesNotContain("Slow callbacks disabled", report);
                Assert.DoesNotContain("Copy slow callbacks", report);
                Assert.Empty(fixture.ClipboardWrites);
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeGpuTimingRequiresOptInAndRetainsOutstandingWorkAfterTurningItOff()
    {
        await Task.Factory.StartNew(
            () =>
            {
                var clock = new ManualClock();
                clock.AdvanceRefreshInterval();
                using var fixture = new NativeFixture(captureClock: clock) { WindowHeight = 1550 };
                ImGui.GetIO().DisplaySize = new Vector2(1050, 1650);
                Assert.True(fixture.Recorder.SetEnabled(true));
                fixture.ClickControl("Captures###FrameTimingCaptures");
                Assert.Contains("Probes off", fixture.LoggedFrame());
                fixture.ClickControl("GPU timing");
                Assert.Contains("requires CPU probes", fixture.LoggedFrame());
                fixture.ClickControl("Start manual capture");
                fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
                Assert.Null(fixture.Controller.CaptureError);
                clock.Advance(TimeSpan.FromSeconds(11));
                using var pool = new FrameTimingGpuPool(new PendingQueries(), sampleStride: 1);
                var step = fixture.Recorder.Begin(FrameTimingSpan.Step, out _);
                try
                {
                    pool.Poll();
                    const DetailPhase phase = DetailPhase.CustomCallback;
                    const DetailPass pass = DetailPass.CaptureWhole;
                    using var callback = FrameTimingDetail.Begin(phase, DetailGroup.Renderer, pass);
                    using (pool.Begin(phase, pass, callback))
                        clock.Advance(TimeSpan.FromMilliseconds(1));
                    callback.End();
                    step.RecordPublication(step.CreateSnapshot(clock.GetTimestamp()));
                }
                finally
                {
                    step.End();
                }

                clock.AdvanceRefreshInterval();
                fixture.Controller.StopCapture();
                fixture.FrameUntil(() => fixture.Controller.FrozenCapture is not null);
                var frozen = fixture.Controller.FrozenCapture!;
                Assert.True(frozen.Options.GpuTiming);
                Assert.Equal(FrameTimingGpu.RequiredGroups, frozen.Options.Details);
                Assert.Equal(FrameTimingGpuStatus.Pending, Assert.Single(frozen.Gpu!.Records).Status);
                fixture.ClickControl("GPU timing");
                fixture.ClickControl("Frozen capture · GPU evidence");
                var report = fixture.LoggedFrame();
                Assert.Contains("Probes off", report);
                Assert.Contains("1 pending", report);
                Assert.Contains("Last poll —", report);
                Assert.Contains("CustomCallback", report);
                Assert.Contains("CaptureWhole", report);
                Assert.Contains("Result / GPU ms", report);
                Assert.Contains("Slow callbacks disabled", report);
                Assert.DoesNotContain("Copy slow callbacks", report);
                Assert.Empty(fixture.ClipboardWrites);
                Assert.Same(frozen, fixture.Controller.FrozenCapture);
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeCaptureControlsSwitchBetweenFrozenAndLiveCharts()
    {
        await Task.Factory.StartNew(
            RunFrozenCaptureViewTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeCaptureExportUsesTheEnteredPath()
    {
        await Task.Factory.StartNew(
            RunCaptureExportPathTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeSanitizedDestinationsStaySeparateAndTheRunningCaptureKeepsItsMode()
    {
        await Task.Factory.StartNew(
            RunSanitizedExportTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeTimedExportAndSingleFileInspectionWorkAcrossMonitorInstances()
    {
        await Task.Factory.StartNew(
            RunAutomaticExportAndInspectionTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeCompareViewSuspendsChartsAndPollsSharedControls()
    {
        await Task.Factory.StartNew(
            RunCompareViewSharedControlsTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeCompareReadsTheEnteredPathsWithMonitoringOff()
    {
        await Task.Factory.StartNew(
            RunSavedCaptureComparisonTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeCompareUsesTheCurrentFrozenCaptureAndEditedExportNotes()
    {
        await Task.Factory.StartNew(
            RunFrozenCandidateComparisonTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeCaptureFinalizationPreservesSelectedLiveHitch()
    {
        await Task.Factory.StartNew(
            RunLiveHitchThroughCaptureFinalizationTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeLegendRescalesCadenceAndTogglesSelectionOfCoincidentPoints()
    {
        await Task.Factory.StartNew(
            RunCadenceLegendTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeCadenceLegendKeepsEveryToggleAccessibleAfterResize()
    {
        await Task.Factory.StartNew(
            RunNarrowCadenceLegendTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Theory]
    [InlineData("Callback cadence")]
    [InlineData("Phase elapsed")]
    [InlineData("Main UI age at replay entry")]
    public async Task NativePlotsSelectTheDisplayedPointWhenALiveRefreshCompletes(string plotName)
    {
        await Task.Factory.StartNew(
            () => RunLiveRefreshSelectionTest(plotName),
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativeAgeAxisUsesPlottedMaximumWithoutChangingDistribution()
    {
        await Task.Factory.StartNew(
            RunClippedAgeAxisTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task NativePlotsLimitDenseGeometryAndSelectTheOriginalSpike()
    {
        await Task.Factory.StartNew(
            RunDenseNativePlotTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task SuppressingDrawDiscardsTheReadoutAndKeepsCollecting()
    {
        await Task.Factory.StartNew(
            RunDrawSuppressionTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Fact]
    public async Task FailedDrawDiscardsTheReadoutAndKeepsCollecting()
    {
        await Task.Factory.StartNew(
            RunDrawFailureTest,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownDrainsAnAdmittedDrawAndRejectsAStaleDraw(bool failDraw)
    {
        await Task.Factory.StartNew(
            () => RunShutdownTest(failDraw),
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static void AssertCopiedSlowCallbacks(NativeFixture fixture, FrameTimingDetailProjection view)
    {
        var callbacks = fixture.Controller.FrozenCapture!.SlowCallbacks!;
        var original = callbacks.Records.ToArray();
        Assert.Empty(fixture.ClipboardWrites);
        fixture.ClickControl("Copy slow callbacks");
        var text = Assert.Single(fixture.ClipboardWrites);
        Assert.DoesNotContain("Private notes", text);
        Assert.DoesNotContain("private-machine", text);
        using var document = JsonDocument.Parse(text);
        var report = document.RootElement;
        Assert.Equal(4, report.GetPropertyCount());
        Assert.Equal(callbacks.CapacityPerGroup, report.GetProperty("capacityPerGroup").GetInt32());
        Assert.Equal(0, report.GetProperty("discarded").GetInt64());
        Assert.Equal(1, report.GetProperty("lost").GetInt64());
        var rows = report.GetProperty("records");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.All(rows.EnumerateArray(), row => Assert.Equal(
            ["id", "inclusiveMs", "load", "operationId", "ordinal", "parentId", "phase", "plugin", "result", "rootId", "startMs"],
            row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        var failed = rows[0];
        Assert.Equal("OpenConfig", failed.GetProperty("phase").GetString());
        Assert.Equal("Failed", failed.GetProperty("result").GetString());
        Assert.Equal(1001, failed.GetProperty("startMs").GetDouble());
        Assert.Equal(25, failed.GetProperty("inclusiveMs").GetDouble());
        Assert.Equal("Local plugin", failed.GetProperty("plugin").GetString());
        Assert.Equal(21, failed.GetProperty("load").GetInt64());
        Assert.Equal(5, failed.GetProperty("ordinal").GetInt32());
        Assert.Equal(original[0].Id, failed.GetProperty("id").GetInt64());
        Assert.Equal(view.Progress[0].Id, failed.GetProperty("parentId").GetInt64());
        Assert.Equal(view.Progress[0].Id, failed.GetProperty("rootId").GetInt64());
        Assert.Equal(view.Progress[0].Link, failed.GetProperty("operationId").GetInt64());
        Assert.Same(callbacks, fixture.Controller.FrozenCapture!.SlowCallbacks);
        Assert.Equal(original, callbacks.Records);
        Assert.Equal(0, callbacks.Discarded);
        Assert.Equal(1, callbacks.Lost);
    }

    private static void RunShutdownTest(bool failDraw)
    {
        Action? onReadSource = null;
        var sourceReads = 0;
        using var fixture = new NativeFixture(getOverlaySource: () =>
        {
            sourceReads++;
            onReadSource?.Invoke();
            return FrameTimingSource.DxgiPresent;
        });
        Assert.True(fixture.Recorder.SetEnabled(true));
        fixture.FrameUntil(() => fixture.Controller.Readout is not null);
        var readout = fixture.Controller.Readout;

        Task? shutdown = null;
        var failure = new InvalidOperationException("Injected failure during timing monitor shutdown.");
        onReadSource = () =>
        {
            // Start shutdown while the admitted draw is still in DrawControls.
            onReadSource = null;
            shutdown = Task.Factory.StartNew(
                fixture.Window.Shutdown,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(SpinWait.SpinUntil(() => !fixture.Window.DrawConditions(), TimeSpan.FromSeconds(10)));
            Assert.False(shutdown.IsCompleted);
            Assert.Same(readout, fixture.Controller.Readout);

            if (failDraw)
                throw failure;
        };

        if (failDraw)
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => fixture.Frame()));
        else
            fixture.Frame();

        Assert.NotNull(shutdown);
        Assert.True(shutdown.Wait(TimeSpan.FromSeconds(10)));
        Assert.Null(fixture.Controller.Readout);

        // Calling Draw directly simulates a host that checked DrawConditions before shutdown.
        var readsAtShutdown = sourceReads;
        fixture.Frame();
        Assert.Equal(readsAtShutdown, sourceReads);
        Assert.Null(fixture.Controller.Readout);
    }

    private static void RunDrawFailureTest()
    {
        var failure = new InvalidOperationException("Injected timing monitor draw failure.");
        var failDraw = false;
        using var fixture = new NativeFixture(
            getOverlaySource: () => failDraw ? throw failure : FrameTimingSource.DxgiPresent);
        Assert.True(fixture.Recorder.SetEnabled(true));
        RecordUpdate();
        Thread.Sleep(40);
        RecordUpdate();
        fixture.FrameUntil(() => Cadence()?.EntryCount == 2);
        var detail = SelectPlotSample(fixture, Cadence()!.Samples, 0);

        failDraw = true;
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => fixture.Frame()));
        Assert.Null(fixture.Controller.Readout);
        Assert.Null(fixture.Controller.HitchDetail);
        Assert.True(fixture.Window.IsOpen);
        Assert.True(fixture.Controller.IsEnabled);

        failDraw = false;
        RecordUpdate();
        fixture.FrameUntil(() => Cadence()?.EntryCount == 3);
        Assert.Equal(detail.SessionId, fixture.Controller.Readout!.Summary.SessionId);
        Assert.Null(fixture.Controller.HitchDetail);

        FrameTimingCadenceView? Cadence() =>
            fixture.Controller.Readout?.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);

        void RecordUpdate()
        {
            var update = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
            update.End();
        }
    }

    private static void RunDrawSuppressionTest()
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        using var fixture = new NativeFixture();
        using var frameworkDestroy = new CancellationTokenSource();
        var framework = RuntimeHelpers.GetUninitializedObject(typeof(Framework));
        typeof(Framework).GetField("frameworkDestroy", privateInstance)!.SetValue(framework, frameworkDestroy);
        var manager = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
        typeof(InterfaceManager).GetField("framework", privateInstance)!.SetValue(manager, framework);
        var display = typeof(InterfaceManager).GetMethod("Display", privateInstance)!.CreateDelegate<Action>(manager);
        var dispatched = false;
        manager.Draw += () => dispatched = true;
        manager.DrawSuppressed += fixture.Window.StopReadout;
        manager.IsDispatchingEvents = true;

        Assert.True(fixture.Recorder.SetEnabled(true));
        RecordUpdate();
        Thread.Sleep(40);
        RecordUpdate();
        fixture.FrameUntil(() => Cadence()?.EntryCount == 2);
        var sessionId = fixture.Controller.Readout!.Summary.SessionId;
        SelectPlotSample(fixture, Cadence()!.Samples, 0);

        var readoutJob = typeof(FrameTimingMonitorController).GetField("readoutJob", privateInstance)!;
        var lifecycle = (Lock)typeof(FrameTimingRecorder).GetField("lifecycle", privateInstance)!.GetValue(fixture.Recorder)!;
        fixture.FrameUntil(() => readoutJob.GetValue(fixture.Controller) is null);
        Task pendingRefresh;
        // Block the refresh in the recorder until draw suppression invalidates it.
        using (lifecycle.EnterScope())
        {
            fixture.FrameUntil(() => readoutJob.GetValue(fixture.Controller) is Task);
            pendingRefresh = Assert.IsAssignableFrom<Task>(readoutJob.GetValue(fixture.Controller));
            Assert.False(pendingRefresh.IsCompleted);
            Assert.NotNull(fixture.Controller.Readout);
            Assert.NotNull(fixture.Controller.HitchDetail);

            manager.IsDispatchingEvents = false;
            display();
            Assert.False(dispatched);
            Assert.Null(fixture.Controller.Readout);
            Assert.Null(fixture.Controller.HitchDetail);
            Assert.True(fixture.Window.IsOpen);
            Assert.True(fixture.Controller.IsEnabled);
        }

        Assert.True(pendingRefresh.Wait(TimeSpan.FromSeconds(10)));
        RecordUpdate();
        manager.IsDispatchingEvents = true;
        fixture.Frame();
        Assert.Null(fixture.Controller.Readout);
        fixture.FrameUntil(() => Cadence()?.EntryCount == 3);
        Assert.Equal(sessionId, fixture.Controller.Readout!.Summary.SessionId);

        FrameTimingCadenceView? Cadence() =>
            fixture.Controller.Readout?.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);

        void RecordUpdate()
        {
            var update = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
            update.End();
        }
    }

    private static void RunNativePlotTest()
    {
        using var fixture = new NativeFixture();
        fixture.Frame();
        Assert.False(fixture.Controller.IsEnabled);
        Assert.Null(fixture.Controller.Readout);
        Assert.True(ImGui.GetDrawData().TotalVtxCount > 0);

        fixture.Controller.SetEnabled(true);
        fixture.FrameUntil(() => fixture.Controller.IsEnabled && !fixture.Controller.IsChangingCollection);
        var firstUpdate = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        var nativeUpdate = firstUpdate.Begin(FrameTimingSpan.FrameworkNativeUpdate);
        Thread.Sleep(40);
        nativeUpdate.End();
        firstUpdate.End();
        var secondUpdate = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        secondUpdate.End();

        var kernel = fixture.Recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
        var step = kernel.Begin(FrameTimingSpan.Step);
        var snapshot = step.CreateSnapshot(Stopwatch.GetTimestamp());
        step.RecordPublication(snapshot);
        step.End();
        kernel.End();
        var overlay = fixture.Recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _);
        var replay = overlay.Begin(FrameTimingSpan.MainReplay);
        replay.End(FrameTimingOutcome.Completed, FrameTimingTarget.Display, snapshot: snapshot);
        overlay.End();

        fixture.Controller.SetEnabled(false);
        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.Collecting: false });
        var range = fixture.Controller.Readout!;
        Assert.Equal(1, range.MainUiAge.Statistics.Count);
        Assert.Contains(range.Phases, phase => phase.Span == FrameTimingSpan.Step);
        var cadence = range.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate).Samples;
        var hitch = Assert.Single(cadence.Hitches);
        Assert.Equal(1, cadence.Statistics.OverBudget);

        fixture.Frame(() =>
        {
            foreach (var name in new[] { "Callback cadence", "Phase elapsed", "Main UI age at replay entry" })
            {
                var plot = ImPlot.GetPlot(name);
                Assert.False(plot.IsNull);
                Assert.True(plot.Axes[(int)ImAxis.X1].HasLabel());
                ref var y = ref plot.Axes[(int)ImAxis.Y1];
                Assert.False(y.HasLabel());
                var previousY = float.PositiveInfinity;
                foreach (var tick in y.Ticker.Ticks.AsSpan())
                {
                    if (tick.ShowLabel == 0)
                        continue;

                    Assert.EndsWith(" ms", y.Ticker.GetTextS(tick));
                    Assert.True(previousY - tick.PixelPos >= tick.LabelSize.Y, $"Overlapping labels on {name}.");
                    previousY = tick.PixelPos;
                }

                Assert.True(float.IsFinite(previousY));
            }
        });

        var detail = SelectPlotSample(fixture, cadence, 0);
        Assert.Equal(hitch, detail.Hitch);
        var span = Assert.Single(detail.Records, record => record.Span == FrameTimingSpan.FrameworkNativeUpdate);
        Assert.Equal(FrameTimingOutcome.Completed, span.Outcome);
        Assert.Equal(Environment.CurrentManagedThreadId, span.ThreadId);
    }

    private static void RunRetainedPhaseSelectionTest()
    {
        const string fullPhase = "Full game update / Game update";
        const string nativePhase = "Original native update / Game update";
        using var fixture = new NativeFixture();
        Assert.True(fixture.Recorder.SetEnabled(true));
        Thread.Sleep(20);
        var update = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        Thread.Sleep(20);
        var native = update.Begin(FrameTimingSpan.FrameworkNativeUpdate);
        Thread.Sleep(20);
        native.End();
        update.End();
        Assert.True(fixture.Recorder.SetEnabled(false));
        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });

        var phases = fixture.Controller.Readout!.Phases;
        var original = Assert.Single(phases, phase => phase.Span == FrameTimingSpan.FrameworkNativeUpdate).Samples;
        var full = Assert.Single(phases, phase => phase.Span == FrameTimingSpan.FrameworkUpdate).Samples;

        ChoosePhase(nativePhase);
        Assert.Contains("Time inside the game's own update", fixture.LoggedFrame());
        var selected = SelectPlotSample(fixture, original, 0, "Phase elapsed");
        Assert.Equal(original.Hitches[0], selected.Hitch);
        Assert.Contains(selected.Records, record => record.Span == FrameTimingSpan.FrameworkUpdate);
        Assert.Contains(selected.Records, record => record.Span == FrameTimingSpan.FrameworkNativeUpdate);

        ChoosePhase(fullPhase);
        Assert.Equal(selected.Hitch, fixture.Controller.HitchDetail?.Hitch);
        var text = ReadText();
        Assert.Contains($"{{ {fullPhase} }} Plotted phase", text);
        Assert.Contains("The whole game update", text);
        Assert.Contains($"Original native update {original.Milliseconds[0]:F3} ms · Game update", text);

        Assert.Equal(full.Hitches[0], SelectPlotSample(fixture, full, 0, "Phase elapsed").Hitch);
        Assert.Contains($"Full game update {full.Milliseconds[0]:F3} ms · Game update", ReadText());

        void ChoosePhase(string label)
        {
            fixture.Frame(() => ImGuiP.ActivateItem(ImGui.GetID("Plotted phase"u8)));
            fixture.Frame(() =>
            {
                var context = ImGui.GetCurrentContext();
                var popup = context.NavWindow;
                Assert.False(popup.IsNull);
                Assert.Equal(Assert.Single(context.OpenPopupStack).PopupId, popup.PopupId);
                ImGuiP.ActivateItem(ImGuiP.GetID(popup, label));
            });
            fixture.Frame();
        }

        string ReadText()
        {
            var log = string.Empty;
            fixture.Frame(
                () =>
                {
                    log = Encoding.UTF8.GetString(ImGui.GetCurrentContext().LogBuffer.Buf.AsSpan()[..^1]);
                    ImGui.LogFinish();
                },
                beforeDraw: () => ImGuiP.LogToBuffer(0));
            return log;
        }
    }

    private static void RunClearSelectionTest()
    {
        using var fixture = new NativeFixture();
        Assert.True(fixture.Recorder.SetEnabled(true));
        RecordUpdate();
        Thread.Sleep(40);
        RecordUpdate();
        fixture.FrameUntil(() => Cadence()?.EntryCount == 2);

        var detail = SelectPlotSample(fixture, Cadence()!.Samples, 0);
        var wideButton = fixture.GetVisibleControlRect("Clear selection");
        fixture.WindowWidth = 280;
        var narrowButton = fixture.GetVisibleControlRect("Clear selection");
        Assert.True(narrowButton.Min.X < wideButton.Min.X);
        fixture.Click((narrowButton.Min + narrowButton.Max) / 2);
        Assert.Null(fixture.Controller.HitchDetail);
        Assert.False(fixture.Controller.IsReadingHitch);
        Assert.True(fixture.Controller.IsEnabled);

        RecordUpdate();
        fixture.FrameUntil(() => Cadence()?.EntryCount == 3);
        Assert.Equal(detail.SessionId, fixture.Controller.Readout!.Summary.SessionId);
        Assert.Null(fixture.Controller.HitchDetail);

        FrameTimingCadenceView? Cadence() =>
            fixture.Controller.Readout?.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);

        void RecordUpdate()
        {
            var update = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
            update.End();
        }
    }

    private static void RunPlotWheelTest(string plotName)
    {
        using var fixture = new NativeFixture { WindowHeight = 610 };
        Assert.True(fixture.Recorder.SetEnabled(true));
        fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _).End();
        Assert.True(fixture.Recorder.SetEnabled(false));
        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });

        var mouse = Vector2.Zero;
        fixture.Frame(() =>
        {
            Assert.True(ImGui.GetScrollMaxY() > 0);
            var plot = ImPlot.GetPlot(plotName);
            Assert.False(plot.IsNull);
            mouse = (plot.PlotRect.Min + plot.PlotRect.Max) / 2;
            var clip = ImGuiP.GetCurrentWindowRead().InnerClipRect;
            Assert.InRange(mouse.X, clip.Min.X, clip.Max.X);
            Assert.InRange(mouse.Y, clip.Min.Y, clip.Max.Y);
        });

        var io = ImGui.GetIO();
        io.AddMousePosEvent(mouse.X, mouse.Y);
        var limits = default((double XMin, double XMax, double YMin, double YMax));
        fixture.Frame(() =>
        {
            Assert.True(ImPlot.GetPlot(plotName).Hovered);
            Assert.Equal(0, ImGui.GetScrollY());
            limits = GetLimits();
        });

        io.AddMouseWheelEvent(0, -1);
        fixture.Frame(() =>
        {
            Assert.True(ImGui.GetScrollY() > 0);
            Assert.Equal(limits, GetLimits());
        });

        (double XMin, double XMax, double YMin, double YMax) GetLimits()
        {
            var plot = ImPlot.GetPlot(plotName);
            var x = plot.Axes[(int)ImAxis.X1].Range;
            var y = plot.Axes[(int)ImAxis.Y1].Range;
            return (x.Min, x.Max, y.Min, y.Max);
        }
    }

    private static void RunDenseHitchTableTest()
    {
        using var fixture = new NativeFixture(capacity: 256);
        Assert.True(fixture.Recorder.SetEnabled(true));
        var update = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        for (var i = 0; i < FrameTimingRange.MaxHitchRecords; i++)
            update.Begin(FrameTimingSpan.FrameworkNativeUpdate).End(nativeStatus: i);
        update.End();
        Thread.Sleep(20);
        fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _).End();
        Thread.Sleep(20);
        Assert.True(fixture.Recorder.SetEnabled(false));
        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });

        var withoutDetails = MeasureDrawAllocations();
        var cadence = fixture.Controller.Readout!.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
        var detail = SelectPlotSample(fixture, cadence.Samples, 0);
        Assert.Equal(FrameTimingRange.MaxHitchRecords, detail.Records.Length);

        var withDetails = MeasureDrawAllocations();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Average managed bytes per draw were {withoutDetails:N0} before selection and {withDetails:N0} with {detail.Records.Length} hitch records.");
        Assert.True(withDetails <= withoutDetails + 4096,
            $"Hitch details added {withDetails - withoutDetails:N0} managed bytes per draw.");

        fixture.Frame(() =>
        {
            var table = GetHitchTable();
            Assert.InRange(table.CurrentRow, 1, 16);
            var child = table.InnerWindow;
            Assert.True(child.ScrollMax.Y >= (detail.Records.Length - 16) * ImGui.GetTextLineHeight());
            ImGuiP.SetScrollY(child, child.ScrollMax.Y);
        });
        fixture.Frame(() =>
        {
            var table = GetHitchTable();
            Assert.InRange(table.CurrentRow, 1, 16);
            Assert.Equal(table.InnerWindow.ScrollMax.Y, table.InnerWindow.Scroll.Y);
        });

        static ImGuiTablePtr GetHitchTable()
        {
            var table = ImGuiP.TableFindByID(ImGui.GetID("Selected span details"u8));
            Assert.False(table.IsNull);
            return table;
        }

        long MeasureDrawAllocations()
        {
            const int frames = 8;
            long started = 0;
            long bytes = 0;
            for (var i = 0; i < frames; i++)
                fixture.Frame();
            for (var i = 0; i < frames; i++)
            {
                fixture.Frame(
                    () => bytes += GC.GetAllocatedBytesForCurrentThread() - started,
                    () => started = GC.GetAllocatedBytesForCurrentThread());
            }

            return bytes / frames;
        }
    }

    private static void RunHistoryReadoutStatusTest(bool reopenStoppedSession)
    {
        const string preparing = "Preparing the timing readout…";
        const string noSession = "No timing session has been recorded.";
        using var fixture = new NativeFixture();

        long? stoppedSession = null;
        if (reopenStoppedSession)
        {
            Assert.True(fixture.Recorder.SetEnabled(true));
            var update = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
            update.End();
            Assert.True(fixture.Recorder.SetEnabled(false));
            fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });
            stoppedSession = fixture.Controller.Readout!.Summary.SessionId;

            fixture.Window.IsOpen = false;
            fixture.Window.OnClose();
            Assert.Null(fixture.Controller.Readout);
            fixture.Window.IsOpen = true;
        }

        var text = string.Empty;
        fixture.Frame(ReadLoggedText, BeginLog);
        Assert.Contains(preparing, text);
        Assert.DoesNotContain(noSession, text);

        if (stoppedSession is { } sessionId)
        {
            fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });
            var reopened = fixture.Controller.Readout!;
            Assert.Equal(sessionId, reopened.Summary.SessionId);
            Assert.Equal(1, reopened.Cadence.Single(static series => series.Source == FrameTimingSource.FrameworkUpdate).EntryCount);
        }
        else
        {
            fixture.FrameUntil(() => text.Contains(noSession, StringComparison.Ordinal), ReadLoggedText, BeginLog);
            Assert.DoesNotContain(preparing, text);
        }

        static void BeginLog() => ImGuiP.LogToBuffer(0);

        void ReadLoggedText()
        {
            text = Encoding.UTF8.GetString(ImGui.GetCurrentContext().LogBuffer.Buf.AsSpan()[..^1]);
            ImGui.LogFinish();
        }
    }

    private static void RunChangedTargetRateTest()
    {
        const string preparing = "Preparing the timing readout…";
        var clock = new ManualClock();
        using var fixture = new NativeFixture(timeProvider: clock);
        Assert.True(fixture.Recorder.SetEnabled(true));
        var pin = fixture.Recorder.Begin(FrameTimingSpan.FrameworkUpdate, out var admission);
        var session = admission.Session;
        var endTick = session.StartedTick + (Stopwatch.Frequency / 100);
        WriteCadence(session.StartedTick);
        WriteCadence(endTick);
        Assert.True(SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() > endTick, TimeSpan.FromSeconds(1)));
        pin.End();
        Assert.True(fixture.Recorder.SetEnabled(false));

        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });
        var initial = fixture.Controller.Readout!;
        Assert.Contains($"Frame budget {1000.0 / 60:F2} ms", fixture.LoggedFrame());
        Assert.Equal(0, OverBudget(initial));

        // Enter an exact rate through the slider's numeric input mode.
        fixture.Frame(beforeDraw: () => ImGui.GetCurrentContext().NavActivateInputId = ImGui.GetID("Target rate"u8));
        var io = ImGui.GetIO();
        io.AddInputCharacters("120"u8);
        var pending = fixture.LoggedFrame();
        Assert.Contains(preparing, pending);
        Assert.DoesNotContain("Frame budget", pending);
        Assert.DoesNotContain("Game update", pending);

        io.AddKeyEvent(ImGuiKey.Enter, true);
        fixture.Frame();
        io.AddKeyEvent(ImGuiKey.Enter, false);
        Assert.Contains("120 fps", fixture.LoggedFrame());

        clock.AdvanceRefreshInterval();
        fixture.FrameUntil(() => fixture.Controller.Readout is { } range && !ReferenceEquals(initial, range));
        var updated = fixture.LoggedFrame();
        Assert.DoesNotContain(preparing, updated);
        Assert.Contains($"Frame budget {1000.0 / 120:F2} ms", updated);
        Assert.Equal(1, OverBudget(fixture.Controller.Readout!));

        var wideHistory = fixture.GetVisibleControlRect("Visible history", isSlider: true);
        var wideRate = fixture.GetVisibleControlRect("Target rate", isSlider: true);
        Assert.Equal(wideHistory.Min.Y, wideRate.Min.Y);

        fixture.WindowWidth = 280;
        var narrowHistory = fixture.GetVisibleControlRect("Visible history", isSlider: true);
        var narrowRate = fixture.GetVisibleControlRect("Target rate", isSlider: true);
        Assert.Equal(narrowHistory.Min.X, narrowRate.Min.X);
        Assert.True(narrowRate.Min.Y > narrowHistory.Min.Y);
        fixture.Click(new(narrowRate.Max.X - 2, (narrowRate.Min.Y + narrowRate.Max.Y) / 2));
        clock.AdvanceRefreshInterval();
        fixture.FrameUntil(() => fixture.Controller.Readout is { BudgetMilliseconds: <= 2.5 });

        static int OverBudget(FrameTimingRange range) =>
            range.Cadence.Single(static series => series.Source == FrameTimingSource.FrameworkUpdate).Samples.Statistics.OverBudget;

        void WriteCadence(long tick)
        {
            var entry = new FrameTimingRecord(session.NextOperationId(), tick, tick, Environment.CurrentManagedThreadId,
                FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence);
            session.Buffer.BeginWrite(out var sequence);
            session.Buffer.Write(sequence, entry);
        }
    }

    private static void RunStoppedHistoryTest()
    {
        using var fixture = new NativeFixture(beforeStopCommit: recorder =>
        {
            if (!recorder.IsEnabled)
                return;

            // Complete a callback between the last confirmed admission tick and the stop cutoff.
            var hookTick = Stopwatch.GetTimestamp();
            SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() > hookTick);
            var present = recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
            var presentEnd = present.End();
            SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() > presentEnd);
        });
        Assert.True(fixture.Recorder.SetEnabled(true));
        var update = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        Assert.True(fixture.Recorder.SetEnabled(false));
        update.End();

        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });
        var confirmed = fixture.Controller.Readout!;
        Assert.Equal(confirmed.Summary.AdmissionConfirmedThroughTick, confirmed.EndTick);
        Assert.True(confirmed.EndTick < confirmed.Summary.CutoffTick);
        Assert.True(confirmed.CoverageComplete);
        var cadence = UpdateCadence(confirmed);
        Assert.True(cadence.CoverageComplete);
        Assert.True(cadence.TrailingGapIsLowerBound);
        Assert.NotNull(cadence.UnfinishedEntry);
        Assert.DoesNotContain(confirmed.Phases, static phase => phase.Span == FrameTimingSpan.KernelPresent);

        fixture.Frame(
            () =>
            {
                var log = Encoding.UTF8.GetString(ImGui.GetCurrentContext().LogBuffer.Buf.AsSpan()[..^1]);
                ImGui.LogFinish();
                Assert.Contains("ms before the stop cutoff", log);
                Assert.Contains("before the selected range ended.", log);
                ImGuiP.ActivateItem(ImGui.GetID("Include uncertain stop boundary"u8));
            },
            beforeDraw: () => ImGuiP.LogToBuffer(0));
        fixture.FrameUntil(() => fixture.Controller.Readout?.EndTick == confirmed.Summary.CutoffTick);
        var full = fixture.Controller.Readout!;
        Assert.False(full.CoverageComplete);
        Assert.False(UpdateCadence(full).TrailingGapIsLowerBound);
        Assert.Contains(full.Phases, static phase => phase.Span == FrameTimingSpan.KernelPresent);

        static FrameTimingCadenceView UpdateCadence(FrameTimingRange range) =>
            range.Cadence.Single(static series => series.Source == FrameTimingSource.FrameworkUpdate);
    }

    private static void RunCadenceCoverageTest(bool dropTrailingEntry, string expectedCoverage)
    {
        const int entryCount = 5;
        using var fixture = new NativeFixture(capacity: entryCount);
        Assert.True(fixture.Recorder.SetEnabled(true));
        var pin = fixture.Recorder.Begin(FrameTimingSpan.FrameworkUpdate, out var admission);
        var session = admission.Session;
        var buffer = session.Buffer;

        // Reserve the trailing entry's sequence early so newer writes take its slot.
        long delayed = 0;
        if (dropTrailingEntry)
            buffer.BeginWrite(out delayed);

        var lastEntryTick = session.StartedTick;
        for (var i = 0; i < entryCount; i++)
        {
            lastEntryTick = buffer.BeginWrite(out var sequence);
            buffer.Write(sequence, Entry(lastEntryTick));
        }

        if (dropTrailingEntry)
        {
            SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() > lastEntryTick);
            buffer.Write(delayed, Entry(Stopwatch.GetTimestamp()));
        }
        else
        {
            buffer.BeginCadenceWrite();
        }

        try
        {
            fixture.FrameUntil(() => fixture.Controller.Readout is not null);
            Assert.Equal(dropTrailingEntry ? 1 : 0, fixture.Controller.Readout!.Summary.DroppedRecords);
            fixture.Frame(
                () =>
                {
                    var text = Encoding.UTF8.GetString(ImGui.GetCurrentContext().LogBuffer.Buf.AsSpan()[..^1]);
                    ImGui.LogFinish();
                    var row = Assert.Single(text.Split('\n'),
                        line => line.TrimStart().StartsWith("| Game update |", StringComparison.Ordinal));
                    var columns = row.Trim().Trim('|').Split('|', StringSplitOptions.TrimEntries);
                    Assert.EndsWith(" ms (incomplete)", columns[^2]);
                    Assert.Equal(expectedCoverage, columns[^1]);
                },
                beforeDraw: () => ImGuiP.LogToBuffer(0));
        }
        finally
        {
            if (!dropTrailingEntry)
                buffer.CancelCadenceWrite();

            pin.End();
        }

        FrameTimingRecord Entry(long tick) => new(
            session.NextOperationId(), tick, tick, Environment.CurrentManagedThreadId,
            FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence);
    }

    private static void RunCadenceLegendTest()
    {
        using var fixture = new NativeFixture();
        fixture.Recorder.SetRoute(new(SwapChainOrder.ReShadeAboveSystem, PresentationRoute.Dxgi, RouteReason.Ready));
        Assert.True(fixture.Recorder.SetEnabled(true));
        var pin = fixture.Recorder.Begin(FrameTimingSpan.FrameworkUpdate, out var admission);
        var session = admission.Session;
        var startTick = session.StartedTick;
        // Keep DXGI below the frame budget so hiding the budget line lowers the axis maximum.
        var endTick = startTick + (Stopwatch.Frequency / 125);
        var outlierTick = endTick + Stopwatch.Frequency;
        WriteCadence(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, startTick);
        WriteCadence(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, startTick);
        WriteCadence(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, endTick);
        WriteCadence(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, endTick);
        WriteCadence(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, endTick + (Stopwatch.Frequency / 250));
        WriteCadence(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, outlierTick);

        // Keep the outlier inside the stopped readout and away from the right edge of the plot.
        var cutoff = outlierTick + (Stopwatch.Frequency / 200);
        while (Stopwatch.GetTimestamp() < cutoff)
            Thread.Sleep(1);
        pin.End();

        fixture.Controller.SetEnabled(false);
        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });
        var range = fixture.Controller.Readout!;
        var gameUpdate = range.Cadence.Single(static series => series.Source == FrameTimingSource.FrameworkUpdate).Samples;
        var dxgiPresent = range.Cadence.Single(static series => series.Source == FrameTimingSource.DxgiPresent).Samples;
        Assert.Equal(2, gameUpdate.Hitches.Length);
        Assert.Equal(2, dxgiPresent.Hitches.Length);
        var outlier = gameUpdate.Milliseconds[1];
        Assert.Equal(1000, outlier);
        var visibleMax = dxgiPresent.Milliseconds.Max();
        Assert.True(range.BudgetMilliseconds > visibleMax);
        Assert.Equal(gameUpdate.Seconds[0], dxgiPresent.Seconds[0]);
        Assert.Equal(gameUpdate.Milliseconds[0], dxgiPresent.Milliseconds[0]);

        Assert.Equal(gameUpdate.Hitches[0], SelectPlotSample(fixture, gameUpdate, 0).Hitch);

        var firstLegendIcon = Vector2.Zero;
        var budgetLegendPosition = Vector2.Zero;
        var budgetLegendIndex = 0;
        var initialMax = 0d;
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot("Callback cadence"u8);
            Assert.False(plot.IsNull);
            initialMax = plot.Axes[(int)ImAxis.Y1].Range.Max;
            Assert.True(initialMax >= outlier);
            Assert.Equal("Game update", ImPlot.GetLegendLabelS(ref plot.Items, 0));
            var padding = ImPlot.GetStyle().LegendInnerPadding;
            var halfIcon = ImGui.GetTextLineHeight() / 2;
            firstLegendIcon = plot.Items.Legend.Rect.Min + padding + new Vector2(halfIcon);
            budgetLegendIndex = ImPlot.GetLegendCount(ref plot.Items) - 1;
            var budgetLabel = ImPlot.GetLegendLabelS(ref plot.Items, budgetLegendIndex);
            Assert.Equal("Frame budget", budgetLabel);
            budgetLegendPosition = new Vector2(
                plot.Items.Legend.Rect.Max.X - padding.X - (ImGui.CalcTextSize(budgetLabel).X / 2),
                firstLegendIcon.Y);
        });

        fixture.Click(firstLegendIcon);
        var budgetMax = 0d;
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot("Callback cadence"u8);
            ref var y = ref plot.Axes[(int)ImAxis.Y1];
            budgetMax = y.Range.Max;
            Assert.InRange(range.BudgetMilliseconds, y.Range.Min, budgetMax);
            Assert.True(budgetMax < outlier);
        });

        fixture.Click(budgetLegendPosition);
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot("Callback cadence"u8);
            Assert.False(ImPlot.GetLegendItem(ref plot.Items, budgetLegendIndex).Show);
            ref var y = ref plot.Axes[(int)ImAxis.Y1];
            Assert.InRange(visibleMax, y.Range.Min, y.Range.Max);
            Assert.True(y.Range.Max < range.BudgetMilliseconds, $"The hidden budget still sets the axis maximum to {y.Range.Max:F2} ms.");
            var separation = Math.Abs(ToPixels(y, dxgiPresent.Milliseconds[0]) - ToPixels(y, dxgiPresent.Milliseconds[1]));
            Assert.True(separation >= ImGui.GetTextLineHeight(), $"DXGI samples are only {separation:F2} px apart.");
        });
        Assert.Equal(dxgiPresent.Hitches[0], SelectPlotSample(fixture, dxgiPresent, 0).Hitch);

        fixture.Click(budgetLegendPosition);
        fixture.Frame(() => Assert.Equal(budgetMax, ImPlot.GetPlot("Callback cadence"u8).Axes[(int)ImAxis.Y1].Range.Max));

        fixture.Click(firstLegendIcon);
        fixture.Frame(() => Assert.Equal(initialMax, ImPlot.GetPlot("Callback cadence"u8).Axes[(int)ImAxis.Y1].Range.Max));
        Assert.Equal(gameUpdate.Hitches[0], SelectPlotSample(fixture, gameUpdate, 0).Hitch);

        void WriteCadence(FrameTimingSource source, FrameTimingSpan span, long tick)
        {
            var entry = new FrameTimingRecord(session.NextOperationId(), tick, tick, Environment.CurrentManagedThreadId,
                source, span, FrameTimingRecordKind.Cadence, Role: source == FrameTimingSource.DxgiPresent ? FrameTimingRole.Draw : default);
            session.Buffer.BeginWrite(out var sequence);
            session.Buffer.Write(sequence, entry);
            if (source == FrameTimingSource.DxgiPresent)
            {
                session.Buffer.BeginWrite(out sequence);
                session.Buffer.Write(sequence, entry with
                {
                    Span = FrameTimingSpan.MainDelivery, Kind = FrameTimingRecordKind.Point, Target = FrameTimingTarget.Display,
                });
            }
        }
    }

    private static void RunNarrowCadenceLegendTest()
    {
        using var fixture = new NativeFixture(getOverlaySource: () => FrameTimingSource.ReShadePresent);
        fixture.Recorder.SetRoute(new(SwapChainOrder.ReShadeAboveSystem, PresentationRoute.Present, RouteReason.Ready));
        Assert.True(fixture.Recorder.SetEnabled(true));
        RecordCallbacks();
        Thread.Sleep(10);
        RecordCallbacks();
        Assert.True(fixture.Recorder.SetEnabled(false));
        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot("Callback cadence"u8);
            Assert.True(plot.Items.Legend.Flags.HasFlag(ImPlotLegendFlags.Horizontal));
        });

        string[] labels = ["Game update", "Kernel Present", "ReShade Present (event 74)", "Frame budget"];
        var toggles = new Vector2[labels.Length];
        fixture.WindowWidth = 280;
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot("Callback cadence"u8);
            var legend = plot.Items.Legend;
            Assert.InRange(legend.Rect.Min.X, plot.FrameRect.Min.X, plot.FrameRect.Max.X);
            Assert.InRange(legend.Rect.Max.X, plot.FrameRect.Min.X, plot.FrameRect.Max.X);
            Assert.False(legend.Flags.HasFlag(ImPlotLegendFlags.Horizontal));
            Assert.Equal(labels.Length, ImPlot.GetLegendCount(ref plot.Items));

            var style = ImPlot.GetStyle();
            var lineHeight = ImGui.GetTextLineHeight();
            var firstIcon = legend.Rect.Min + style.LegendInnerPadding + new Vector2(lineHeight / 2);
            for (var i = 0; i < toggles.Length; i++)
            {
                Assert.Equal(labels[i], ImPlot.GetLegendLabelS(ref plot.Items, i));
                toggles[i] = firstIcon + new Vector2(0, i * (lineHeight + style.LegendSpacing.Y));
            }
        });

        for (var i = 0; i < toggles.Length; i++)
        {
            fixture.Click(toggles[i]);
            fixture.Frame(() =>
            {
                var plot = ImPlot.GetPlot("Callback cadence"u8);
                Assert.False(ImPlot.GetLegendItem(ref plot.Items, i).Show);
            });
        }

        fixture.WindowWidth = 1000;
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot("Callback cadence"u8);
            Assert.True(plot.Items.Legend.Flags.HasFlag(ImPlotLegendFlags.Horizontal));
            for (var i = 0; i < toggles.Length; i++)
                Assert.False(ImPlot.GetLegendItem(ref plot.Items, i).Show);
        });

        ImGui.GetIO().FontGlobalScale = 3f;
        fixture.WindowWidth = 280;
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot("Callback cadence"u8);
            Assert.True(plot.Flags.HasFlag(ImPlotFlags.NoLegend));
        });

        var menu = fixture.GetVisibleControlRect("##Cadence series");
        fixture.Click((menu.Min + menu.Max) / 2);
        for (var i = 0; i < labels.Length; i++)
        {
            var toggle = fixture.GetVisibleControlRect(labels[i], inPopup: true);
            fixture.Click((toggle.Min + toggle.Max) / 2);
            fixture.Frame(() =>
            {
                var plot = ImPlot.GetPlot("Callback cadence"u8);
                Assert.True(ImPlot.GetLegendItem(ref plot.Items, i).Show);
            });
        }

        fixture.Click(new Vector2(900, 20));
        ImGui.GetIO().FontGlobalScale = 1f;
        fixture.WindowWidth = 1000;
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot("Callback cadence"u8);
            Assert.False(plot.Flags.HasFlag(ImPlotFlags.NoLegend));
            Assert.True(plot.Items.Legend.Flags.HasFlag(ImPlotLegendFlags.Horizontal));
            for (var i = 0; i < labels.Length; i++)
                Assert.True(ImPlot.GetLegendItem(ref plot.Items, i).Show);
        });

        void RecordCallbacks()
        {
            fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _).End();
            fixture.Recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _).End();
            var overlay = fixture.Recorder.Begin(FrameTimingSource.ReShadePresent, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw);
            overlay.RecordPoint(FrameTimingSpan.MainDelivery, FrameTimingTarget.Display);
            overlay.End(target: FrameTimingTarget.Display);
        }
    }

    private static void RunLiveRefreshSelectionTest(string plotName)
    {
        var clock = new ManualClock();
        using var fixture = new NativeFixture(timeProvider: clock);
        Assert.True(fixture.Recorder.SetEnabled(true));
        var pin = fixture.Recorder.Begin(FrameTimingSpan.FrameworkUpdate, out var admission);
        var session = admission.Session;
        var tenMilliseconds = Stopwatch.Frequency / 100;
        var thread = Environment.CurrentManagedThreadId;
        WriteCadence(2);
        WriteCadence(3);
        WriteMetrics(2, 1);
        WaitPast(6);

        fixture.FrameUntil(() => fixture.Controller.Readout is not null);
        var initial = fixture.Controller.Readout!;
        var initialSeries = GetSeries(initial);
        var expectedHitch = Assert.Single(initialSeries.Hitches);
        if (plotName == "Main UI age at replay entry")
        {
            Assert.Equal(Tick(1), Assert.Single(initialSeries.SampleTicks));
            Assert.Equal((Tick(1) - initial.StartTick) / (double)Stopwatch.Frequency, Assert.Single(initialSeries.Seconds));
        }

        fixture.Frame();
        var mouse = Vector2.Zero;
        fixture.Frame(() => mouse = GetPointPosition(initialSeries));
        var io = ImGui.GetIO();
        io.AddMousePosEvent(mouse.X, mouse.Y);

        // Add an outlier so the refreshed chart moves the original point outside its hit radius.
        WriteCadence(12);
        WriteMetrics(12, 9);
        WaitPast(22);
        pin.End();
        clock.AdvanceRefreshInterval();
        fixture.Frame(() => Assert.Equal(mouse, GetPointPosition(initialSeries)));

        // Complete the refresh between frames so the click targets the chart still on screen.
        var readoutJob = typeof(FrameTimingMonitorController).GetField("readoutJob", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var refresh = Assert.IsAssignableFrom<Task>(readoutJob.GetValue(fixture.Controller));
        Assert.True(refresh.Wait(TimeSpan.FromSeconds(10)));
        Assert.Same(initial, fixture.Controller.Readout);

        io.AddMouseButtonEvent(0, true);
        fixture.Frame();
        io.AddMouseButtonEvent(0, false);
        fixture.FrameUntil(() => fixture.Controller.Readout is { } updated &&
                                 !ReferenceEquals(initial, updated) && !fixture.Controller.IsReadingHitch);

        var refreshedSeries = GetSeries(fixture.Controller.Readout!);
        Assert.Equal(2, refreshedSeries.Hitches.Length);
        Assert.Equal(expectedHitch, refreshedSeries.Hitches[0]);
        fixture.Frame(() => Assert.True(Math.Abs(mouse.Y - GetPointPosition(refreshedSeries).Y) > 9));
        var detail = Assert.IsType<FrameTimingHitchDetail>(fixture.Controller.HitchDetail);
        Assert.Equal(expectedHitch, detail.Hitch);
        if (plotName == "Main UI age at replay entry")
        {
            Assert.Equal(Tick(2), detail.Hitch.StartTick);
            Assert.Equal(Tick(2) + 1, detail.Hitch.EndTick);
            fixture.Frame(
                () =>
                {
                    var text = Encoding.UTF8.GetString(ImGui.GetCurrentContext().LogBuffer.Buf.AsSpan()[..^1]);
                    ImGui.LogFinish();
                    Assert.Contains("0.010 s from session start", text);
                },
                beforeDraw: () => ImGuiP.LogToBuffer(0));
        }

        FrameTimingPlotSeries GetSeries(FrameTimingRange range) => plotName switch
        {
            "Callback cadence" => range.Cadence.Single(static series => series.Source == FrameTimingSource.FrameworkUpdate).Samples,
            "Phase elapsed" => range.Phases.Single(static series => series.Span == FrameTimingSpan.Step).Samples,
            "Main UI age at replay entry" => range.MainUiAge,
            _ => throw new ArgumentOutOfRangeException(nameof(plotName)),
        };

        Vector2 GetPointPosition(FrameTimingPlotSeries series)
        {
            var plot = ImPlot.GetPlot(plotName);
            Assert.False(plot.IsNull);
            ref var x = ref plot.Axes[(int)ImAxis.X1];
            ref var y = ref plot.Axes[(int)ImAxis.Y1];
            var position = new Vector2(ToPixels(x, series.Seconds[0]), ToPixels(y, series.Milliseconds[0]));
            Assert.InRange(position.X, plot.PlotRect.Min.X, plot.PlotRect.Max.X);
            Assert.InRange(position.Y, plot.PlotRect.Min.Y, plot.PlotRect.Max.Y);
            return position;
        }

        long Tick(int offset) => session.StartedTick + (offset * tenMilliseconds);

        void WaitPast(int offset) =>
            Assert.True(SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() > Tick(offset), TimeSpan.FromSeconds(10)));

        void WriteCadence(int offset)
        {
            var tick = Tick(offset);
            Write(new(session.NextOperationId(), tick, tick, thread, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate,
                FrameTimingRecordKind.Cadence));
        }

        void WriteMetrics(int offset, int duration)
        {
            var tick = Tick(offset);
            Write(new(session.NextOperationId(), tick, Tick(offset + duration), thread, FrameTimingSource.KernelPresent,
                FrameTimingSpan.Step, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed));
            Write(new(session.NextOperationId(), tick, tick + 1, thread, FrameTimingSource.DxgiPresent, FrameTimingSpan.MainReplay,
                FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed, SnapshotId: 1, SnapshotAgeTicks: duration * tenMilliseconds,
                SnapshotAgeSampleTick: Tick(offset - 1)));
        }

        void Write(FrameTimingRecord record)
        {
            session.Buffer.BeginWrite(out var sequence);
            session.Buffer.Write(sequence, record);
        }
    }

    private static void RunClippedAgeAxisTest()
    {
        var clock = new ManualClock();
        clock.AdvanceRefreshInterval();
        using var fixture = new NativeFixture(captureClock: clock);
        Assert.True(fixture.Recorder.SetEnabled(true));
        var pin = fixture.Recorder.Begin(FrameTimingSpan.Step, out var admission);
        var session = admission.Session;
        var selectedStart = session.StartedTick + TimeSpan.FromSeconds(3).Ticks;
        WriteReplay(10, -1, 2000);
        WriteReplay(30, 29, 10);
        WriteReplay(50, 49, 20);
        pin.End();
        clock.Advance(TimeSpan.FromSeconds(13));

        fixture.FrameUntil(() => fixture.Controller.Readout is not null);
        var range = fixture.Controller.Readout!;
        Assert.Equal(selectedStart, range.StartTick);
        Assert.Equal(3, range.CompletedReplays);
        Assert.Equal(new FrameTimingStatistics(3, 20, 2000, 2000, 2000, 0), range.MainUiAge.Statistics);
        Assert.Equal<double>([10, 20], range.MainUiAge.Milliseconds);
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot("Main UI age at replay entry"u8);
            Assert.False(plot.IsNull);
            Assert.Equal(21.6, plot.Axes[(int)ImAxis.Y1].Range.Max, precision: 10);
        });

        void WriteReplay(int drawMilliseconds, int sampleMilliseconds, int ageMilliseconds)
        {
            var drawTick = selectedStart + TimeSpan.FromMilliseconds(drawMilliseconds).Ticks;
            var sampleTick = selectedStart + TimeSpan.FromMilliseconds(sampleMilliseconds).Ticks;
            var row = new FrameTimingRecord(
                session.NextOperationId(), drawTick, drawTick + 1, Environment.CurrentManagedThreadId,
                FrameTimingSource.DxgiPresent, FrameTimingSpan.MainReplay, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                SnapshotId: session.NextSnapshotId(), SnapshotAgeTicks: TimeSpan.FromMilliseconds(ageMilliseconds).Ticks, SnapshotAgeSampleTick: sampleTick);
            session.Buffer.BeginWrite(out var sequence);
            session.Buffer.Write(sequence, row);
        }
    }

    private static void RunDenseNativePlotTest()
    {
        const int sampleCount = 1000;
        const int spikeIndex = sampleCount / 2;
        using var fixture = new NativeFixture(capacity: 8192);
        fixture.Recorder.SetRoute(new(SwapChainOrder.ReShadeAboveSystem, PresentationRoute.Dxgi, RouteReason.Ready));
        fixture.Controller.SetEnabled(true);
        fixture.FrameUntil(() => fixture.Controller.IsEnabled && !fixture.Controller.IsChangingCollection);
        var spikeSpan = RecordDenseHistory(fixture.Recorder, sampleCount, spikeIndex);
        fixture.Controller.SetEnabled(false);
        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });
        var range = fixture.Controller.Readout!;
        Assert.Equal(3, range.Cadence.Count(static series => series.Samples.Statistics.Count == sampleCount));
        var cadence = range.Cadence.Single(static series => series.Source == FrameTimingSource.FrameworkUpdate).Samples;
        Assert.Equal(sampleCount, cadence.Statistics.Count);
        Assert.Equal(1, cadence.Statistics.OverBudget);
        Assert.Equal(cadence.Milliseconds[spikeIndex], cadence.Statistics.Max);
        Assert.Equal(spikeSpan.StartTick, cadence.Hitches[spikeIndex].StartTick);
        Assert.Equal(sampleCount, range.MainUiAge.Statistics.Count);
        var phase = Assert.Single(range.Phases, static phase => phase.Span == FrameTimingSpan.Step);
        Assert.Equal(sampleCount, phase.Samples.Statistics.Count);

        fixture.Frame();
        var geometry = GetGeometry();
        fixture.Frame();
        Assert.Same(range, fixture.Controller.Readout);
        Assert.Equal(geometry, GetGeometry());
        // Allow room for the UI and up to two markers per bucket. Drawing all samples exceeds these limits.
        Assert.InRange(geometry.Vertices, 1, 25_000);
        Assert.InRange(geometry.Indices, 1, 60_000);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Dense monitor geometry: {geometry.Vertices:N0} vertices and {geometry.Indices:N0} indices.");

        var wideReadout = fixture.Controller.PlotReadout!;
        fixture.WindowWidth = 600;
        // Require a bucket reduction larger than the change from plot margins settling.
        const int minimumBucketDecrease = 25;
        fixture.FrameUntil(() => fixture.Controller.PlotReadout is { } readout &&
                                 readout.Buckets.Cadence <= wideReadout.Buckets.Cadence - minimumBucketDecrease &&
                                 readout.Buckets.Phase <= wideReadout.Buckets.Phase - minimumBucketDecrease &&
                                 readout.Buckets.Age <= wideReadout.Buckets.Age - minimumBucketDecrease);

        var narrowReadout = fixture.Controller.PlotReadout!;
        Assert.Same(range, narrowReadout.Range);
        Assert.InRange(narrowReadout.GetDisplay(cadence).Seconds.Length, 1, 2 * narrowReadout.Buckets.Cadence);
        Assert.InRange(narrowReadout.GetDisplay(phase.Samples).Seconds.Length, 1, 2 * narrowReadout.Buckets.Phase);
        Assert.InRange(narrowReadout.GetDisplay(range.MainUiAge).Seconds.Length, 1, 2 * narrowReadout.Buckets.Age);

        var detail = SelectPlotSample(fixture, cadence, spikeIndex);
        Assert.Equal(cadence.Hitches[spikeIndex], detail.Hitch);
        Assert.Contains(spikeSpan, detail.Records);
    }

    private static FrameTimingRecord RecordDenseHistory(FrameTimingRecorder recorder, int sampleCount, int spikeIndex)
    {
        var pin = recorder.Begin(FrameTimingSpan.FrameworkUpdate, out var admission);
        var session = admission.Session;
        var spacing = Stopwatch.Frequency / 100_000;
        var spikeDuration = Stopwatch.Frequency / 40;
        var thread = Environment.CurrentManagedThreadId;
        FrameTimingRecord spikeSpan = default;
        long lastUpdateTick = 0;
        for (var i = 0; i <= sampleCount; i++)
        {
            var tick = session.StartedTick + ((i + (i / 2)) * spacing);
            lastUpdateTick = i <= spikeIndex ? tick : tick + spikeDuration;
            var update = session.NextOperationId();
            var kernel = session.NextOperationId();
            var overlay = session.NextOperationId();
            Write(new(update, lastUpdateTick, lastUpdateTick, thread, FrameTimingSource.FrameworkUpdate,
                FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence));
            Write(new(kernel, tick, tick, thread, FrameTimingSource.KernelPresent,
                FrameTimingSpan.KernelPresent, FrameTimingRecordKind.Cadence));
            Write(new(overlay, tick, tick, thread, FrameTimingSource.DxgiPresent,
                FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence, Role: FrameTimingRole.Draw));
            Write(new(overlay, tick, tick, thread, FrameTimingSource.DxgiPresent,
                FrameTimingSpan.MainDelivery, FrameTimingRecordKind.Point, Target: FrameTimingTarget.Display, Role: FrameTimingRole.Draw));

            if (i == spikeIndex)
            {
                spikeSpan = new(update, lastUpdateTick, lastUpdateTick + spikeDuration, thread, FrameTimingSource.FrameworkUpdate,
                    FrameTimingSpan.FrameworkNativeUpdate, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed);
                Write(spikeSpan);
            }

            if (i == sampleCount)
                break;

            var measurement = (1 + (i % 2)) * spacing;
            Write(new(kernel, tick, tick + measurement, thread, FrameTimingSource.KernelPresent,
                FrameTimingSpan.Step, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed));
            Write(new(overlay, tick, tick + spacing, thread, FrameTimingSource.DxgiPresent, FrameTimingSpan.MainReplay,
                FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed, SnapshotId: 1, SnapshotAgeTicks: measurement, Role: FrameTimingRole.Draw));
        }

        // Wait past the last synthetic entry so the stopped readout includes it.
        while (Stopwatch.GetTimestamp() <= lastUpdateTick)
            Thread.Sleep(1);
        pin.End();
        return spikeSpan;

        void Write(FrameTimingRecord record)
        {
            session.Buffer.BeginWrite(out var sequence);
            session.Buffer.Write(sequence, record);
        }
    }

    private static void RunLiveHitchThroughCaptureFinalizationTest()
    {
        var clock = new ManualClock();
        using var fixture = new NativeFixture(timeProvider: clock);
        Assert.True(fixture.Recorder.SetEnabled(true));
        fixture.Controller.StartCapture(TimeSpan.Zero, null, 120, new("Fixture", "", false));
        fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
        Assert.Null(fixture.Controller.CaptureError);

        fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _).End();
        Thread.Sleep(20);
        fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _).End();
        clock.AdvanceRefreshInterval();
        fixture.FrameUntil(() => UpdateCadence()?.EntryCount == 2);

        var detail = SelectPlotSample(fixture, UpdateCadence()!.Samples, 0);
        Assert.True(fixture.Recorder.StopCapture());
        fixture.FrameUntil(() => fixture.Controller.FrozenCapture is not null);

        // Draw after publication even if the recorder finished between the last draw and its predicate.
        var text = fixture.LoggedFrame();
        Assert.Contains("Clear selection", text);
        Assert.Contains("from session start", text);
        Assert.Same(detail, fixture.Controller.HitchDetail);
        Assert.NotSame(fixture.Controller.FrozenCapture!.Summary, fixture.Controller.Readout!.Summary);

        FrameTimingCadenceView? UpdateCadence() =>
            fixture.Controller.Readout?.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
    }

    private static void RunCaptureCapacityPreviewTest()
    {
        using var fixture = new NativeFixture();
        fixture.Controller.SetEnabled(true);
        fixture.FrameUntil(() => fixture.Controller.IsEnabled && !fixture.Controller.IsChangingCollection);
        fixture.ClickControl("Captures###FrameTimingCaptures");

        var manualCapacity = fixture.Recorder.GetCaptureCapacity(null);
        var defaultTimedCapacity = fixture.Recorder.GetCaptureCapacity(TimeSpan.FromSeconds(60));
        AssertPreview(defaultTimedCapacity, FrameTimingCaptureLimits.DefaultPlanningCyclesPerSecond);

        ChangeCaptureSlider(expectedRate: true);
        var highRefreshCapacity = fixture.Recorder.GetCaptureCapacity(TimeSpan.FromSeconds(60), 240);
        Assert.NotEqual(defaultTimedCapacity, highRefreshCapacity);
        AssertPreview(highRefreshCapacity, 240);

        ChangeCaptureSlider(expectedRate: false);
        var longTimedCapacity = fixture.Recorder.GetCaptureCapacity(TimeSpan.FromSeconds(300), 240);
        Assert.NotEqual(manualCapacity, longTimedCapacity);
        AssertPreview(longTimedCapacity, 240);

        void AssertPreview(int timedCapacity, int cyclesPerSecond)
        {
            var estimatedRecordsPerSecond = (double)cyclesPerSecond * FrameTimingCaptureLimits.PlanningRecordsPerCycle;
            var text = fixture.LoggedFrame();
            Assert.Contains($"Manual capacity: {manualCapacity:N0} records (~{manualCapacity / estimatedRecordsPerSecond:F1} s at {cyclesPerSecond} cycles/s)", text);
            Assert.Contains($"Timed capacity: {timedCapacity:N0} records (~{timedCapacity / estimatedRecordsPerSecond:F1} s at {cyclesPerSecond} cycles/s)", text);
            Assert.Contains("60 fps", text);
        }

        void ChangeCaptureSlider(bool expectedRate)
        {
            fixture.Frame(beforeDraw: () => ImGui.GetCurrentContext().NavActivateInputId =
                              ImGui.GetID(expectedRate ? "Expected callback cycles/s"u8 : "Timed duration"u8));
            var io = ImGui.GetIO();
            io.AddInputCharacters(expectedRate ? "240"u8 : "300"u8);
            fixture.Frame();
            io.AddKeyEvent(ImGuiKey.Enter, true);
            fixture.Frame();
            io.AddKeyEvent(ImGuiKey.Enter, false);
        }
    }

    private static void RunFrozenCaptureViewTest()
    {
        using var fixture = new NativeFixture();
        fixture.Controller.SetEnabled(true);
        fixture.FrameUntil(() => fixture.Controller.IsEnabled && !fixture.Controller.IsChangingCollection);
        fixture.Controller.StartCapture(TimeSpan.Zero, null, 120, new("Fixture", "", false));
        fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
        Assert.Null(fixture.Controller.CaptureError);

        fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _).End();
        Thread.Sleep(20);
        // A stalled renderer contributes an entry point without a completed replay span.
        using (var replay = fixture.Recorder.BeginCapturePoint())
            Assert.True(replay.Record(FrameTimingSpan.CaptureReplayEntry));

        fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _).End();
        fixture.Controller.StopCapture();
        fixture.FrameUntil(() => fixture.Controller.FrozenCapture is not null);
        var frozen = Assert.IsType<FrameTimingFrozenCapture>(fixture.Controller.FrozenCapture);
        Assert.False(ReferenceEquals(frozen.Summary, fixture.Controller.Readout?.Summary));
        fixture.Controller.SetEnabled(false);
        // Publishing the stopped readout can insert an uncertain-boundary control above the capture panel.
        fixture.FrameUntil(() => fixture.Controller.Readout is { Summary.IsFinal: true });

        fixture.ClickControl("Captures###FrameTimingCaptures");
        fixture.ClickControl("Show frozen capture in charts");
        fixture.FrameUntil(() => ReferenceEquals(frozen.Summary, fixture.Controller.Readout?.Summary));
        Assert.Equal(1000.0 / 120, fixture.Controller.Readout!.BudgetMilliseconds);

        fixture.ClickControl("Captures###FrameTimingCaptures");
        var frozenRange = fixture.Controller.Readout!;
        var cadence = frozenRange.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
        var detail = SelectPlotSample(fixture, cadence.Samples, 0);
        Assert.Contains(detail.Records, record => record is { Kind: FrameTimingRecordKind.Point, Span: FrameTimingSpan.CaptureReplayEntry });
        Assert.DoesNotContain(detail.Records, record => record.Span == FrameTimingSpan.MainReplay);
        Assert.DoesNotContain("Unknown boundary", fixture.LoggedFrame());

        fixture.ClickControl("Enable monitoring");
        fixture.FrameUntil(() => fixture.Controller.IsEnabled && !fixture.Controller.IsChangingCollection);
        AssertFrozenHitchIsUnchanged();

        ChangeLiveSlider(targetRate: false);
        Assert.Contains("30 s", fixture.LoggedFrame());
        AssertFrozenHitchIsUnchanged();

        ChangeLiveSlider(targetRate: true);
        Assert.Contains("240 fps", fixture.LoggedFrame());
        AssertFrozenHitchIsUnchanged();

        fixture.ClickControl("Captures###FrameTimingCaptures");
        fixture.ClickControl("Show frozen capture in charts");
        fixture.FrameUntil(() => fixture.Controller.Readout is { } range && !ReferenceEquals(frozen.Summary, range.Summary));
        Assert.Equal(1000.0 / 240, fixture.Controller.Readout!.BudgetMilliseconds);
        Assert.Null(fixture.Controller.HitchDetail);
        Assert.Same(frozen, fixture.Controller.FrozenCapture);

        void AssertFrozenHitchIsUnchanged()
        {
            var text = fixture.LoggedFrame();
            Assert.Same(frozenRange, fixture.Controller.Readout);
            Assert.Same(detail, fixture.Controller.HitchDetail);
            Assert.Contains("Recorded target 120 fps", text);
            Assert.Contains("from capture start", text);
            Assert.Contains("| Main snapshot replay entry |", text);
            Assert.Contains("Unknown source", text);
        }

        void ChangeLiveSlider(bool targetRate)
        {
            fixture.Frame(beforeDraw: () => ImGui.GetCurrentContext().NavActivateInputId =
                              targetRate ? ImGui.GetID("Target rate"u8) : ImGui.GetID("Visible history"u8));
            var io = ImGui.GetIO();
            io.AddInputCharacters(targetRate ? "240"u8 : "30"u8);
            fixture.Frame();
            io.AddKeyEvent(ImGuiKey.Enter, true);
            fixture.Frame();
            io.AddKeyEvent(ImGuiKey.Enter, false);
        }
    }

    private static void RunCaptureExportPathTest()
    {
        using var fixture = new NativeFixture { WindowHeight = 1000 };
        ImGui.GetIO().DisplaySize = new Vector2(1050, 1100);
        fixture.Controller.SetEnabled(true);
        fixture.FrameUntil(() => fixture.Controller.IsEnabled && !fixture.Controller.IsChangingCollection);
        fixture.Controller.StartCapture(TimeSpan.Zero, null, 60, new("Fixture", "", false));
        fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
        Assert.Null(fixture.Controller.CaptureError);
        fixture.Controller.StopCapture();
        fixture.FrameUntil(() => fixture.Controller.FrozenCapture is not null);

        var sibling = $"frame-timing-export-{Guid.NewGuid():N}";
        var directories = new[] { $" {sibling}", sibling };
        var enteredPath = Path.Combine(directories[0], "capture.frametime");
        var trimmedPath = Path.Combine(directories[1], "capture.frametime");
        try
        {
            foreach (var directory in directories)
                Directory.CreateDirectory(directory);

            fixture.ClickControl("Captures###FrameTimingCaptures");
            fixture.EnterText("Export path", enteredPath, replace: true);
            fixture.ClickControl("Export frozen capture");
            fixture.FrameUntil(() => fixture.Controller.ExportedCapturePath is not null || fixture.Controller.CaptureExportError is not null);

            Assert.Null(fixture.Controller.CaptureExportError);
            Assert.Equal(Path.GetFullPath(enteredPath), fixture.Controller.ExportedCapturePath);
            Assert.True(File.Exists(enteredPath));
            Assert.False(File.Exists(trimmedPath));

            var original = File.ReadAllBytes(enteredPath);
            fixture.EnterText("Sanitized export path", enteredPath, replace: true);
            fixture.ClickControl("Export sanitized copy");
            fixture.FrameUntil(() => !fixture.Controller.IsExportingCapture);
            Assert.True(fixture.Controller.ExportSanitized);
            Assert.Null(fixture.Controller.ExportedCapturePath);
            Assert.Contains("No new copy was saved", fixture.LoggedFrame());
            Assert.DoesNotContain("Saved sanitized copy", fixture.LoggedFrame());
            Assert.Equal(original, File.ReadAllBytes(enteredPath));

            fixture.EnterText("Sanitized export path", trimmedPath, replace: true);
            fixture.ClickControl("Export sanitized copy");
            fixture.FrameUntil(() => !fixture.Controller.IsExportingCapture);
            Assert.Null(fixture.Controller.CaptureExportError);
            Assert.Equal(Path.GetFullPath(trimmedPath), fixture.Controller.ExportedCapturePath);
            Assert.Contains("Saved sanitized copy", fixture.LoggedFrame());
            Assert.True(FrameTimingCaptureFile.Read(trimmedPath).IsSanitized);
            Assert.Equal(original, File.ReadAllBytes(enteredPath));

            fixture.ClickControl("Captures###FrameTimingCaptures");
            fixture.ClickControl("Compare##FrameTimingView");
            fixture.EnterText("Baseline", enteredPath);
            fixture.EnterText("Candidate", trimmedPath);
            fixture.ClickControl("Compare");
            fixture.FrameUntil(() => !fixture.Controller.IsComparingCaptures);
            Assert.Null(fixture.Controller.ComparisonError);
            var report = fixture.LoggedFrame();
            Assert.Contains("Candidate withholds user notes", report);
            Assert.DoesNotContain("Operator workload or machine notes differ", report);
        }
        finally
        {
            foreach (var directory in directories)
            {
                if (!Directory.Exists(directory))
                    continue;

                File.Delete(Path.Combine(directory, "capture.frametime"));
                Directory.Delete(directory);
            }
        }
    }

    private static void RunSanitizedExportTest()
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-share-");
        try
        {
            var standard = Path.Combine(directory.FullName, "standard.frametime");
            var clock = new ManualClock();
            clock.AdvanceRefreshInterval();
            using var fixture = new NativeFixture(captureClock: clock, exportDirectory: directory.FullName) { WindowHeight = 1450 };
            ImGui.GetIO().DisplaySize = new Vector2(1050, 1550);
            fixture.ClickControl("Captures###FrameTimingCaptures");
            Assert.Contains("Next capture · Standard", fixture.LoggedFrame());
            fixture.ClickControl("Sanitize captures");
            Assert.True(fixture.Controller.SanitizeCaptures);
            Assert.Contains("keep recorded plugin names", fixture.LoggedFrame());
            fixture.ClickControl("What is shared?");
            // Ending the popup closes ImGui's log buffer before the parent window can read it.
            fixture.Frame(() => Assert.True(ImGui.IsPopupOpen("Sharing a capture"u8)));
            fixture.ClickControl("Close", inPopup: true);
            fixture.Frame(() => Assert.False(ImGui.IsPopupOpen("Sharing a capture"u8)));
            Assert.False(fixture.Controller.IsEnabled);
            Assert.True(fixture.Recorder.SetEnabled(true));
            fixture.ClickControl("Automatically export the next timed capture");
            Assert.Contains("dalamud-frame-timing-sanitized-", fixture.LoggedFrame());
            fixture.ClickControl("Sanitize captures");
            Assert.DoesNotContain("dalamud-frame-timing-sanitized-", fixture.LoggedFrame());
            fixture.EnterText("Automatic export path", standard, replace: true);
            fixture.ClickControl("Sanitize captures");
            var preview = fixture.LoggedFrame();
            Assert.DoesNotContain(standard, preview);
            fixture.ClickControl("Start timed capture");
            fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
            Assert.Null(fixture.Controller.CaptureError);
            var automatic = Assert.IsType<FrameTimingAutomaticExport>(fixture.Controller.AutomaticExport);
            Assert.True(automatic.Sanitize);
            Assert.Contains(automatic.Path, preview);
            fixture.ClickControl("Sanitize captures");
            Assert.False(fixture.Controller.SanitizeCaptures);
            fixture.ClickControl("Stop before recording");
            fixture.FrameUntil(() => !fixture.Controller.HasCaptureWork);
            Assert.Null(fixture.Controller.AutomaticExport?.Error);
            Assert.True(FrameTimingCaptureFile.Read(automatic.Path).IsSanitized);
            Assert.True(fixture.Controller.FrozenCapture!.Options.Sanitize);
            fixture.ClickControl("Export frozen capture");
            fixture.FrameUntil(() => !fixture.Controller.IsExportingCapture);
            var saved = Assert.IsType<string>(fixture.Controller.ExportedCapturePath);
            Assert.NotEqual(automatic.Path, saved);
            Assert.StartsWith("dalamud-frame-timing-sanitized-", Path.GetFileName(saved));
            Assert.True(FrameTimingCaptureFile.Read(saved).IsSanitized);
            Assert.Contains("Saved sanitized copy", fixture.LoggedFrame());
            fixture.ClickControl("Automatically export the next timed capture");
            Assert.Contains(standard, fixture.LoggedFrame());
            Assert.False(File.Exists(standard));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void RunAutomaticExportAndInspectionTest()
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-native-recovery-");
        var path = Path.Combine(directory.FullName, "saved.frametime");
        try
        {
            var clock = new ManualClock();
            clock.AdvanceRefreshInterval();
            using (var fixture = new NativeFixture(captureClock: clock))
            {
                var armed = new ReShadeRoute(SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Late, RouteReason.Ready);
                fixture.Recorder.SetRoute(armed);
                Assert.True(fixture.Recorder.SetEnabled(true));
                fixture.ClickControl("Inspect##FrameTimingView");
                fixture.ClickControl("Captures###FrameTimingCaptures");
                Assert.DoesNotContain("Automatic export path", fixture.LoggedFrame());
                fixture.EnterText("Run workload / warmup", "Pause at 58 seconds");
                fixture.EnterText("Run machine / graphics", "Fixture host");
                fixture.ClickControl("Automatically export the next timed capture");
                fixture.EnterText("Automatic export path", directory.FullName);
                fixture.ClickControl("Start timed capture");
                fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
                Assert.NotNull(fixture.Controller.CaptureError);
                Assert.Null(fixture.Controller.CaptureStatus);
                Assert.Null(fixture.Controller.AutomaticExport);

                fixture.EnterText("Automatic export path", path, replace: true);
                fixture.ClickControl("Start timed capture");
                fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
                Assert.Null(fixture.Controller.CaptureError);
                Assert.Equal(path, fixture.Controller.AutomaticExport?.Path);
                Assert.Contains(path, fixture.LoggedFrame());
                clock.Advance(TimeSpan.FromSeconds(5));
                fixture.Recorder.SetRoute(armed with { Route = PresentationRoute.Game, Reason = RouteReason.Strike, Strikes = 1 });
                clock.Advance(TimeSpan.FromSeconds(5 + 58));
                var update = fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
                var overlay = fixture.Recorder.Begin(FrameTimingSource.GameOverlay, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw);
                overlay.RecordPoint(FrameTimingSpan.MainDelivery, FrameTimingTarget.Display);
                using (var observation = fixture.Recorder.BeginCapturePoint())
                    observation.RecordReplay(default, observation.SampleReplayEntryTick(), overlay);
                try
                {
                    clock.Advance(TimeSpan.FromSeconds(2));
                    fixture.Controller.SetEnabled(false);
                    fixture.FrameUntil(() => !fixture.Controller.HasCaptureWork);
                    Assert.Null(fixture.Controller.AutomaticExport?.Error);
                    var text = fixture.LoggedFrame();
                    Assert.Contains("Automatic export saved", text);
                    Assert.DoesNotContain("Automatic export path", text);
                    Assert.Contains("Outstanding at cutoff", text);
                }
                finally
                {
                    overlay.End(target: FrameTimingTarget.Display);
                    update.End();
                }
            }

            using var review = new NativeFixture();
            review.ClickControl("Inspect##FrameTimingView");
            review.EnterText("Saved capture", path);
            review.ClickControl("Inspect");
            review.FrameUntil(() => !review.Controller.IsComparingCaptures);
            Assert.Null(review.Controller.ComparisonError);
            var saved = Assert.IsType<FrameTimingCaptureProjection>(review.Controller.Inspection);
            Assert.Equal(new FrameTimingCaptureNotes("Pause at 58 seconds", "Fixture host", false), saved.Metadata.Notes);
            Assert.Equal(FrameTimingCaptureStopReason.Deadline, saved.Metadata.StopReason);
            Assert.Equal(2000d, Assert.Single(saved.Metadata.Recovery.Operations, op => op.Span == FrameTimingSpan.FrameworkUpdate).MillisecondsToCutoff);
            Assert.Equal(FrameTimingSource.GameOverlay, Assert.Single(saved.Metadata.Recovery.Operations, op => op.Span == FrameTimingSpan.CaptureReplayEntry).Source);
            var report = review.LoggedFrame();
            Assert.Contains("At arming · ReShade event 75 (late)", report);
            Assert.Contains("Measured overlay · Game overlay", report);
            Assert.Contains("Game overlay · Matched main delivery", report);
            Assert.Contains("Game update · Raw callback", report);
            Assert.Contains("Strikes 1", report);
            Assert.DoesNotContain("Standalone", report);
            Assert.Contains("Outstanding at cutoff", report);
            Assert.Contains("At least 2000 ms without another entry", report);
            Assert.DoesNotContain("Baseline", report);
            Assert.DoesNotContain("Deltas", report);

            var copy = Path.Combine(directory.FullName, "shared.frametime");
            review.EnterText("Sanitized copy path", copy, replace: true);
            review.ClickControl("Export sanitized copy##Inspected");
            review.FrameUntil(() => !review.Controller.IsConvertingInspection);
            Assert.Null(review.Controller.ConversionError);
            Assert.Equal(copy, review.Controller.ConvertedCapturePath);
            Assert.Contains("Saved sanitized copy", review.LoggedFrame());
            review.EnterText("Saved capture", copy, replace: true);
            Assert.Null(review.Controller.ConvertedCapturePath);
            review.ClickControl("Inspect");
            review.FrameUntil(() => !review.Controller.IsComparingCaptures);
            Assert.Null(review.Controller.ComparisonError);
            var sanitized = review.LoggedFrame();
            Assert.Contains("Sanitized v1", sanitized);
            Assert.Contains($"Build {saved.Metadata.Settings.BuildVersion}", sanitized);
            var settings = review.Controller.Inspection!.Metadata.Settings;
            Assert.Contains($"Revision {settings.Revision ?? "Withheld"}", sanitized);
            Assert.Contains($"SCM {settings.ScmVersion ?? "Withheld"}", sanitized);
            Assert.Contains(saved.Metadata.Qualification.Reason, sanitized);
            Assert.Contains("Machine / graphics · Withheld", sanitized);
            Assert.Contains("Measured overlay · Game overlay", sanitized);
            Assert.Contains("Game overlay · Matched main delivery", sanitized);
            Assert.DoesNotContain("Standalone", sanitized);
            Assert.Contains("select Plugin Draw and Update", sanitized);
            Assert.DoesNotContain("Pause at 58 seconds", sanitized);
            Assert.Contains("At least 2000 ms without another entry", sanitized);
            Assert.Contains("already sanitized", sanitized);
            Assert.DoesNotContain("Export sanitized copy", sanitized);

            var legacy = Path.Combine(AppContext.BaseDirectory, "Utility", "Fixtures", "frame-timing-v1-smoke.frametime");
            review.EnterText("Saved capture", legacy, replace: true);
            Assert.Null(review.Controller.Inspection);
            review.ClickControl("Inspect");
            review.FrameUntil(() => !review.Controller.IsComparingCaptures);
            Assert.Null(review.Controller.ComparisonError);
            Assert.Contains("Renderer completion evidence is unavailable", review.LoggedFrame());
            Assert.Contains("collector 5, 6, 7 or 8", review.LoggedFrame());
            Assert.Null(review.Controller.Comparison);
            Assert.False(review.Controller.IsEnabled);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void RunCompareViewSharedControlsTest()
    {
        var clock = new ManualClock();
        using var fixture = new NativeFixture(timeProvider: clock);
        Assert.True(fixture.Recorder.SetEnabled(true));
        RecordUpdate();
        Thread.Sleep(40);
        RecordUpdate();
        fixture.FrameUntil(() => fixture.Controller.Readout?.Cadence
                                         .Single(series => series.Source == FrameTimingSource.FrameworkUpdate).EntryCount == 2);
        var initial = fixture.Controller.Readout!;
        var cadence = initial.Cadence.Single(series => series.Source == FrameTimingSource.FrameworkUpdate);
        var initialHitch = SelectPlotSample(fixture, cadence.Samples, 0);
        Assert.Same(initialHitch, fixture.Controller.HitchDetail);

        var readoutJob = typeof(FrameTimingMonitorController).GetField("readoutJob", BindingFlags.Instance | BindingFlags.NonPublic)!;
        fixture.FrameUntil(() => readoutJob.GetValue(fixture.Controller) is null);
        fixture.ClickControl("Compare##FrameTimingView");
        Assert.Null(fixture.Controller.PlotReadout);
        Assert.Null(fixture.Controller.HitchDetail);

        fixture.Controller.SetEnabled(false);
        Assert.False(fixture.Controller.IsEnabled);
        fixture.Controller.SetEnabled(true);
        Assert.True(fixture.Controller.IsChangingCollection);
        fixture.FrameUntil(() => fixture.Controller.IsEnabled && !fixture.Controller.IsChangingCollection);
        Assert.Null(fixture.Controller.CollectionError);

        fixture.Controller.StartCapture(TimeSpan.Zero, null, 60, new("Compare view fixture", "", false));
        Assert.True(fixture.Controller.IsStartingCapture);
        fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
        Assert.Null(fixture.Controller.CaptureError);
        Assert.NotNull(fixture.Controller.CaptureStatus);
        RecordUpdate();
        fixture.Controller.StopCapture();
        fixture.FrameUntil(() => fixture.Controller.FrozenCapture is not null);

        var directory = Directory.CreateTempSubdirectory("dalamud-native-comparison-");
        var path = Path.Combine(directory.FullName, "export.frametime");
        try
        {
            var frozen = fixture.Controller.FrozenCapture!;
            fixture.Controller.ExportCapture(frozen, path, frozen.Options.Notes);
            Assert.True(fixture.Controller.IsExportingCapture);
            fixture.FrameUntil(() => !fixture.Controller.IsExportingCapture);
            Assert.Null(fixture.Controller.CaptureExportError);
            Assert.Equal(path, fixture.Controller.ExportedCapturePath);
            Assert.True(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }

        // A live refresh would be due if the Charts view were still requesting one.
        clock.AdvanceRefreshInterval();
        fixture.Frame();
        Assert.Null(readoutJob.GetValue(fixture.Controller));
        Assert.Null(fixture.Controller.PlotReadout);
        Assert.Null(fixture.Controller.HitchDetail);
        Assert.False(fixture.Controller.IsReadingHitch);

        fixture.ClickControl("Charts##FrameTimingView");
        fixture.FrameUntil(() => fixture.Controller.Readout is not null);
        Assert.NotEqual(initial.Summary.SessionId, fixture.Controller.Readout!.Summary.SessionId);
        Assert.Null(fixture.Controller.HitchDetail);

        void RecordUpdate() => fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _).End();
    }

    private static void RunSavedCaptureComparisonTest()
    {
        using var fixture = new NativeFixture();
        var directory = Directory.CreateTempSubdirectory("dalamud-native-comparison-");
        var baselinePath = Path.Combine(directory.FullName, "baseline.frametime");
        var candidatePath = Path.Combine(directory.FullName, "candidate.frametime");
        try
        {
            WriteCapture(baselinePath, 20, "Baseline fixture", recordRoute: true);
            WriteCapture(candidatePath, 32, "Candidate fixture", elapsedTicks: 7);
            var candidateLines = File.ReadAllLines(candidatePath);
            candidateLines[1] = candidateLines[1].Replace(
                $"\"collectorVersion\":{FrameTimingCaptureFile.CollectorVersion}", "\"collectorVersion\":99", StringComparison.Ordinal);
            File.WriteAllLines(candidatePath, candidateLines);
            Assert.False(fixture.Controller.IsEnabled);
            fixture.ClickControl("Compare##FrameTimingView");
            fixture.EnterText("Baseline", baselinePath);
            fixture.EnterText("Candidate", candidatePath);
            fixture.ClickControl("Compare");
            fixture.FrameUntil(() => fixture.Controller.Comparison is not null || fixture.Controller.ComparisonError is not null);
            Assert.Null(fixture.Controller.ComparisonError);
            var result = Assert.IsType<FrameTimingCaptureComparisonResult>(fixture.Controller.Comparison);
            Assert.Equal("Baseline fixture", result.Baseline.Notes.Workload);
            Assert.Equal("Candidate fixture", result.Candidate.Notes.Workload);
            var cadence = Assert.Single(result.Cadence, row => row.Source == FrameTimingSource.FrameworkUpdate);
            Assert.Equal(20d, cadence.Statistics.P50.Baseline);
            Assert.Equal(32d, cadence.Statistics.P50.Candidate);
            Assert.Equal(12d, cadence.Statistics.P50.Delta);
            Assert.False(fixture.Controller.IsEnabled);
            Assert.Null(fixture.Controller.PlotReadout);

            fixture.ClickControl("Charts##FrameTimingView");
            Assert.Same(result, fixture.Controller.Comparison);
            fixture.ClickControl("Compare##FrameTimingView");
            Assert.Same(result, fixture.Controller.Comparison);

            fixture.Window.IsOpen = false;
            fixture.Window.OnClose();
            fixture.Window.PreDraw();
            fixture.Window.PostDraw();
            fixture.Window.IsOpen = true;
            fixture.Frame();
            Assert.Same(result, fixture.Controller.Comparison);
            Assert.False(fixture.Controller.IsComparingCaptures);

            var report = fixture.LoggedFrame();
            Assert.Contains("Baseline fixture", report);
            Assert.Contains("Candidate fixture", report);
            Assert.Contains("Candidate uses an unrecognized collector version.", report);
            Assert.DoesNotContain("Baseline uses an unrecognized collector version.", report);
            Assert.Contains("Collector versions differ. Check the measure and role for each series.", report);
            Assert.Contains("DXGI Present · Matched main delivery", report);
            Assert.Contains("DXGI Present · Raw callback", report);
            Assert.Contains("These overlay measures have no shared delta.", report);
            Assert.Contains("Full game update (Game update)", report);
            Assert.Contains("+6 ms (+600%)", report);

            // Reuse the same window and phase names with different elapsed values.
            fixture.EnterText("Candidate", baselinePath, replace: true);
            fixture.ClickControl("Compare");
            fixture.FrameUntil(() => fixture.Controller.Comparison is not null || fixture.Controller.ComparisonError is not null);
            Assert.Null(fixture.Controller.ComparisonError);
            var refreshed = fixture.LoggedFrame();
            Assert.Contains("Full game update (Game update)", refreshed);
            Assert.DoesNotContain("+6 ms (+600%)", refreshed);
        }
        finally
        {
            File.Delete(baselinePath);
            File.Delete(candidatePath);
            directory.Delete();
        }

        static void WriteCapture(string path, long intervalTicks, string workload, long elapsedTicks = 1, bool recordRoute = false)
        {
            const long start = 1000;
            const long cutoff = 2000;
            var first = new FrameTimingRecord(1, 1100, 1100, 1, FrameTimingSource.FrameworkUpdate,
                                              FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence);
            var second = first with { OperationId = 2, StartTick = 1100 + intervalTicks, EndTick = 1100 + intervalTicks };
            var overlay = new FrameTimingRecord(3, 1200, 1200, 1, FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback,
                                                FrameTimingRecordKind.Cadence, Role: recordRoute ? FrameTimingRole.Draw : default);
            FrameTimingRecord[] overlayRecords = recordRoute
                ? [overlay, overlay with { Kind = FrameTimingRecordKind.Point, Span = FrameTimingSpan.MainDelivery, Target = FrameTimingTarget.Display }]
                : [overlay];
            var summary = FrameTimingCaptureSummary.Create(
                1, start, cutoff, 1000, 8, 0, 0, true,
                [first, first with { EndTick = first.StartTick + elapsedTicks, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed },
                 second, second with { EndTick = second.StartTick + elapsedTicks, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed },
                 .. overlayRecords],
                routes: recordRoute ? new([new(start, new(SwapChainOrder.ReShadeAboveSystem, PresentationRoute.Dxgi, RouteReason.Ready))]) : null);
            var settings = new FrameTimingCaptureSettings(60, FrameTimingSource.DxgiPresent, false, false, "fixture", "fixture", null);
            var options = new FrameTimingCaptureOptions(TimeSpan.Zero, null, settings, new(workload, "", false));
            FrameTimingCaptureFile.Write(path, new(options, FrameTimingCaptureStopReason.Manual, summary, start, [], true));
        }
    }

    private static void RunFrozenCandidateComparisonTest()
    {
        using var fixture = new NativeFixture();
        Assert.True(fixture.Recorder.SetEnabled(true));
        var recordedNotes = new FrameTimingCaptureNotes("Initial workload", "Initial machine", false);
        fixture.Controller.StartCapture(TimeSpan.Zero, TimeSpan.FromMinutes(1), 60, recordedNotes);
        fixture.FrameUntil(() => !fixture.Controller.IsStartingCapture);
        Assert.Null(fixture.Controller.CaptureError);
        Assert.NotNull(fixture.Controller.CaptureStatus);
        fixture.Recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _).End();
        fixture.Controller.StopCapture();
        fixture.FrameUntil(() => fixture.Controller.FrozenCapture is not null);
        var frozen = fixture.Controller.FrozenCapture!;
        fixture.Controller.SetEnabled(false);
        Assert.False(fixture.Controller.IsEnabled);

        var directory = Directory.CreateTempSubdirectory("dalamud-native-frozen-comparison-");
        var baselinePath = Path.Combine(directory.FullName, "baseline.frametime");
        try
        {
            FrameTimingCaptureFile.Write(baselinePath, frozen);
            fixture.ClickControl("Compare##FrameTimingView");
            fixture.EnterText("Baseline", baselinePath);
            fixture.ClickControl("Use current frozen capture");

            const string capturePanel = "Captures (frozen capture available)###FrameTimingCaptures";
            fixture.ClickControl(capturePanel);
            fixture.EnterText("Export workload / warmup", "Edited workload", replace: true);
            fixture.EnterText("Export machine / graphics", "Edited machine", replace: true);
            fixture.ClickControl("Confirm closed-window run");
            fixture.ClickControl(capturePanel);

            // Leave the saved Candidate path empty so only the frozen selection can satisfy the request.
            fixture.ClickControl("Compare");
            fixture.FrameUntil(() => fixture.Controller.Comparison is not null || fixture.Controller.ComparisonError is not null);
            Assert.Null(fixture.Controller.ComparisonError);
            var result = Assert.IsType<FrameTimingCaptureComparisonResult>(fixture.Controller.Comparison);
            Assert.Equal(recordedNotes, result.Baseline.Notes);
            Assert.Equal(new FrameTimingCaptureNotes("Edited workload", "Edited machine", true), result.Candidate.Notes);
            Assert.Equal(result.Baseline.Qualification, result.Candidate.Qualification);
            Assert.Equal(recordedNotes, frozen.Options.Notes);
            Assert.Same(frozen, fixture.Controller.FrozenCapture);
            Assert.Contains("Local original", fixture.LoggedFrame());
        }
        finally
        {
            File.Delete(baselinePath);
            directory.Delete();
        }
    }

    private static (int Vertices, int Indices) GetGeometry()
    {
        var data = ImGui.GetDrawData();
        return (data.TotalVtxCount, data.TotalIdxCount);
    }

    private static FrameTimingHitchDetail SelectPlotSample(
        NativeFixture fixture, FrameTimingPlotSeries series, int index, string plotName = "Callback cadence")
    {
        var previous = fixture.Controller.HitchDetail;
        var mouse = Vector2.Zero;
        // Let the scrollbar settle before sampling plot coordinates.
        fixture.Frame();
        fixture.Frame(() =>
        {
            var plot = ImPlot.GetPlot(plotName);
            Assert.False(plot.IsNull);
            Assert.False(ImPlot.GetPlot("Phase elapsed"u8).IsNull);
            Assert.False(ImPlot.GetPlot("Main UI age at replay entry"u8).IsNull);
            ref var x = ref plot.Axes[(int)ImAxis.X1];
            ref var y = ref plot.Axes[(int)ImAxis.Y1];
            mouse = new Vector2(ToPixels(x, series.Seconds[index]), ToPixels(y, series.Milliseconds[index]));
            Assert.InRange(mouse.X, plot.PlotRect.Min.X, plot.PlotRect.Max.X);
            Assert.InRange(mouse.Y, plot.PlotRect.Min.Y, plot.PlotRect.Max.Y);
        });

        fixture.Click(mouse);
        fixture.FrameUntil(() => fixture.Controller.HitchDetail is { } detail && !ReferenceEquals(detail, previous));

        return fixture.Controller.HitchDetail!;
    }

    private static float ToPixels(ImPlotAxis axis, double value) =>
        (float)(axis.PixelMin + ((value - axis.ScaleMin) * axis.ScaleToPixel));

    private sealed class ActionWindow(Action draw) : Window("Earlier window")
    {
        public override void Draw() => draw();
    }

    private sealed class WindowSystemServiceScope : IDisposable
    {
        private static readonly FieldInfo ContainerSource = typeof(Service<ServiceContainer>).GetField("instanceTcs", BindingFlags.NonPublic | BindingFlags.Static)!;
        private readonly object previousSource = ContainerSource.GetValue(null)!;

        internal WindowSystemServiceScope()
        {
            // WindowSystem's optional services register themselves when first queried.
            var source = new TaskCompletionSource<ServiceContainer>();
            source.SetResult(new ServiceContainer());
            ContainerSource.SetValue(null, source);
        }

        public void Dispose() => ContainerSource.SetValue(null, this.previousSource);
    }

    private sealed class PendingQueries : IFrameTimingGpuQueries
    {
        public FrameTimingGpuStatus Begin(int slot) => FrameTimingGpuStatus.Pending;

        public void End(int slot)
        {
        }

        public FrameTimingGpuStatus Poll(int slot, out ulong start, out ulong end, out ulong frequency)
        {
            start = end = frequency = 0;
            return FrameTimingGpuStatus.Pending;
        }

        public void Release(int slot)
        {
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => this.ticks;

        internal void AdvanceRefreshInterval() => this.Advance(TimeSpan.FromMilliseconds(500));

        internal void Advance(TimeSpan duration) => this.ticks += duration.Ticks;
    }

    private sealed class NativeFixture : IDisposable
    {
        private readonly ImGuiContextPtr previousGui;
        private readonly ImPlotContextPtr previousPlot;
        private readonly ImGuiContextPtr gui;
        private readonly ImPlotContextPtr plot;
        private readonly FrameTimingMonitorWindow window;

        public NativeFixture(
            int capacity = 64,
            Func<FrameTimingSource>? getOverlaySource = null,
            Action<FrameTimingRecorder>? beforeStopCommit = null,
            TimeProvider? timeProvider = null,
            TimeProvider? captureClock = null,
            string? exportDirectory = null,
            int? captureCapacity = null)
        {
            this.previousGui = ImGui.GetCurrentContext();
            this.previousPlot = ImPlot.GetCurrentContext();
            this.gui = ImGui.CreateContext();
            ImGui.SetCurrentContext(this.gui);
            ImPlot.SetImGuiContext(this.gui);
            this.plot = ImPlot.CreateContext();
            ImPlot.SetCurrentContext(this.plot);

            var io = ImGui.GetIO();
            Marshal.WriteIntPtr(Unsafe.As<ImGuiIOPtr, nint>(ref io), (int)Marshal.OffsetOf<ImGuiIO>("IniFilename"), nint.Zero);
            io.BackendFlags |= ImGuiBackendFlags.RendererHasVtxOffset;
            io.DisplaySize = new Vector2(1050, 850);
            io.DeltaTime = 1f / 60;
            io.Fonts.AddFontDefault();
            io.Fonts.Build();

            this.Recorder = new FrameTimingRecorder(capacity, beforeStopCommit, captureCapacity, captureClock);
            this.Controller = new FrameTimingMonitorController(
                new DalamudConfiguration(), this.Recorder, getOverlaySource ?? (() => FrameTimingSource.DxgiPresent), timeProvider);
            this.window = new FrameTimingMonitorWindow(this.Controller, exportDirectory, this.WriteClipboard) { IsOpen = true };
        }

        public FrameTimingRecorder Recorder { get; }

        public FrameTimingMonitorController Controller { get; }

        public FrameTimingMonitorWindow Window => this.window;

        public List<string> ClipboardWrites { get; } = [];

        public bool FailClipboardWrite { get; set; }

        public float WindowWidth { get; set; } = 1000;

        public float WindowHeight { get; set; } = 790;

        public string LoggedFrame()
        {
            var text = string.Empty;
            this.Frame(
                () =>
                {
                    text = Encoding.UTF8.GetString(ImGui.GetCurrentContext().LogBuffer.Buf.AsSpan()[..^1]);
                    ImGui.LogFinish();
                },
                beforeDraw: () => ImGuiP.LogToBuffer(0));
            return text;
        }

        public void ClickControl(string label, bool inPopup = false)
        {
            var control = this.GetVisibleControlRect(label, inPopup: inPopup);
            this.Click((control.Min + control.Max) / 2);
        }

        public void EnterText(string label, string text, bool replace = false)
        {
            this.ClickControl(label);
            var io = ImGui.GetIO();
            if (replace)
            {
                io.AddKeyEvent(ImGuiKey.ModCtrl, true);
                io.AddKeyEvent(ImGuiKey.A, true);
                this.Frame();
                io.AddKeyEvent(ImGuiKey.A, false);
                io.AddKeyEvent(ImGuiKey.ModCtrl, false);
            }

            io.AddInputCharacters(text);
            this.Frame();
            this.Frame();
        }

        public void Click(Vector2 mouse)
        {
            var io = ImGui.GetIO();
            io.AddMousePosEvent(mouse.X, mouse.Y);
            this.Frame();
            io.AddMouseButtonEvent(0, true);
            this.Frame();
            io.AddMouseButtonEvent(0, false);
            this.Frame();
        }

        public ImRect GetVisibleControlRect(string label, bool isSlider = false, bool inPopup = false)
        {
            var bounds = default(ImRect);
            var window = default(ImGuiWindowPtr);
            this.Frame(
                () =>
                {
                    var context = ImGui.GetCurrentContext();
                    Assert.True(context.NavIdIsAlive, $"{label} was not drawn.");
                    bounds = window.NavRectRel[(int)context.NavLayer];
                    bounds.Min += window.DC.CursorStartPos;
                    bounds.Max += window.DC.CursorStartPos;
                    var labelWidth = isSlider ? ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(label).X : 0;
                    var clip = window.InnerClipRect;
                    Assert.True(bounds.Min.X >= clip.Min.X && bounds.Max.X + labelWidth <= clip.Max.X,
                                $"{label} spans x={bounds.Min.X}–{bounds.Max.X + labelWidth}, outside x={clip.Min.X}–{clip.Max.X}.");
                    Assert.InRange(bounds.Min.Y, clip.Min.Y, clip.Max.Y);
                    Assert.InRange(bounds.Max.Y, clip.Min.Y, clip.Max.Y);
                },
                beforeDraw: () =>
                {
                    // ImGui records a focused item's bounds before clipping it.
                    var context = ImGui.GetCurrentContext();
                    window = inPopup ? context.NavWindow : ImGuiP.GetCurrentWindowRead();
                    if (inPopup)
                    {
                        Assert.False(window.IsNull);
                        Assert.Equal(Assert.Single(context.OpenPopupStack).PopupId, window.PopupId);
                    }

                    ImGuiP.SetFocusID(ImGuiP.GetID(window, label), window);
                    context.NavIdIsAlive = false;
                });
            return bounds;
        }

        public void Frame(Action? inspect = null, Action? beforeDraw = null)
        {
            ImGui.NewFrame();
            ImGui.SetNextWindowPos(Vector2.Zero);
            ImGui.SetNextWindowSize(new Vector2(this.WindowWidth, this.WindowHeight));
            this.window.PreDraw();
            var open = ImGui.Begin(this.window.WindowName, ImGuiWindowFlags.NoSavedSettings);
            try
            {
                Assert.True(open);
                beforeDraw?.Invoke();
                this.window.Draw();
                inspect?.Invoke();
            }
            finally
            {
                ImGui.End();
                this.window.PostDraw();
                ImGui.Render();
            }
        }

        public void FrameUntil(Func<bool> condition, Action? inspect = null, Action? beforeDraw = null)
        {
            var start = Stopwatch.GetTimestamp();
            do
            {
                this.Frame(inspect, beforeDraw);
                if (condition())
                    return;

                Thread.Sleep(10);
            }
            while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10));

            Assert.Fail(this.Controller.ReadoutError ?? this.Controller.CollectionError ?? "The timing monitor did not publish the requested view.");
        }

        public void Dispose()
        {
            this.window.StopReadout();
            this.Recorder.Shutdown();
            ImPlot.DestroyContext(this.plot);
            ImPlot.SetCurrentContext(this.previousPlot);
            ImPlot.SetImGuiContext(this.previousGui);
            ImGui.DestroyContext(this.gui);
            ImGui.SetCurrentContext(this.previousGui);
        }

        private void WriteClipboard(string text)
        {
            this.ClipboardWrites.Add(text);
            if (this.FailClipboardWrite)
                throw new InvalidOperationException("Private clipboard error");
        }
    }
}
