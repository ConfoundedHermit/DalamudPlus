using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImPlot;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;

namespace Dalamud.Interface.Internal.Windows;

/// <summary>Displays callback cadence, inclusive elapsed spans, and main UI age for timing sessions and capture comparisons.</summary>
internal sealed partial class FrameTimingMonitorWindow : Window
{
    private const ImGuiTableFlags TableFlags =
        ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;

    // With the axes locked, route mouse-wheel scrolling to the monitor window.
    private const ImPlotFlags PlotFlags = ImPlotFlags.NoMouseText | ImPlotFlags.NoMenus | ImPlotFlags.NoBoxSelect | ImPlotFlags.NoChild;
    private const float PlotBucketWidth = 8f;
    private const int MaximumNotesLength = 1024;
    private const int MaximumPathLength = 4096;

    private readonly FrameTimingMonitorController controller;
    private readonly string? captureExportDirectory;
    private readonly Action<string> clipboardWriter;

    // Serializes draw-time access to the controller with close and shutdown cleanup.
    private readonly Lock readoutLock = new();
    private int cadenceBuckets;
    private int phaseBuckets;
    private int ageBuckets;
    private int historySeconds = 10;
    private int targetRate = 60;
    private int captureLeadInSeconds = 10;
    private int captureDurationSeconds = 60;
    private int captureExpectedCyclesPerSecond = FrameTimingCaptureLimits.DefaultPlanningCyclesPerSecond;
    private DetailGroup captureDetails;
    private bool captureGpuTiming;
    private string captureWorkload = string.Empty;
    private string captureMachine = string.Empty;
    private string exportWorkload = string.Empty;
    private string exportMachine = string.Empty;
    private ExportDestination? standardExport;
    private ExportDestination? sanitizedExport;
    private bool automaticExport;
    private ExportDestination? standardAutomatic;
    private ExportDestination? sanitizedAutomatic;
    private (bool Sanitize, string? Destination)? requestedCapture;
    private long? lastAutomaticCapture;
    private ExportDestination? conversion;
    private string inspectionPath = string.Empty;
    private string baselinePath = string.Empty;
    private string candidatePath = string.Empty;
    private FrameTimingCaptureNotes? exportNotes;
    private FormattedPhases? formattedPhases;
    private FormattedInspection? formattedInspection;
    private bool confirmClosedControls;
    private bool showFrozenCapture;
    private bool slowCallbackCopyFailed;
    private MonitorView view;
    private bool useFrozenCandidate;
    private long? lastFrozenCapture;
    private bool includeUncertainStopBoundary;
    private (FrameTimingSource Source, FrameTimingSpan Span, FrameTimingRole Role)? phaseSelection;
    private SelectedPoint? selection;
    private bool drewContents;
    private volatile bool shuttingDown;

    /// <summary>Initializes a new instance of the <see cref="FrameTimingMonitorWindow"/> class.</summary>
    /// <param name="controller">The background collector and readout controller.</param>
    /// <param name="captureExportDirectory">The existing directory for the default capture export path.</param>
    /// <param name="clipboardWriter">Writes a report on the UI thread. Defaults to the ImGui clipboard.</param>
    internal FrameTimingMonitorWindow(
        FrameTimingMonitorController controller, string? captureExportDirectory = null, Action<string>? clipboardWriter = null)
        : base("Frame Timing Monitor###DalamudFrameTimingMonitor")
    {
        this.controller = controller;
        this.captureExportDirectory = captureExportDirectory;
        this.clipboardWriter = clipboardWriter ?? (static text => ImGui.SetClipboardText(text));
        this.Size = new Vector2(910, 745);
        this.SizeCondition = ImGuiCond.FirstUseEver;
        this.DisableFadeInFadeOut = true;
    }

    private enum MonitorView
    {
        Charts,
        Compare,
        Inspect,
    }

    /// <inheritdoc/>
    public override bool DrawConditions() => !this.shuttingDown;

    /// <inheritdoc/>
    public override void PreDraw() => this.drewContents = false;

    /// <inheritdoc/>
    public override void PostDraw()
    {
        // Collapsed windows still run PostDraw, so stop requesting readouts when content is hidden.
        if (!this.IsOpen || !this.drewContents)
            this.StopReadout();
    }

    /// <inheritdoc/>
    public override void OnClose() => this.StopReadout();

    /// <inheritdoc/>
    public override void Draw()
    {
        // Shutdown can begin after the host checks DrawConditions.
        if (this.shuttingDown || !this.readoutLock.TryEnter())
            return;

        try
        {
            if (this.shuttingDown)
                return;

            this.controller.RecordCaptureMonitorDraw();
            this.DrawContents();
            this.drewContents = true;
        }
        catch
        {
            this.ClearReadout();
            this.controller.InvalidateComparison();
            throw;
        }
        finally
        {
            this.readoutLock.Exit();
        }
    }

    /// <summary>Clears live charts and cancels unpublished comparisons when the monitor stops drawing.</summary>
    internal void StopReadout()
    {
        if (this.shuttingDown)
            return;

        lock (this.readoutLock)
        {
            if (!this.shuttingDown)
            {
                this.ClearReadout();
                this.controller.CancelPendingComparison();
            }
        }
    }

    /// <summary>Prevents new draws and cancels the comparison after any in-progress draw finishes.</summary>
    internal void Shutdown()
    {
        this.shuttingDown = true;
        lock (this.readoutLock)
        {
            this.ClearReadout();
            this.controller.ShutdownComparison();
        }
    }

    /// <summary>Gets the same source name for plots, event evidence and saved reports.</summary>
    /// <param name="source">Recorded source.</param>
    /// <returns>The display name.</returns>
    internal static string SourceLabel(FrameTimingSource source) => source switch
    {
        FrameTimingSource.FrameworkUpdate => "Game update",
        FrameTimingSource.KernelPresent => "Kernel Present",
        FrameTimingSource.DxgiPresent => "DXGI Present",
        FrameTimingSource.LegacyReShadePresent => "Legacy ReShade Present",
        FrameTimingSource.ReShadePresent => "ReShade Present (event 74)",
        FrameTimingSource.ReShadeOverlay => "ReShadeOverlay event",
        FrameTimingSource.GameOverlay => "Game overlay",
        FrameTimingSource.ReShadeLatePresent => "ReShade event 75 (late)",
        FrameTimingSource.None => "Standalone",
        _ => "Unknown source",
    };

    /// <summary>Describes normal event ordering without assuming effects ran.</summary>
    /// <param name="source">Recorded source.</param>
    /// <returns>A tooltip for the selected source.</returns>
    internal static ReadOnlySpan<byte> SourceDescription(FrameTimingSource source) => source switch
    {
        FrameTimingSource.FrameworkUpdate => "Game update runs the logic for a game tick."u8,
        FrameTimingSource.KernelPresent => "Kernel Present is where the game prepares to hand a frame to the graphics system."u8,
        FrameTimingSource.DxgiPresent => "DXGI Present is the graphics call that submits a frame for display."u8,
        FrameTimingSource.LegacyReShadePresent => "This work ran in the older ReShade Present handler."u8,
        FrameTimingSource.GameOverlay => "Dalamud attempts to draw in the game before native Present. ReShade effects may include the UI."u8,
        FrameTimingSource.ReShadePresent => "ReShade delivers event 74 before the normal effects stage. It can also help match a later event to the game."u8,
        FrameTimingSource.ReShadeLatePresent => "ReShade delivers event 75 after the normal effects stage, before forwarding Present. Effects may be disabled."u8,
        FrameTimingSource.ReShadeOverlay => "ReShade delivers this event during its overlay stage."u8,
        _ => "Standalone work has no enclosing update or presentation callback recorded."u8,
    };

    private static string OperationSource(FrameTimingSource source, FrameTimingSpan span) =>
        source == FrameTimingSource.None && span == FrameTimingSpan.CaptureReplayEntry ? "Unknown source" : SourceLabel(source);

    private static string PhaseSource(FrameTimingSource source, FrameTimingRole role) =>
        source <= FrameTimingSource.KernelPresent ? SourceLabel(source) :
        $"{SourceLabel(source)} · {(role == FrameTimingRole.Unknown ? "Unknown role" : role.ToString())}";

    private static string CadenceLabel(FrameTimingSource source, FrameTimingMeasure measure) =>
        $"{SourceLabel(source)} · {(measure == FrameTimingMeasure.Matched ? "Matched main delivery" : "Raw callback")}";

    private static string SpanLabel(FrameTimingSpan span) => span switch
    {
        FrameTimingSpan.FrameworkUpdate => "Full game update",
        FrameTimingSpan.FrameworkManagedTick => "Managed framework tick",
        FrameTimingSpan.FrameworkGuard => "Initial framework guard",
        FrameTimingSpan.FrameworkNativeUpdate => "Original native update",
        FrameTimingSpan.KernelPresent => "Full kernel Present",
        FrameTimingSpan.KernelStepAdmission => "Step admission",
        FrameTimingSpan.KernelNativePresent => "Original kernel Present",
        FrameTimingSpan.FrameworkReacquisition => "Framework guard restoration",
        FrameTimingSpan.OverlayCallback => "Full overlay callback",
        FrameTimingSpan.MainAdmission => "Main presentation admission",
        FrameTimingSpan.MainFrameworkGuard => "Main framework guard",
        FrameTimingSpan.MainRenderGuard => "Main interface render guard",
        FrameTimingSpan.MainReadyAttempt => "Main ready attempt",
        FrameTimingSpan.MainDelivery => "Matched main delivery",
        FrameTimingSpan.MainRejected => "Excluded callback",
        FrameTimingSpan.MainContention => "Main framework contention",
        FrameTimingSpan.MainDuplicate => "Duplicate skipped",
        FrameTimingSpan.MainAmbiguousRepeat => "Ambiguous repeat",
        FrameTimingSpan.MainMiss => "Missing main delivery",
        FrameTimingSpan.MainPreQueue => "Pre-main queue drain",
        FrameTimingSpan.MainPostQueue => "Post-main queue drain",
        FrameTimingSpan.DxgiNativePresent => "Original DXGI Present",
        FrameTimingSpan.LegacyReShadeContinuation => "Legacy ReShade continuation",
        FrameTimingSpan.Step => "Backend Step",
        FrameTimingSpan.UiBuild => "UI construction",
        FrameTimingSpan.UiFinalize => "ImGui.Render finalization",
        FrameTimingSpan.StepDeviceGuard => "Step device guard",
        FrameTimingSpan.StepWriterGuard => "Step snapshot writer guard",
        FrameTimingSpan.Platform => "Platform window update",
        FrameTimingSpan.SnapshotCopy => "Main snapshot copy",
        FrameTimingSpan.SecondaryWork => "Secondary viewport work",
        FrameTimingSpan.SecondaryDraw => "Secondary viewport draw",
        FrameTimingSpan.SecondaryPresent => "Secondary viewport native Present",
        FrameTimingSpan.Retirement => "Resource retirement",
        FrameTimingSpan.MainRender => "Backend main render",
        FrameTimingSpan.ReplayDeviceGuard => "Replay device guard",
        FrameTimingSpan.ReplayRenderGuard => "Replay render guard",
        FrameTimingSpan.ReplayReaderGuard => "Replay snapshot reader guard",
        FrameTimingSpan.MainReplay => "Main snapshot replay",
        FrameTimingSpan.CaptureControlsVisible => "Capture controls visible",
        FrameTimingSpan.CaptureControlsHidden => "Capture controls hidden",
        FrameTimingSpan.CaptureMonitorActivity => "Timing monitor draw",
        FrameTimingSpan.CaptureHiddenPublication => "Hidden-controls snapshot publication",
        FrameTimingSpan.CaptureReplayEntry => "Main snapshot replay entry",
        FrameTimingSpan.CaptureLiveAnalysisActive => "Monitor analysis active",
        FrameTimingSpan.CaptureLiveAnalysisIdle => "Monitor analysis idle",
        _ => "Unknown boundary",
    };

    private static ReadOnlySpan<byte> PhaseDescription(FrameTimingSpan span) => span switch
    {
        FrameTimingSpan.FrameworkUpdate => "The whole game update, including Dalamud and plugin callbacks."u8,
        FrameTimingSpan.FrameworkManagedTick => "Dalamud's update work, including scheduled tasks and plugin Framework callbacks."u8,
        FrameTimingSpan.FrameworkGuard => "Time to acquire the lock that keeps the game update from overlapping with rendering."u8,
        FrameTimingSpan.FrameworkNativeUpdate => "Time inside the game's own update, after Dalamud runs its update callbacks."u8,
        FrameTimingSpan.KernelPresent => "The game's full presentation callback, including UI preparation and the native Present call."u8,
        FrameTimingSpan.KernelStepAdmission => "Checks whether the UI backend and fonts are ready to build a new frame."u8,
        FrameTimingSpan.KernelNativePresent => "Time inside the game's original Present call, after the UI update attempt."u8,
        FrameTimingSpan.FrameworkReacquisition => "Time to regain the framework lock after the game returns from Present."u8,
        FrameTimingSpan.OverlayCallback => "The whole overlay callback, including the original Present call when Dalamud wraps it."u8,
        FrameTimingSpan.MainAdmission => "Checks and lock acquisition before drawing the main overlay, including backend setup if needed."u8,
        FrameTimingSpan.MainFrameworkGuard => "A quick check for access to the framework. If it is busy, the overlay can skip this draw."u8,
        FrameTimingSpan.MainRenderGuard => "Time to acquire the interface lock before checking whether the main overlay can draw."u8,
        FrameTimingSpan.MainPreQueue => "Runs tasks queued to execute before the main overlay draw."u8,
        FrameTimingSpan.MainPostQueue => "Runs tasks queued to execute after the main overlay draw attempt."u8,
        FrameTimingSpan.DxgiNativePresent => "Time inside the original DXGI Present call, including any waiting before it returns."u8,
        FrameTimingSpan.LegacyReShadeContinuation => "Time in the original legacy ReShade handler after Dalamud hands control back."u8,
        FrameTimingSpan.Step => "Prepares a new UI frame, saves the main window's draw commands and draws detached windows."u8,
        FrameTimingSpan.UiBuild => "Sets up input and builds the UI, including all plugin Draw callbacks that run."u8,
        FrameTimingSpan.UiFinalize => "ImGui turns the finished UI layout into draw commands for the renderer."u8,
        FrameTimingSpan.StepDeviceGuard => "Time to secure access to the graphics device for UI preparation, including protection changes."u8,
        FrameTimingSpan.StepWriterGuard => "Time to get exclusive access to replace the UI snapshot. An ongoing replay can delay this."u8,
        FrameTimingSpan.Platform => "ImGui creates, moves, resizes or closes separate windows for detached UI."u8,
        FrameTimingSpan.SnapshotCopy => "Copies the main window's draw commands so later draws can reuse them."u8,
        FrameTimingSpan.SecondaryWork => "Processes all eligible detached windows, including drawing and presenting them."u8,
        FrameTimingSpan.SecondaryDraw => "Time in the renderer for one detached window, before its Present call."u8,
        FrameTimingSpan.SecondaryPresent => "Time inside the Present call for one detached window."u8,
        FrameTimingSpan.Retirement => "Runs cleanup after copying the UI, including releasing resources used by older frames."u8,
        FrameTimingSpan.MainRender => "The main draw attempt, including graphics locks, snapshot checks and any replay."u8,
        FrameTimingSpan.ReplayDeviceGuard => "Time to secure access to the graphics device for replay, including protection changes."u8,
        FrameTimingSpan.ReplayRenderGuard => "Time to acquire the renderer lock before reading the main UI snapshot."u8,
        FrameTimingSpan.ReplayReaderGuard => "Time to get read access to the snapshot. A new UI frame being published can delay this."u8,
        FrameTimingSpan.MainReplay => "Time the renderer spends drawing the saved UI commands for the main window."u8,
        _ => "No description is available for this phase."u8,
    };

    private static void DrawPhaseTooltip(string label, FrameTimingSource source, FrameTimingSpan span)
    {
        if (!ImGui.IsItemHovered())
            return;

        // Leave the other options visible when there is room beside the picker.
        var viewport = ImGui.GetWindowViewport();
        var width = Math.Min(28 * ImGui.GetFontSize(), viewport.WorkSize.X * 0.9f);
        var nextToItem = new Vector2(ImGui.GetItemRectMax().X + ImGui.GetFontSize(), ImGui.GetItemRectMin().Y);
        var room = viewport.WorkPos + viewport.WorkSize - nextToItem;
        if (room.X >= width + ImGui.GetStyle().WindowPadding.X && room.Y >= 12 * ImGui.GetFontSize())
            ImGui.SetNextWindowPos(nextToItem);

        ImGui.SetNextWindowBgAlpha(1);
        using var tooltip = ImRaii.Tooltip();
        using var wrap = ImRaii.TextWrapPos(width);
        ImGui.TextUnformatted(label);
        ImGui.Separator();
        ImGui.TextUnformatted(PhaseDescription(span));
        ImGui.TextUnformatted(SourceDescription(source));
    }

    private static void DrawGuide()
    {
        var button = "Guide"u8;
        var popupId = "Frame timing guide"u8;
        var style = ImGui.GetStyle();
        var buttonWidth = ImGui.CalcTextSize(button).X + (2 * style.FramePadding.X);
        if (ImGui.GetItemRectMax().X + style.ItemSpacing.X + buttonWidth <= ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X)
            ImGui.SameLine();
        if (ImGui.Button(button))
            ImGui.OpenPopup(popupId);

        if (!ImGui.IsPopupOpen(popupId))
            return;

        var bounds = ImGui.GetWindowViewport().WorkSize * 0.9f;
        var width = Math.Min(38 * ImGui.GetFontSize(), bounds.X);
        ImGui.SetNextWindowSizeConstraints(new(width, 0), new(width, bounds.Y));
        ImGui.SetNextWindowBgAlpha(1);
        using var popup = ImRaii.Popup(popupId);
        if (!popup)
            return;

        ImGui.TextWrapped("How do I find a hitch?"u8);
        ImGui.Separator();
        ImGui.TextWrapped("Enable monitoring and click a spike in Callback cadence to see nearby work. Overlay intervals connect first matching deliveries within one active period. At 60 fps the budget is 16.67 ms."u8);

        ImGui.Spacing();
        ImGui.TextWrapped("Which phase should I plot?"u8);
        ImGui.Separator();
        ImGui.TextWrapped("Plotted phase changes the middle chart only. The part before the slash names the work. The part after it tells you where it ran. Hover over an option for details."u8);
        ImGui.TextWrapped("Game stutter? Start with Full game update. Compare Managed framework tick with Original native update to separate Dalamud and plugin work from the game's own update."u8);
        ImGui.TextWrapped("UI hitch? Start with Backend Step. Check UI construction for plugin Draw calls and Main snapshot replay for time spent drawing saved commands."u8);

        ImGui.Spacing();
        ImGui.TextWrapped("How do I read Phase elapsed?"u8);
        ImGui.Separator();
        ImGui.TextWrapped("Each point shows when a phase started and how long it took. Both ends must fall in the visible range. Durations include waits and nested work, so adding phases can double-count time."u8);

        ImGui.Spacing();
        ImGui.TextWrapped("Why can the UI look frozen?"u8);
        ImGui.Separator();
        ImGui.TextWrapped("Rising Main UI age during replay can indicate older draw commands. In Captures, select Contributor probes to see open operations and progress by thread. A blocked call alone cannot establish plugin fault, GPU progress or what reached the screen."u8);
        ImGui.TextWrapped("Before reproducing a freeze, set up automatic export in Captures and start a timed capture. Open the file in Inspect to find work still running at cutoff. Use Compare for two runs."u8);
        if (ImGui.Button("Close guide"u8))
            ImGui.CloseCurrentPopup();
    }

    private static string OutcomeLabel(FrameTimingOutcome outcome) => outcome switch
    {
        FrameTimingOutcome.Test => "Test",
        FrameTimingOutcome.OtherTarget => "Different target",
        FrameTimingOutcome.BackendUnavailable => "Backend unavailable",
        FrameTimingOutcome.MissingSnapshot => "Missing snapshot",
        _ => outcome.ToString(),
    };

    private static string MeasuredSource(FrameTimingPresentation presentation)
    {
        if (presentation.Mixed)
            return presentation.Uncertain ? "Mixed routes (incomplete history)" : "Mixed routes";
        return presentation.Source == FrameTimingSource.None ? "Unknown" : SourceLabel(presentation.Source);
    }

    private static void DrawPresentation(FrameTimingPresentation presentation)
    {
        if (presentation.Measure == FrameTimingMeasure.Raw)
        {
            ImGui.TextWrapped("Overlay cadence uses raw callbacks. Matched main delivery and route history are unavailable."u8);
            return;
        }

        DrawState("Range start", presentation.Start);
        DrawState("At cutoff", presentation.End);
        ImGui.TextWrapped($"Across active routes · Matched deliveries {presentation.Deliveries:N0} · Admitted draws {presentation.Admissions:N0} · " +
                          $"Framework contention {presentation.Contentions:N0} · Duplicates skipped {presentation.Duplicates:N0} · " +
                          $"Misses {presentation.Misses:N0} · Ambiguous repeats {presentation.AmbiguousRepeats:N0}");
        foreach (var (reason, count) in presentation.Fallbacks)
            ImGui.TextWrapped($"Fallback · {reason} · {count:N0}");

        if (presentation.Uncertain)
            ImGui.TextWrapped("Route or delivery evidence is incomplete. Counts include only observed events."u8);

        static void DrawState(string boundary, ReShadeRoute? state)
        {
            if (state is null)
            {
                ImGui.TextWrapped($"{boundary} · Unknown");
                return;
            }

            var recognized = state.Recognized switch { true => "yes", false => "no", null => "unknown" };
            ImGui.TextWrapped($"{boundary} · {SourceLabel(state.Source)} ({state.Route}) · {state.Reason} · Strikes {state.Strikes} · " +
                              $"Callback policy {state.Policy} · ReShade recognized {recognized} · Add-on support {state.Capability} · " +
                              $"NvPresent {state.NvPresent} · Order {state.Order}");
        }
    }

    private static void DrawRangeStatus(FrameTimingRange range, FrameTimingFrozenCapture? capture)
    {
        var summary = range.Summary;
        var frequency = summary.ClockFrequency;
        var retainedSeconds = (summary.CutoffTick - summary.RetainedFromTick) / (double)frequency;
        var elapsedSeconds = (summary.CutoffTick - summary.StartedTick) / (double)frequency;
        ImGui.TextUnformatted(capture is not null
                                  ? $"Measured overlay · {MeasuredSource(range.Presentation)} · At arming · {ArmingSource(capture.Options.Settings)}"
                                  : $"Measured overlay · {MeasuredSource(range.Presentation)} · Session {summary.SessionId} · Began {elapsedSeconds:F2} s before readout cutoff");
        if (capture is not null)
            ImGui.TextUnformatted($"Frozen capture · Session {summary.SessionId} · Recorded target {capture.Options.Settings.TargetRate:G} fps");
        ImGui.TextUnformatted($"Selected {range.DurationSeconds:F2} s · Retained {retainedSeconds:F2} s · Capacity {summary.Capacity:N0} records");
        ImGui.TextUnformatted($"Dropped {summary.DroppedRecords:N0} · Unread {summary.UnreadRecords:N0} this read · Evicted {summary.EvictedRecords:N0}");
        if (!range.CoverageComplete)
            ImGui.TextWrapped("Record coverage is incomplete in the selected range."u8);

        DrawDisplayPresentFailures(range.DisplayPresentFailures);
    }

    private static void DrawDisplayPresentFailures(FrameTimingDisplayPresentFailures? failures)
    {
        if (failures is { } observed)
        {
            var reason = observed.FirstHResult switch
            {
                DXGI.DXGI_ERROR_DEVICE_REMOVED => nameof(DXGI.DXGI_ERROR_DEVICE_REMOVED),
                DXGI.DXGI_ERROR_DEVICE_RESET => nameof(DXGI.DXGI_ERROR_DEVICE_RESET),
                DXGI.DXGI_ERROR_DEVICE_HUNG => nameof(DXGI.DXGI_ERROR_DEVICE_HUNG),
                DXGI.DXGI_ERROR_DRIVER_INTERNAL_ERROR => nameof(DXGI.DXGI_ERROR_DRIVER_INTERNAL_ERROR),
                _ => "HRESULT",
            };
            ImGui.TextWrapped($"Failed DXGI Present calls on the game display · {observed.Count:N0}\n" +
                              $"First failure at +{observed.FirstReturnSeconds:F3} s from range start ({reason} 0x{observed.FirstHResult:X8}).");
        }
    }

    private static string CaptureStopLabel(FrameTimingCaptureStopReason reason) => reason switch
    {
        FrameTimingCaptureStopReason.Manual => "Manual stop",
        FrameTimingCaptureStopReason.Deadline => "Timed deadline",
        FrameTimingCaptureStopReason.Disabled => "Monitoring turned off",
        FrameTimingCaptureStopReason.Capacity => "Capture capacity reached",
        FrameTimingCaptureStopReason.Shutdown => "Shutdown",
        _ => reason.ToString(),
    };

    private static void SetupPlot(double duration, double maxMilliseconds, bool compact)
    {
        // ImPlot's vertical text path cannot select the right texture for every glyph in a Dalamud font.
        ImPlot.SetupAxis(ImAxis.X1, "Seconds from range start"u8, ImPlotAxisFlags.Lock);
        ImPlot.SetupAxis(ImAxis.Y1, ImPlotAxisFlags.Lock);
        ImPlot.SetupAxisFormat(ImAxis.Y1, "%.4g ms"u8);
        var limit = Math.Max(0.1, maxMilliseconds);

        // The automatic tick spacing can overlap labels on the shorter plots.
        if (compact)
            ImPlot.SetupAxisTicks(ImAxis.Y1, 0, limit, 3);

        ImPlot.SetupAxesLimits(0, duration, -limit * 0.04, limit * 1.08, ImPlotCond.Always);
    }

    // Use the item group's ID as the seed because ImPlot pushes it only after setup finishes.
    private static ImPlotItemPtr GetPlotItem(ref ImPlotItemGroup items, ImU8String label) =>
        ImPlot.GetItem(ref items, ImGuiP.GetIDWithSeed(label, items.ID));

    private static bool IsPlotItemVisible(ref ImPlotItemGroup items, ImU8String label)
    {
        var item = GetPlotItem(ref items, label);
        return item.IsNull || item.Show;
    }

    private static void DrawCadenceSeriesMenu(ReadOnlySpan<byte> title, ReadOnlySpan<byte> budgetLabel, FrameTimingRange range, float width)
    {
        var plot = ImPlot.GetPlot(title);
        var preview = "Series"u8;
        var menuWidth = ImGui.CalcTextSize(preview).X + (2 * ImGui.GetStyle().FramePadding.X) + ImGui.GetFrameHeight();
        ImGui.SetNextItemWidth(Math.Max(1, Math.Min(width, menuWidth)));
        using var combo = ImRaii.Combo("##Cadence series"u8, preview);
        if (!combo || plot.IsNull)
            return;

        ref var items = ref plot.Items;
        foreach (var cadence in range.Cadence)
        {
            if (!cadence.Samples.Hitches.IsEmpty)
                DrawToggle(ref items, SourceLabel(cadence.Source));
        }

        DrawToggle(ref items, budgetLabel);

        static void DrawToggle(ref ImPlotItemGroup items, ImU8String label)
        {
            var item = GetPlotItem(ref items, label);
            if (item.IsNull)
                return;

            using var color = ImRaii.PushColor(ImGuiCol.CheckMark, item.Color);
            ImGui.Checkbox(label, ref item.Show);
        }
    }

    private static int GetPlotBucketCount(float width) => Math.Max(1, (int)(width / PlotBucketWidth));

    private static unsafe void PlotPoints(string label, FrameTimingPlotDisplay display)
    {
        fixed (double* x = display.Seconds.Span)
        {
            fixed (double* y = display.Milliseconds.Span)
            {
                ImPlot.SetNextMarkerStyle(ImPlotMarker.Circle, 2f, weight: 0f);
                ImPlot.PlotScatter(label, x, y, display.Seconds.Length);
            }
        }
    }

    private static int FindPoint(FrameTimingPlotDisplay display, Vector2 mouse, ref float bestDistance)
    {
        var seconds = display.Seconds.Span;
        var milliseconds = display.Milliseconds.Span;
        // Find the candidate interval by sorted X coordinate, then compare distances in screen pixels.
        var radius = MathF.Sqrt(bestDistance);
        var firstSecond = ImPlot.PixelsToPlot(mouse.X - radius, mouse.Y).X;
        var lastSecond = ImPlot.PixelsToPlot(mouse.X + radius, mouse.Y).X;
        var low = 0;
        var high = seconds.Length;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (seconds[middle] < firstSecond)
                low = middle + 1;
            else
                high = middle;
        }

        var nearest = -1;
        for (var i = low; i < seconds.Length && seconds[i] <= lastSecond; i++)
        {
            var point = ImPlot.PlotToPixels(seconds[i], milliseconds[i]);
            var distance = Vector2.DistanceSquared(mouse, point);
            if (distance >= bestDistance)
                continue;

            bestDistance = distance;
            nearest = i;
        }

        return nearest < 0 || display.SourceIndices.IsEmpty ? nearest : display.SourceIndices.Span[nearest];
    }

    private static void DrawCadenceStatistics(FrameTimingRange range)
    {
        if (!ImGui.CollapsingHeader("Cadence statistics"u8, ImGuiTreeNodeFlags.DefaultOpen))
            return;

        DrawPresentation(range.Presentation);
        if (range.Presentation.Measure == FrameTimingMeasure.Matched)
            ImGui.TextWrapped("Game update and Kernel Present use raw entries. Matched main delivery includes contention and excludes observation, foreign targets and repeats. A trailing gap stops when that route ends."u8);
        ImGui.TextUnformatted($"Frame budget {range.BudgetMilliseconds:F2} ms · Durations in ms");

        using (var table = ImRaii.Table("Cadence statistics table"u8, 10, TableFlags))
        {
            if (!table)
                return;

            ImGui.TableSetupColumn("Source"u8);
            ImGui.TableSetupColumn("Entries"u8);
            SetupDistributionColumns();
            ImGui.TableSetupColumn("> Budget"u8);
            ImGui.TableSetupColumn("Since last entry"u8);
            ImGui.TableSetupColumn("Coverage"u8);
            ImGui.TableHeadersRow();
            foreach (var cadence in range.Cadence)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextWrapped(SourceLabel(cadence.Source));
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(SourceDescription(cadence.Source));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{cadence.EntryCount:N0}");
                DrawDistributionColumns(cadence.Samples.Statistics);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{cadence.Samples.Statistics.OverBudget:N0}");
                ImGui.TableNextColumn();
                if (cadence.TrailingGapMilliseconds is { } gap)
                {
                    if (cadence.TrailingGapIsLowerBound)
                        ImGui.TextUnformatted($">= {gap:F2} ms");
                    else
                        ImGui.TextUnformatted($"{gap:F2} ms (incomplete)");
                }
                else
                {
                    ImGui.TextDisabled("—"u8);
                }

                ImGui.TableNextColumn();
                if (cadence.Measure == FrameTimingMeasure.Matched && !cadence.Active && !range.Presentation.Uncertain)
                {
                    ImGui.TextDisabled("Inactive"u8);
                }
                else if (!cadence.CoverageComplete)
                {
                    var unconfirmed = cadence.UnconfirmedIntervalCount;
                    if (unconfirmed == 0)
                        ImGui.TextUnformatted("Incomplete"u8);
                    else
                        ImGui.TextWrapped($"Incomplete ({unconfirmed:N0} unconfirmed {(unconfirmed == 1 ? "interval" : "intervals")})");
                }
                else
                {
                    ImGui.TextUnformatted(cadence.EntryCount == 0 ? "No entries" : "Complete");
                }
            }
        }

        foreach (var cadence in range.Cadence)
        {
            if (cadence.UnfinishedEntry is { } entry)
            {
                ImGui.TextWrapped(
                    $"{SourceLabel(cadence.Source)} entry on managed thread {entry.ThreadId} had no recorded completion before the selected range ended.");
            }
        }
    }

    private static void DrawDistributionStatistics(FrameTimingRange range)
    {
        if (!ImGui.CollapsingHeader("Phase and age statistics"u8))
            return;

        ImGui.TextWrapped("Elapsed samples include nested work, waiting, and possible descheduling. Spans can overlap across threads."u8);
        ImGui.TextUnformatted($"Completed in-range spans · Durations in ms · {(range.CoverageComplete ? "Complete coverage" : "Incomplete coverage")}");
        using var table = ImRaii.Table("Phase and age statistics table"u8, 7, TableFlags);
        if (!table)
            return;

        ImGui.TableSetupColumn("Boundary"u8);
        ImGui.TableSetupColumn("Source"u8);
        SetupDistributionColumns();
        ImGui.TableHeadersRow();
        foreach (var phase in range.Phases)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(SpanLabel(phase.Span));
            ImGui.TableNextColumn();
            ImGui.TextWrapped(PhaseSource(phase.Source, phase.Role));
            DrawDistributionColumns(phase.Samples.Statistics);
        }

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted("Main UI age at replay entry"u8);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted("All replay sources"u8);
        DrawDistributionColumns(range.MainUiAge.Statistics);
    }

    private static void SetupDistributionColumns()
    {
        ImGui.TableSetupColumn("Samples"u8);
        ImGui.TableSetupColumn("p50"u8);
        ImGui.TableSetupColumn("p95"u8);
        ImGui.TableSetupColumn("p99"u8);
        ImGui.TableSetupColumn("Max"u8);
    }

    private static void DrawDistributionColumns(FrameTimingStatistics statistics)
    {
        ImGui.TableNextColumn();
        ImGui.TextUnformatted($"{statistics.Count:N0}");
        DrawStatistic(statistics.P50);
        DrawStatistic(statistics.P95);
        DrawStatistic(statistics.P99);
        DrawStatistic(statistics.Max);
    }

    private static void DrawStatistic(double? sample)
    {
        ImGui.TableNextColumn();
        if (sample is { } milliseconds)
            ImGui.TextUnformatted($"{milliseconds:F2}");
        else
            ImGui.TextDisabled("—"u8);
    }

    private static void DrawReplayStatistics(FrameTimingRange range)
    {
        if (!ImGui.CollapsingHeader("Main replay and overlay outcomes"u8))
            return;

        ImGui.TextUnformatted(
            $"All routes · Ready attempts {range.ReadyAttempts:N0} · Publications {range.Publications:N0} · Completed replays {range.CompletedReplays:N0}");
        ImGui.TextWrapped(
            $"Unknown replay ages {range.UnknownReplayAges:N0} · Completed replays with unknown snapshot IDs {range.UnknownReplaySnapshots:N0}");
        ImGui.TextUnformatted($"Observed snapshot reuse · {(range.CoverageComplete ? "Complete range coverage" : "Incomplete range coverage")}");
        ImGui.TextDisabled("Reuse counts apply to the selected range."u8);
        if (range.SnapshotReuse.IsEmpty)
        {
            ImGui.TextDisabled("No identified snapshots were published or replayed in this range."u8);
        }
        else
        {
            var tableHeight = 7 * ImGui.GetTextLineHeightWithSpacing();
            using var table = ImRaii.Table(
                "Observed snapshot reuse table"u8,
                2,
                TableFlags | ImGuiTableFlags.ScrollY,
                new Vector2(0, tableHeight));
            if (table)
            {
                ImGui.TableSetupScrollFreeze(0, 1);
                ImGui.TableSetupColumn("Snapshot ID"u8);
                ImGui.TableSetupColumn("Observed completed replays"u8);
                ImGui.TableHeadersRow();
                ImGuiClip.ClippedDraw(range.SnapshotReuse, static snapshot =>
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{snapshot.SnapshotId}");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{snapshot.CompletedReplays:N0}");
                }, -1f);
            }
        }

        if (range.OverlayOutcomes.IsEmpty)
        {
            ImGui.TextDisabled("No completed overlay callbacks in this range."u8);
            return;
        }

        using var outcomes = ImRaii.Table("Overlay outcomes table"u8, 3, TableFlags);
        if (!outcomes)
            return;

        ImGui.TableSetupColumn("Overlay source"u8);
        ImGui.TableSetupColumn("Callback outcome"u8);
        ImGui.TableSetupColumn("Count"u8);
        ImGui.TableHeadersRow();
        foreach (var outcome in range.OverlayOutcomes)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(SourceLabel(outcome.Source));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(OutcomeLabel(outcome.Outcome));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{outcome.Count:N0}");
        }
    }

    private static void DrawRecovery(string label, FrameTimingRecovery recovery)
    {
        var operations = recovery.Operations;
        var entries = operations.Length == 1 ? "1 entry" : $"{operations.Length:N0} entries";
        ImGui.TextWrapped($"{label} · {entries} without a retained completion at cutoff · " +
                          (recovery.CoverageComplete ? "Complete coverage" : "Incomplete coverage"));
        if (!recovery.HasReplayEvidence)
            ImGui.TextWrapped("Renderer completion evidence is unavailable for this collector."u8);
        if (recovery.Truncated)
            ImGui.TextWrapped("The list was truncated. Additional operations may be missing."u8);
        if (operations.IsEmpty)
            return;

        using var id = ImRaii.PushId(label);
        using var table = ImRaii.Table(
            "Operations at cutoff"u8,
            5,
            TableFlags | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new Vector2(0, (2 + (2 * Math.Min(operations.Length, 5))) * ImGui.GetTextLineHeightWithSpacing()),
            Math.Max(ImGui.GetContentRegionAvail().X, 72 * ImGui.GetFontSize()));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Operation / parent"u8);
        ImGui.TableSetupColumn("Source / boundary"u8, ImGuiTableColumnFlags.WidthFixed, 18 * ImGui.GetFontSize());
        ImGui.TableSetupColumn("Thread / snapshot"u8);
        ImGui.TableSetupColumn("Entry tick"u8);
        ImGui.TableSetupColumn("Status / time since entry"u8);
        ImGui.TableHeadersRow();
        ImGuiClip.ClippedDraw(operations, static operation =>
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"#{operation.OperationId}");
            ImGui.TextUnformatted(operation.ParentOperationId is { } parent ? $"Parent #{parent}" : "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(OperationSource(operation.Source, operation.Span));
            ImGui.TextUnformatted(SpanLabel(operation.Span));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"Managed thread {operation.ThreadId}");
            if (operation.SnapshotId is { } snapshot)
                ImGui.TextUnformatted($"Snapshot #{snapshot}");
            else
                ImGui.TextDisabled(operation.Span == FrameTimingSpan.CaptureReplayEntry ? "Unknown snapshot"u8 : "—"u8);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{operation.EntryTick}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(operation.CompletionUnknown ? "Completion unknown"u8 : "Outstanding at cutoff"u8);
            ImGui.TextUnformatted($"{operation.MillisecondsToCutoff:G6} ms since entry");
        }, -1f);
    }

    private static string ArmingSource(FrameTimingCaptureSettings settings) =>
        settings.EffectivePresentationSource == FrameTimingSource.None ? "Unknown" : SourceLabel(settings.EffectivePresentationSource);

    private static void DrawComparisonMetadata(FrameTimingComparisonMetadata capture, bool localOriginal = false)
    {
        var settings = capture.Settings;
        var notes = capture.Notes;
        var qualification = capture.Qualification;
        var requested = capture.RequestedDuration is { } duration ? $"{duration.TotalSeconds:G6} s requested" : "manual duration";
        ImGui.TextUnformatted(capture.IsSanitized ? "Sanitized v1"u8 : localOriginal ? "Local original"u8 : "Standard file"u8);
        var missing = capture.IsSanitized ? "Withheld" : "unavailable";
        ImGui.TextWrapped($"Build {settings.BuildVersion}\nRevision {settings.Revision ?? missing}\nSCM {settings.ScmVersion ?? missing}");
        if (capture.IsSanitized)
            ImGui.TextWrapped("Workload / warmup · Withheld\nMachine / graphics · Withheld"u8);

        ImGui.TextWrapped($"Collector {capture.CollectorVersion} · Clock {capture.ClockFrequency:N0} Hz");
        ImGui.TextWrapped($"At arming · {ArmingSource(settings)}\nMeasured overlay · {MeasuredSource(capture.Presentation)}");
        DrawPresentation(capture.Presentation);
        ImGui.TextWrapped($"Recorded budget · {capture.BudgetMilliseconds:G6} ms ({settings.TargetRate:G6} Hz)");
        ImGui.TextWrapped(
            $"Legacy tracking at arm time: Draw {(settings.DrawTrackingEnabled ? "on" : "off")}, Framework {(settings.FrameworkTrackingEnabled ? "on" : "off")}");
        ImGui.TextWrapped(
            $"{capture.DurationSeconds:G6} s actual · {requested} · {capture.LeadIn.TotalSeconds:G6} s lead-in\nStop: {CaptureStopLabel(capture.StopReason)}");
        ImGui.TextWrapped(
            $"Coverage: {(capture.CoverageComplete ? "complete" : "incomplete")} · {capture.RecordCount:N0} records\n" +
            $"Capacity {capture.Capacity:N0} · Dropped {capture.DroppedRecords:N0} · Unread {capture.UnreadRecords:N0}");
        DrawDisplayPresentFailures(capture.DisplayPresentFailures);
        ImGui.TextWrapped($"Closed-window qualification: {qualification.Status}. {qualification.Reason}");
        ImGui.TextWrapped($"Observed replay entries: {qualification.ReplayEntries:N0}");
        if (qualification.VerifiedSnapshotId is { } snapshot)
            ImGui.TextWrapped($"Verified hidden snapshot: #{snapshot}");

        ImGui.TextWrapped($"Operator confirmed closed controls: {(notes.ConfirmClosedControls ? "yes" : "no")}");
        if (!string.IsNullOrEmpty(notes.Workload))
            ImGui.TextWrapped($"Workload / warmup: {notes.Workload}");

        if (!string.IsNullOrEmpty(notes.Machine))
            ImGui.TextWrapped($"Machine / graphics: {notes.Machine}");
    }

    private static string ComparisonLimitLabel(FrameTimingComparisonLimit limit) => limit switch
    {
        FrameTimingComparisonLimit.CollectorVersionsDiffer => "Collector versions differ. Check the measure and role for each series.",
        FrameTimingComparisonLimit.CadenceMeasuresDiffer =>
            "Raw callback entries can include other targets and repeats. Matched main delivery counts the first eligible entry per game call. These overlay measures have no shared delta.",
        FrameTimingComparisonLimit.MixedRoutes => "The measured range includes multiple routes. Replay totals and UI age combine them.",
        FrameTimingComparisonLimit.RouteUncertain => "Route history is incomplete. Overlay deltas that require known route boundaries are unavailable.",
        FrameTimingComparisonLimit.UnknownRoles => "Overlay spans with unknown roles cannot be compared to drawing, observation or correlation.",
        FrameTimingComparisonLimit.BaselineCollectorValidationReduced =>
            "Baseline uses an unrecognized collector version. Collector-specific timing and replay checks were skipped.",
        FrameTimingComparisonLimit.CandidateCollectorValidationReduced =>
            "Candidate uses an unrecognized collector version. Collector-specific timing and replay checks were skipped.",
        FrameTimingComparisonLimit.RevisionUnavailable => "Revision metadata is unavailable for at least one build.",
        FrameTimingComparisonLimit.PresentationSourcesDiffer => "Presentation sources differ. Compare only matching callbacks and events.",
        FrameTimingComparisonLimit.PresentationSourceUnknown => "The effective presentation source was not identified.",
        FrameTimingComparisonLimit.TargetRatesDiffer => "Target rates differ. Over-budget counts use each capture's recorded budget.",
        FrameTimingComparisonLimit.LegacyTrackingNotRecordedDuringCapture =>
            "Legacy tracking changes during lead-in or measurement are not recorded. Matching arm-time samples do not establish matching settings during measurement.",
        FrameTimingComparisonLimit.LegacyTrackingSamplesDiffer => "Legacy Draw or Framework tracking samples differ at arm time.",
        FrameTimingComparisonLimit.CapacitiesDiffer => "Capture capacities differ.",
        FrameTimingComparisonLimit.RequestedTimingDiffers => "Requested duration or lead-in differs.",
        FrameTimingComparisonLimit.ActualTimingDiffers => "Actual capture duration or stop reason differs.",
        FrameTimingComparisonLimit.IncompleteCoverage => "Coverage is incomplete in at least one capture. Observed samples are not a complete workload distribution.",
        FrameTimingComparisonLimit.ClosedWindowNotQualified => "Closed-window qualification was not demonstrated for both captures.",
        FrameTimingComparisonLimit.OperatorConfirmationMissing => "At least one capture lacks operator confirmation that controls were closed.",
        FrameTimingComparisonLimit.OperatorNotesDiffer => "Operator workload or machine notes differ.",
        FrameTimingComparisonLimit.BaselineSanitized => "Baseline withholds user notes. Recorded plugin names remain visible. IDs apply only within that file.",
        FrameTimingComparisonLimit.CandidateSanitized => "Candidate withholds user notes. Recorded plugin names remain visible. IDs apply only within that file.",
        FrameTimingComparisonLimit.ContributorGroupsDiffer => "Contributor selections differ. Probe cost and observable work can differ between runs.",
        FrameTimingComparisonLimit.IncompleteContributorCoverage => "Contributor evidence is incomplete in at least one capture. Check retention, missing links and owner mappings.",
        FrameTimingComparisonLimit.GpuTimingDiffers => "Only one capture sampled GPU commands. Query overhead can affect CPU measurements.",
        FrameTimingComparisonLimit.IncompleteGpuCoverage => "At least one capture lost GPU observations. Check skipped and dropped counts before comparing progress.",
        _ => "Unrecognized comparison limit.",
    };

    private static void DrawComparisonCadence(FrameTimingCaptureComparisonResult result)
    {
        if (!ImGui.CollapsingHeader("Cadence (complete adjacent intervals)"u8, ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.TextWrapped("Cadence does not establish displayed pacing. Matched delivery includes framework contention. Trailing gaps end at deactivation or cutoff."u8);
        using var table = ImRaii.Table("Comparison cadence"u8, 4, TableFlags);
        if (!table)
            return;

        SetupComparisonColumns();
        foreach (var row in result.Cadence)
        {
            DrawComparisonRow(CadenceLabel(row.Source, row.Measure), CadenceCoverage(row.Baseline), CadenceCoverage(row.Candidate));
            DrawComparisonCount("Entries", row.Entries);
            DrawComparisonCount("Unconfirmed intervals", row.UnconfirmedIntervals);
            FormatComparisonStatistics(row.Statistics, DrawComparisonRow);
            var overBudget = row.Statistics.OverBudget;
            DrawComparisonRow(
                "Over budget",
                FormatBudgetCount(overBudget.Baseline, result.Baseline),
                FormatBudgetCount(overBudget.Candidate, result.Candidate),
                FormatCountDelta(overBudget.Delta));
            DrawComparisonRow(
                "Observed trailing gap",
                FormatComparisonGap(row.Baseline),
                FormatComparisonGap(row.Candidate),
                FormatMeasurementDelta(row.TrailingGap));
            if (row.Baseline?.UnfinishedEntry is not null || row.Candidate?.UnfinishedEntry is not null)
                DrawComparisonRow("Entry without an in-range completion", FormatUnfinished(row.Baseline), FormatUnfinished(row.Candidate));
        }
    }

    private static string CadenceCoverage(FrameTimingComparisonCadence? row) =>
        row is null ? "—" : row.CoverageComplete ? "Complete coverage" : "Incomplete coverage";

    private static string FormatBudgetCount(int? count, FrameTimingComparisonMetadata run) =>
        count is { } value ? $"{value:N0} (> {run.BudgetMilliseconds:G6} ms at {run.Settings.TargetRate:G6} Hz)" : "—";

    private static string FormatComparisonGap(FrameTimingComparisonCadence? row) =>
        row?.TrailingGapMilliseconds is not { } gap ? "—"
            : row.TrailingGapIsLowerBound ? $"At least {gap:G6} ms without another entry"
            : $"{gap:G6} ms since the last observed entry (incomplete endpoint coverage)";

    private static string FormatUnfinished(FrameTimingComparisonCadence? row) =>
        row?.UnfinishedEntry is { } entry ? $"{SpanLabel(entry.Span)} on managed thread {entry.ThreadId}" : "—";

    private static void DrawComparisonReplay(FrameTimingComparisonReplayRow replay)
    {
        if (!ImGui.CollapsingHeader("Main UI age at replay entry"u8, ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.TextWrapped("Main UI age and replay totals span all measured routes. Age uses same-session metadata from completed in-range replay measurements."u8);
        using var table = ImRaii.Table("Comparison replay"u8, 4, TableFlags);
        if (!table)
            return;

        SetupComparisonColumns();
        FormatComparisonStatistics(replay.MainUiAge, DrawComparisonRow);
        DrawComparisonCount("Unknown age", replay.UnknownAges);
        DrawComparisonCount("Ready attempts", replay.ReadyAttempts);
        DrawComparisonCount("Publications", replay.Publications);
        DrawComparisonCount("Completed replays", replay.CompletedReplays);
        DrawComparisonCount("Completed replays with unknown snapshot", replay.UnknownSnapshots);
    }

    private static void SetupComparisonColumns()
    {
        ImGui.TableSetupColumn("Statistic"u8);
        ImGui.TableSetupColumn("Baseline"u8);
        ImGui.TableSetupColumn("Candidate"u8);
        ImGui.TableSetupColumn("Candidate − Baseline"u8);
        ImGui.TableHeadersRow();
    }

    private static void FormatComparisonStatistics(FrameTimingComparedStatistics statistics, Action<ComparisonRow> addRow)
    {
        addRow(FormatComparisonCount("Samples", statistics.Count));
        AddMeasurement("p50", statistics.P50);
        AddMeasurement("p95", statistics.P95);
        AddMeasurement("p99", statistics.P99);
        AddMeasurement("Max", statistics.Max);

        void AddMeasurement(string label, FrameTimingComparedMeasurement measurement) =>
            addRow(new(
                label,
                measurement.Baseline is { } baseline ? $"{baseline:G6} ms" : "—",
                measurement.Candidate is { } candidate ? $"{candidate:G6} ms" : "—",
                FormatMeasurementDelta(measurement)));
    }

    private static void DrawComparisonCount(string label, FrameTimingComparedCount count) =>
        DrawComparisonRow(FormatComparisonCount(label, count));

    private static ComparisonRow FormatComparisonCount(string label, FrameTimingComparedCount count) =>
        new(label, count.Baseline?.ToString("N0") ?? "—", count.Candidate?.ToString("N0") ?? "—", FormatCountDelta(count.Delta));

    private static string FormatCountDelta(int? delta) => delta is { } count ? $"{count:+#,0;-#,0;0}" : "—";

    private static string FormatMeasurementDelta(FrameTimingComparedMeasurement measurement)
    {
        if (measurement.Delta is not { } delta)
            return "—";

        var milliseconds = $"{(delta > 0 ? "+" : string.Empty)}{delta:G6} ms";
        return measurement.PercentChange is { } percent ? $"{milliseconds} ({percent:+0.##;-0.##;0}%)" : milliseconds;
    }

    private static void DrawComparisonRow(ComparisonRow row) =>
        DrawComparisonRow(row.Label, row.Baseline, row.Candidate, row.Delta);

    private static void DrawComparisonRow(string label, string baseline = "", string candidate = "", string delta = "")
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextWrapped(label);
        ImGui.TableNextColumn();
        ImGui.TextWrapped(baseline);
        ImGui.TableNextColumn();
        ImGui.TextWrapped(candidate);
        ImGui.TableNextColumn();
        ImGui.TextWrapped(delta);
    }

    private void DrawInspectionResult(FrameTimingCaptureProjection capture)
    {
        ImGui.Separator();
        this.DrawConversionControls(capture);
        DrawComparisonMetadata(capture.Metadata);
        if (capture.Metadata.HasReducedCollectorValidation)
            ImGui.TextWrapped("Unrecognized collector version. Collector-specific timing and replay checks were skipped."u8);

        DrawRecovery("Saved capture", capture.Metadata.Recovery);
        DrawContributors("Saved capture", capture.Metadata.Details, capture.Metadata.Gpu);
        ImGui.TextDisabled("Slow callbacks are unavailable in saved captures."u8);
        ImGui.Separator();
        ImGui.TextWrapped("Matched main delivery includes contention and excludes observation, foreign targets and repeats. Trailing gaps stop at deactivation or cutoff. Displayed pacing is unavailable."u8);
        foreach (var row in capture.Cadence)
        {
            ImGui.TextWrapped($"{CadenceLabel(row.Source, row.Measure)} · {row.EntryCount:N0} entries · {CadenceCoverage(row)} · " +
                              $"{row.UnconfirmedIntervalCount:N0} unconfirmed intervals · {FormatComparisonGap(row)}");
        }

        var replay = capture.Replay;
        ImGui.TextWrapped($"All routes · Ready attempts {replay.ReadyAttempts:N0} · Publications {replay.Publications:N0} · Completed replays {replay.CompletedReplays:N0}");
        ImGui.TextWrapped($"Unknown snapshot IDs {replay.UnknownSnapshots:N0} · Unknown ages {replay.UnknownAges:N0}");
        ImGui.TextWrapped("Completed intervals and inclusive spans in ms. Trailing gaps and outstanding work are excluded. Only cadence uses the recorded budget."u8);
        using var table = ImRaii.Table("Saved capture statistics"u8, 7, TableFlags);
        if (!table)
            return;

        ImGui.TableSetupColumn("Series"u8);
        SetupDistributionColumns();
        ImGui.TableSetupColumn("> Budget"u8);
        ImGui.TableHeadersRow();
        // The projection is immutable. Keep column wrapping dynamic while reusing the formatted values.
        var format = NumberFormatInfo.CurrentInfo;
        if (this.formattedInspection is not { } cached || !ReferenceEquals(cached.Capture, capture) || cached.Format != format)
        {
            var rows = new List<string?[]>(capture.Cadence.Length + capture.Phases.Length + 1);
            foreach (var row in capture.Cadence)
                rows.Add(FormatRow(CadenceLabel(row.Source, row.Measure), row.Statistics, true));
            foreach (var phase in capture.Phases)
                rows.Add(FormatRow($"{SpanLabel(phase.Span)} ({PhaseSource(phase.Source, phase.Role)})", phase.Statistics));
            rows.Add(FormatRow("Main UI age at replay entry (all routes)", replay.MainUiAge));
            this.formattedInspection = cached = new(capture, format, rows);
        }

        foreach (var row in cached.Rows)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextWrapped(row[0]!);
            for (var i = 1; i < row.Length; i++)
            {
                ImGui.TableNextColumn();
                if (row[i] is { } text)
                    ImGui.TextUnformatted(text);
                else
                    ImGui.TextDisabled("—"u8);
            }
        }

        static string?[] FormatRow(string label, FrameTimingStatistics stats, bool cadence = false) =>
        [
            label, stats.Count.ToString("N0"), stats.P50?.ToString("F2"), stats.P95?.ToString("F2"),
            stats.P99?.ToString("F2"), stats.Max?.ToString("F2"), cadence ? stats.OverBudget.ToString("N0") : "—",
        ];
    }

    private void DrawComparisonResult(FrameTimingCaptureComparisonResult result)
    {
        ImGui.Separator();
        using (var metadata = ImRaii.Table("Comparison metadata"u8, 2, TableFlags))
        {
            if (metadata)
            {
                ImGui.TableSetupColumn("Baseline"u8);
                ImGui.TableSetupColumn("Candidate"u8);
                ImGui.TableHeadersRow();
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                DrawComparisonMetadata(result.Baseline);
                ImGui.TableNextColumn();
                DrawComparisonMetadata(result.Candidate, result.CandidateIsLocalOriginal);
            }
        }

        DrawRecovery("Baseline", result.Baseline.Recovery);
        DrawRecovery("Candidate", result.Candidate.Recovery);
        DrawContributors("Baseline", result.Baseline.Details, result.Baseline.Gpu);
        DrawContributors("Candidate", result.Candidate.Details, result.Candidate.Gpu);
        if (!result.Limits.IsEmpty)
        {
            ImGui.TextUnformatted("Comparability limits"u8);
            foreach (var limit in result.Limits)
                ImGui.TextWrapped($"• {ComparisonLimitLabel(limit)}");
        }

        ImGui.TextWrapped("Deltas are candidate minus baseline. — means unavailable. Percent change needs a nonzero baseline."u8);
        DrawComparisonCadence(result);
        this.DrawComparisonElapsed(result);
        DrawComparisonReplay(result.Replay);
    }

    private void DrawComparisonElapsed(FrameTimingCaptureComparisonResult result)
    {
        if (!ImGui.CollapsingHeader("Inclusive elapsed spans"u8, ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.TextWrapped("Only completed spans with both endpoints in range count. Spans include nested work and waiting and can overlap."u8);
        if (result.Phases.IsEmpty)
        {
            ImGui.TextDisabled("No completed elapsed samples."u8);
            return;
        }

        using var table = ImRaii.Table("Comparison elapsed spans"u8, 4, TableFlags);
        if (!table)
            return;

        // Only cache the text. ImGui still wraps each cell at the current column width.
        var format = NumberFormatInfo.CurrentInfo;
        if (this.formattedPhases is not { } cached || cached.Phases != result.Phases || cached.Format != format)
        {
            var rows = new List<ComparisonRow>(result.Phases.Length * 6);
            Action<ComparisonRow> addRow = rows.Add;
            foreach (var phase in result.Phases)
            {
                rows.Add(new($"{SpanLabel(phase.Span)} ({PhaseSource(phase.Source, phase.Role)})"));
                FormatComparisonStatistics(phase.Statistics, addRow);
            }

            this.formattedPhases = cached = new(result.Phases, format, rows);
        }

        SetupComparisonColumns();
        foreach (var row in cached.Rows)
            DrawComparisonRow(row);
    }

    private void ClearReadout()
    {
        this.formattedPhases = null;
        this.formattedInspection = null;
        this.selection = null;
        this.controller.StopReadout();
    }

    private void DrawContents()
    {
        this.controller.UpdateCollectionControls();
        this.controller.UpdateCaptureControls();
        this.DrawViewSelector();
        if (this.view == MonitorView.Charts)
            this.controller.UpdateComparison();

        var liveSettingsChanged = this.DrawControls();
        var frozenCapture = this.DrawCaptureControls();
        if (this.controller.CollectionError is { } collectionError)
            ImGui.TextWrapped(collectionError);

        if (this.view != MonitorView.Charts)
        {
            this.DrawComparison(frozenCapture?.Identity);
            return;
        }

        var capture = this.showFrozenCapture ? frozenCapture : null;
        if (liveSettingsChanged && capture is null)
            this.ClearSelection();

        // Estimate the initial bucket counts until ImPlot reports the actual chart widths.
        if (this.cadenceBuckets == 0)
            this.cadenceBuckets = this.phaseBuckets = this.ageBuckets = GetPlotBucketCount(ImGui.GetContentRegionAvail().X);

        // On mouse-down, hit-test the readout shown when the click began.
        var deferPublication = ImGui.IsMouseClicked(ImGuiMouseButton.Left) &&
                               ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        this.controller.RequestReadout(
            this.historySeconds,
            this.targetRate,
            this.includeUncertainStopBoundary,
            new(this.cadenceBuckets, this.phaseBuckets, this.ageBuckets),
            deferPublication,
            capture);

        var readoutError = this.controller.ReadoutError;
        if (readoutError is not null)
            ImGui.TextWrapped(readoutError);

        if (this.controller.PlotReadout is not { } readout)
        {
            if (this.controller.HasConfirmedNoSession)
                ImGui.TextDisabled("No timing session has been recorded."u8);
            else if (readoutError is null)
                ImGui.TextDisabled("Preparing the timing readout…"u8);

            return;
        }

        var range = readout.Range;
        if (this.selection is { } selected && selected.SessionId != range.Summary.SessionId)
            this.selection = null;

        DrawRangeStatus(range, capture);
        var phase = this.DrawPhaseSelector(range);

        using (ImRaii.AlignedPlots("Frame timing charts"u8))
        {
            this.DrawCadencePlot(readout);
            this.DrawMetricPlot(
                "Phase elapsed"u8, readout, phase?.Samples, "Elapsed span", "No completed phase samples"u8,
                ref this.phaseBuckets, labelSelectionBySpan: true);
            this.DrawMetricPlot(
                "Main UI age at replay entry"u8, readout, range.MainUiAge, "Main UI age", "No known replay ages sampled in this range"u8,
                ref this.ageBuckets, scaleToPlottedValues: true);
        }

        this.DrawHitchDetails(capture is not null);
        DrawCadenceStatistics(range);
        DrawDistributionStatistics(range);
        DrawReplayStatistics(range);
    }

    private void DrawViewSelector()
    {
        if (ImGui.RadioButton("Charts##FrameTimingView"u8, this.view == MonitorView.Charts) && this.view != MonitorView.Charts)
        {
            this.view = MonitorView.Charts;
            this.formattedInspection = null;
            this.controller.CancelPendingComparison();
        }

        ImGui.SameLine();
        if (ImGui.RadioButton("Compare##FrameTimingView"u8, this.view == MonitorView.Compare) && this.view != MonitorView.Compare)
        {
            this.view = MonitorView.Compare;
            this.ClearReadout();
        }

        ImGui.SameLine();
        if (ImGui.RadioButton("Inspect##FrameTimingView"u8, this.view == MonitorView.Inspect) && this.view != MonitorView.Inspect)
        {
            this.view = MonitorView.Inspect;
            this.ClearReadout();
        }

        DrawGuide();
    }

    private void DrawComparison(long? frozenCaptureIdentity)
    {
        ImGui.Separator();
        var inspect = this.view == MonitorView.Inspect;
        // Synchronize edits first so completed jobs cannot publish against old inputs.
        if (inspect)
        {
            ImGui.TextWrapped("Open one saved .frametime capture, even with monitoring Off. Results use its recorded target rate."u8);
            ImGui.InputText("Saved capture"u8, ref this.inspectionPath, MaximumPathLength);
            this.controller.SetInspectionPath(this.inspectionPath);
        }
        else
        {
            ImGui.TextWrapped("Compare two .frametime captures, even with monitoring Off. Results use each capture's recorded target rate."u8);
            ImGui.InputText("Baseline"u8, ref this.baselinePath, MaximumPathLength);
            if (frozenCaptureIdentity is null)
                this.useFrozenCandidate = false;

            using (ImRaii.Disabled(frozenCaptureIdentity is null))
                ImGui.Checkbox("Use current frozen capture"u8, ref this.useFrozenCandidate);

            if (this.useFrozenCandidate)
                ImGui.TextWrapped("Local original · The candidate includes local details and edited notes. Open the saved file to see what you shared."u8);
            else
                ImGui.InputText("Candidate"u8, ref this.candidatePath, MaximumPathLength);

            this.controller.SetComparisonPaths(
                this.baselinePath,
                this.candidatePath,
                this.useFrozenCandidate ? frozenCaptureIdentity : null,
                this.useFrozenCandidate ? this.GetExportNotes() : null);
        }

        this.controller.UpdateComparison();

        using (ImRaii.Disabled(!this.controller.CanStartComparison))
        {
            if (ImGui.Button(inspect ? "Inspect"u8 : "Compare"u8))
                this.controller.TryStartComparison();
        }

        if (this.controller.IsComparingCaptures)
        {
            ImGui.SameLine();
            using (ImRaii.Disabled(this.controller.IsCancelingComparison))
            {
                if (ImGui.Button("Cancel"u8))
                    this.controller.InvalidateComparison();
            }

            if (this.controller.IsComparingCaptures)
            {
                ImGui.TextDisabled(this.controller.IsCancelingComparison ? "Waiting for the canceled job to finish…"u8
                                       : this.controller.IsConvertingInspection ? "Exporting a sanitized copy of the inspected capture…"u8
                                       : inspect ? "Reading capture…"u8 : "Comparing captures…"u8);
            }
        }
        else if (this.controller.HasCaptureWork)
        {
            ImGui.TextDisabled("Finish the capture or export before opening saved captures."u8);
        }

        if (this.controller.Comparison is null)
            this.formattedPhases = null;
        if (this.controller.Inspection is null)
        {
            this.formattedInspection = null;
            this.conversion = null;
        }

        if (this.controller.ComparisonError is { } error)
            ImGui.TextWrapped(error);
        else if (this.controller.Inspection is { } inspection)
            this.DrawInspectionResult(inspection);
        else if (this.controller.ConversionError is { } conversionError)
            ImGui.TextWrapped(conversionError);
        else if (this.controller.Comparison is { } comparison)
            this.DrawComparisonResult(comparison);
    }

    private bool DrawControls()
    {
        var changing = this.controller.IsChangingCollection;
        var collecting = this.controller.IsEnabled;
        using (ImRaii.Disabled(changing))
        {
            if (ImGui.Checkbox("Enable monitoring"u8, ref collecting))
                this.controller.SetEnabled(collecting);
        }

        ImGui.SameLine();
        if (changing)
            ImGui.TextDisabled("Changing collection…"u8);
        else
            ImGui.TextDisabled(this.controller.IsEnabled ? "Collecting" : "Off");

        var startup = this.controller.EnableOnStartup;
        if (ImGui.Checkbox("Enable on startup"u8, ref startup))
            this.controller.EnableOnStartup = startup;
        ImGui.SameLine();
        ImGui.TextDisabled("Applies on next launch"u8);

        if (this.controller.ActiveOverlaySource is { } source)
            ImGui.TextUnformatted($"Session now · {SourceLabel(source)}");
        else
            ImGui.TextDisabled("Session now · Overlay source unavailable"u8);

        var historyLabel = "Visible history"u8;
        var rateLabel = this.view != MonitorView.Charts ? "Capture target rate"u8 : "Target rate"u8;
        var style = ImGui.GetStyle();
        var sliderWidth = Math.Max(1, MathF.Floor(9 * ImGui.GetFontSize()));
        var rateLabelWidth = ImGui.CalcTextSize(rateLabel).X + style.ItemInnerSpacing.X;
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var settingsChanged = false;
        if (this.view == MonitorView.Charts)
        {
            var historyLabelWidth = ImGui.CalcTextSize(historyLabel).X + style.ItemInnerSpacing.X;
            var rowWidth = (2 * sliderWidth) + historyLabelWidth + rateLabelWidth + style.ItemSpacing.X;
            ImGui.SetNextItemWidth(Math.Clamp(availableWidth - historyLabelWidth, 1, sliderWidth));
            settingsChanged = ImGui.SliderInt(historyLabel, ref this.historySeconds, 1, 60, "%d s"u8, ImGuiSliderFlags.AlwaysClamp);
            if (rowWidth <= availableWidth)
                ImGui.SameLine();
        }

        ImGui.SetNextItemWidth(Math.Clamp(ImGui.GetContentRegionAvail().X - rateLabelWidth, 1, sliderWidth));
        settingsChanged |= ImGui.SliderInt(rateLabel, ref this.targetRate, 10, 500, "%d fps"u8, ImGuiSliderFlags.AlwaysClamp);

        if (this.controller.IsEnabled)
        {
            settingsChanged |= this.includeUncertainStopBoundary;
            this.includeUncertainStopBoundary = false;
        }
        else if (this.view == MonitorView.Charts && this.controller.LatestSummary is { CanExcludeUncertainStopBoundary: true } summary)
        {
            var boundaryMilliseconds = (summary.CutoffTick - summary.AdmissionConfirmedThroughTick) * 1000.0 / summary.ClockFrequency;
            settingsChanged |= ImGui.Checkbox("Include uncertain stop boundary"u8, ref this.includeUncertainStopBoundary);
            ImGui.SameLine();
            ImGui.TextDisabled($"{boundaryMilliseconds:G3} ms before the stop cutoff");
        }

        return settingsChanged;
    }

    private FrameTimingFrozenCapture? DrawCaptureControls()
    {
        var capture = this.controller.FrozenCapture;
        if (capture is not null)
        {
            if (this.lastFrozenCapture != capture.Identity)
            {
                this.lastFrozenCapture = capture.Identity;
                if (this.showFrozenCapture)
                    this.ClearSelection();

                this.PrepareFrozenCaptureControls(capture);
            }
        }
        else if (this.showFrozenCapture)
        {
            this.showFrozenCapture = false;
            this.ClearSelection();
        }

        var status = this.controller.CaptureStatus;
        var automatic = this.controller.IsStartingCapture ? null : this.controller.AutomaticExport;
        if (!this.controller.IsStartingCapture && (this.controller.CaptureError is null || automatic is not null))
            this.requestedCapture = null;

        if (automatic is not null && this.lastAutomaticCapture != automatic.CaptureId)
        {
            // Consume the opt-in only after successful arming. Leave invalid input in place for correction.
            this.lastAutomaticCapture = automatic.CaptureId;
            this.automaticExport = false;
            if (automatic.Sanitize)
                this.sanitizedAutomatic = null;
            else
                this.standardAutomatic = null;
        }

        var label = status is not null ? "Captures (in progress)###FrameTimingCaptures"u8
                  : this.controller.CaptureError is not null ? "Captures (error)###FrameTimingCaptures"u8
                  : this.controller.IsExportingCapture ? "Captures (exporting)###FrameTimingCaptures"u8
                  : automatic?.Error is not null && this.controller.ExportedCapturePath is null ? "Captures (automatic export failed)###FrameTimingCaptures"u8
                  : capture is not null ? "Captures (frozen capture available)###FrameTimingCaptures"u8
                  : "Captures###FrameTimingCaptures"u8;
        if (!ImGui.CollapsingHeader(label))
            return capture;

        var sanitize = this.controller.SanitizeCaptures;
        if (ImGui.Checkbox("Sanitize captures"u8, ref sanitize))
            this.controller.SanitizeCaptures = sanitize;
        ImGui.SameLine();
        ImGui.TextDisabled(sanitize ? "Next capture · Sanitized"u8 : "Next capture · Standard"u8);
        DrawSharingHelp();
        if (sanitize)
            DrawSanitizedDisclosure();

        if (this.requestedCapture is { } request)
        {
            if (request.Destination is { } path)
                ImGui.TextWrapped($"Requested automatic export · {ExportMode(request.Sanitize)} · {path}");
            else
                ImGui.TextDisabled($"Requested capture · {ExportMode(request.Sanitize)}");
        }

        if (automatic is not null)
        {
            var state = automatic.Error is not null ? "failed"
                      : automatic.IsCompleted ? "saved"
                      : this.controller.IsExportingCapture ? "writing" : "armed";
            ImGui.TextWrapped($"Capture #{automatic.CaptureId} · Automatic export {state} · {ExportMode(automatic.Sanitize)} · {automatic.Path}");
            if (automatic.Error is { } failure)
            {
                ImGui.TextWrapped(failure);
                if (capture?.Identity == automatic.CaptureId && this.controller.ExportedCapturePath is null)
                    ImGui.TextWrapped("Use Export frozen capture below to retry with a new path."u8);
            }
        }

        if (this.view == MonitorView.Charts && this.controller.IsCancelingComparison)
            ImGui.TextWrapped("Waiting for the canceled analysis to finish before starting or exporting a capture."u8);

        if (this.controller.IsStartingCapture)
            ImGui.TextDisabled("Preparing capture storage…"u8);
        else if (status is { } active)
            this.DrawActiveCaptureControls(active);
        else
            this.DrawCaptureStartControls();

        if (this.controller.CaptureError is { } error)
            ImGui.TextWrapped(error);

        if (capture is not null)
            this.DrawFrozenCaptureControls(capture);

        return capture;
    }

    private void DrawCaptureStartControls()
    {
        var unavailable = !this.controller.IsEnabled || this.controller.IsChangingCollection ||
                          this.controller.IsExportingCapture || this.controller.IsComparingCaptures;
        using var disabled = ImRaii.Disabled(unavailable);
        ImGui.SetNextItemWidth(8 * ImGui.GetFontSize());
        ImGui.SliderInt("Lead-in"u8, ref this.captureLeadInSeconds, 0, 60, "%d s"u8, ImGuiSliderFlags.AlwaysClamp);
        ImGui.SetNextItemWidth(8 * ImGui.GetFontSize());
        ImGui.SliderInt("Timed duration"u8, ref this.captureDurationSeconds, 1, 300, "%d s"u8, ImGuiSliderFlags.AlwaysClamp);
        ImGui.SetNextItemWidth(8 * ImGui.GetFontSize());
        ImGui.SliderInt("Expected callback cycles/s"u8, ref this.captureExpectedCyclesPerSecond,
                        FrameTimingCaptureLimits.MinimumPlanningCyclesPerSecond, FrameTimingCaptureLimits.MaximumPlanningCyclesPerSecond,
                        "%d"u8, ImGuiSliderFlags.AlwaysClamp);
        var timedDuration = TimeSpan.FromSeconds(this.captureDurationSeconds);
        var expectedCycles = this.captureExpectedCyclesPerSecond;
        var manualCapacity = this.controller.GetCaptureCapacity(null);
        var timedCapacity = this.controller.GetCaptureCapacity(timedDuration, expectedCycles);
        var estimatedRecordsPerSecond = (double)expectedCycles * FrameTimingCaptureLimits.PlanningRecordsPerCycle;
        ImGui.TextWrapped($"Manual capacity: {manualCapacity:N0} records (~{manualCapacity / estimatedRecordsPerSecond:F1} s at {expectedCycles} cycles/s).");
        ImGui.TextWrapped($"Timed capacity: {timedCapacity:N0} records (~{timedCapacity / estimatedRecordsPerSecond:F1} s at {expectedCycles} cycles/s).");
        ImGui.TextWrapped($"Estimates allow {FrameTimingCaptureLimits.PlanningRecordsPerCycle} records per cycle for game drawing and ReShade event observation. Extra work can shorten either run.");
        this.DrawContributorSelection();
        ImGui.InputText("Run workload / warmup"u8, ref this.captureWorkload, MaximumNotesLength);
        ImGui.InputText("Run machine / graphics"u8, ref this.captureMachine, MaximumNotesLength);
        ImGui.Checkbox("Automatically export the next timed capture"u8, ref this.automaticExport);
        string? automaticPath = null;
        if (this.automaticExport)
        {
            var sanitize = this.controller.SanitizeCaptures;
            var destination = sanitize
                                  ? this.sanitizedAutomatic ??= this.NewSanitizedDestination()
                                  : this.standardAutomatic ??= this.NewStandardAutomaticDestination();
            destination.Draw("Automatic export path"u8, sanitize);
            automaticPath = destination.Resolved;
            ImGui.TextWrapped(sanitize
                                  ? "The timed run saves a sanitized copy without notes, even if stopped early. Local notes remain visible."u8
                                  : "The timed run saves the notes above without post-run confirmation, even if stopped early."u8);
        }

        var startManual = ImGui.Button("Start manual capture"u8);
        ImGui.SameLine();
        bool startTimed;
        using (ImRaii.Disabled(this.automaticExport && automaticPath is null))
            startTimed = ImGui.Button("Start timed capture"u8);
        if (startManual || startTimed)
        {
            this.requestedCapture = (this.controller.SanitizeCaptures, startTimed ? automaticPath : null);
            this.controller.StartCapture(
                TimeSpan.FromSeconds(this.captureLeadInSeconds),
                startTimed ? timedDuration : null,
                this.targetRate,
                new(this.captureWorkload, this.captureMachine, false),
                expectedCycles,
                startTimed ? automaticPath : null,
                this.captureDetails,
                this.captureGpuTiming);
        }

        ImGui.TextWrapped("Both modes use the lead-in. For a closed-window benchmark, use timed capture, close this window, and hide the Debug menu (/xldev) before the lead-in ends. Reopen with /xlframetimes after the deadline."u8);
    }

    private void DrawActiveCaptureControls(FrameTimingCaptureStatus status)
    {
        ImGui.TextUnformatted($"Capture #{status.CaptureId} · {ExportMode(status.Sanitize)}");
        if (status.CutoffTick is not null)
        {
            ImGui.TextDisabled("Finalizing capture…"u8);
            return;
        }

        var now = this.controller.CaptureNow;
        if (now < status.StartTick)
        {
            ImGui.TextUnformatted($"Capture starts in {(status.StartTick - now) / (double)Stopwatch.Frequency:F1} s.");
            if (ImGui.Button("Stop before recording"u8))
                this.controller.StopCapture();

            return;
        }

        if (status.DeadlineTick is { } deadline)
            ImGui.TextUnformatted($"Timed capture · {Math.Max(0, deadline - now) / (double)Stopwatch.Frequency:F1} s remaining");
        else
            ImGui.TextUnformatted($"Manual capture · {(now - status.StartTick) / (double)Stopwatch.Frequency:F1} s elapsed");

        if (ImGui.Button("Stop capture"u8))
            this.controller.StopCapture();
    }

    private void PrepareFrozenCaptureControls(FrameTimingFrozenCapture capture)
    {
        this.slowCallbackCopyFailed = false;
        var notes = capture.Options.Notes;
        this.exportWorkload = notes.Workload;
        this.exportMachine = notes.Machine;
        this.confirmClosedControls = notes.ConfirmClosedControls;
        this.standardExport = null;
        this.sanitizedExport = null;
    }

    private FrameTimingCaptureNotes GetExportNotes()
    {
        if (this.exportNotes is { } notes && notes.Workload == this.exportWorkload &&
            notes.Machine == this.exportMachine && notes.ConfirmClosedControls == this.confirmClosedControls)
            return notes;

        return this.exportNotes = new(this.exportWorkload, this.exportMachine, this.confirmClosedControls);
    }

    private void DrawFrozenCaptureControls(FrameTimingFrozenCapture capture)
    {
        ImGui.Separator();
        var summary = capture.Summary;
        var duration = (summary.CutoffTick - summary.RetainedFromTick) / (double)summary.ClockFrequency;
        var requested = capture.Options.Duration is { } timed ? $"{timed.TotalSeconds:F1} s requested" : "Manual duration";
        ImGui.TextUnformatted($"Frozen capture #{capture.Identity} · {CaptureStopLabel(capture.StopReason)} · {duration:F2} s recorded · {requested}");
        if (summary.CutoffTick == summary.RetainedFromTick)
            ImGui.TextWrapped("The capture ended before there was a measured range."u8);
        ImGui.TextWrapped($"Lead-in {capture.Options.LeadIn.TotalSeconds:F1} s · Captured target {capture.Options.Settings.TargetRate:G} fps · " +
                          $"Dropped {summary.DroppedRecords:N0} · Unread {summary.UnreadRecords:N0} · " +
                          (summary.CoverageComplete ? "Complete coverage" : "Incomplete coverage"));
        var qualification = capture.Qualification;
        ImGui.TextWrapped($"Closed-window qualification: {qualification.Status}. {qualification.Reason}");
        if (qualification.VerifiedSnapshotId is { } snapshotId && qualification.PublicationTick is { } tick)
        {
            var relativePublication = (tick - summary.RetainedFromTick) / (double)summary.ClockFrequency;
            ImGui.TextUnformatted($"Verified snapshot #{snapshotId} published at {relativePublication:F2} s relative to capture start.");
        }

        DrawRecovery("Frozen capture", capture.Recovery);
        DrawContributors("Frozen capture", capture.DetailView, capture.Gpu);
        if (this.view == MonitorView.Charts)
            this.DrawSlowCallbacks(capture);

        if (ImGui.Checkbox("Show frozen capture in charts"u8, ref this.showFrozenCapture))
            this.ClearSelection();

        using (ImRaii.Disabled(this.controller.IsExportingCapture))
        {
            if (capture.Options.Sanitize)
                ImGui.TextWrapped("All exports of this capture are sanitized. The local original and edited notes stay visible here and in Compare."u8);

            ImGui.InputText("Export workload / warmup"u8, ref this.exportWorkload, MaximumNotesLength);
            ImGui.InputText("Export machine / graphics"u8, ref this.exportMachine, MaximumNotesLength);
            if (capture.Options.Duration is not null)
            {
                ImGui.Checkbox("Confirm closed-window run"u8, ref this.confirmClosedControls);
                ImGui.TextWrapped("Confirm only if the monitor, its dialogs, and the Debug menu stayed hidden throughout the timed capture."u8);
            }

            this.DrawExportControls(capture);
        }
    }

    private FrameTimingPhaseView? DrawPhaseSelector(FrameTimingRange range)
    {
        var key = this.phaseSelection ?? (Source: FrameTimingSource.KernelPresent, Span: FrameTimingSpan.Step, Role: FrameTimingRole.Unknown);
        FrameTimingPhaseView? selected = null;
        foreach (var phase in range.Phases)
        {
            if ((phase.Source, phase.Span, phase.Role) == key)
            {
                selected = phase;
                break;
            }
        }

        // Keep explicit phase selections across ranges, including ranges without that phase.
        if (selected is null && this.phaseSelection is null && !range.Phases.IsEmpty)
            selected = range.Phases[0];

        var preview = selected is { } available
            ? $"{SpanLabel(available.Span)} / {PhaseSource(available.Source, available.Role)}"
            : $"{SpanLabel(key.Span)} / {PhaseSource(key.Source, key.Role)} (unavailable)";
        var label = "Plotted phase"u8;
        var width = ImGui.GetContentRegionAvail().X;
        var labelWidth = ImGui.CalcTextSize(label).X + ImGui.GetStyle().ItemInnerSpacing.X;
        var comboWidth = Math.Clamp(width - labelWidth, ImGui.GetFrameHeight(), 27 * ImGui.GetFontSize());
        ImGui.SetNextItemWidth(comboWidth);
        using (var combo = ImRaii.Combo(label, preview))
        {
            if (!combo)
            {
                DrawPhaseTooltip(preview, selected?.Source ?? key.Source, selected?.Span ?? key.Span);
            }
            else
            {
                foreach (var phase in range.Phases)
                {
                    var option = $"{SpanLabel(phase.Span)} / {PhaseSource(phase.Source, phase.Role)}";
                    if (ImGui.Selectable(option, phase == selected))
                    {
                        this.phaseSelection = (phase.Source, phase.Span, phase.Role);
                        selected = phase;
                    }

                    DrawPhaseTooltip(option, phase.Source, phase.Span);
                }
            }
        }

        // In very narrow windows keep the charts accessible and leave the explanation in the tooltip.
        if (width >= 20 * ImGui.GetFontSize())
        {
            var description = selected is null
                                  ? "No complete sample in this range. Try a longer history or another phase."u8
                                  : PhaseDescription(selected.Span);
            if (comboWidth + labelWidth + ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize(description).X <= width)
                ImGui.SameLine();
            ImGui.TextWrapped(description);
        }

        return selected;
    }

    private unsafe void DrawCadencePlot(FrameTimingPlotReadout readout)
    {
        var title = "Callback cadence"u8;
        var range = readout.Range;
        var budget = range.BudgetMilliseconds;
        var budgetLabel = "Frame budget"u8;
        var style = ImPlot.GetStyle();
        var plotSize = new Vector2(-1, 15 * ImGui.GetFontSize());
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var plotWidth = Math.Min(availableWidth, ImGuiP.CalcItemSize(plotSize, 0, 0).X);
        var legendIconWidth = ImGui.GetTextLineHeight();
        // Allow one pixel for ImPlot to round the centered legend's position.
        var legendPadding = (2 * style.LegendInnerPadding.X) + 1;
        var widestEntry = legendIconWidth + ImGui.CalcTextSize(budgetLabel).X;
        var horizontalLegendWidth = legendPadding + widestEntry;
        foreach (var cadence in range.Cadence)
        {
            if (cadence.Samples.Hitches.IsEmpty)
                continue;

            var entryWidth = legendIconWidth + ImGui.CalcTextSize(SourceLabel(cadence.Source)).X;
            widestEntry = Math.Max(widestEntry, entryWidth);
            horizontalLegendWidth += style.LegendSpacing.X + entryWidth;
        }

        var useSeriesMenu = legendPadding + widestEntry > plotWidth;
        if (useSeriesMenu)
            DrawCadenceSeriesMenu(title, budgetLabel, range, availableWidth);

        using var plot = ImRaii.Plot(title, plotSize, PlotFlags | (useSeriesMenu ? ImPlotFlags.NoLegend : ImPlotFlags.None));
        if (!plot)
            return;

        ref var items = ref ImPlot.GetCurrentPlot().Items;
        var maxMilliseconds = IsPlotItemVisible(ref items, budgetLabel) ? budget : 0;
        foreach (var cadence in range.Cadence)
        {
            if (cadence.Samples.Statistics.Max is { } seriesMax && IsPlotItemVisible(ref items, SourceLabel(cadence.Source)))
                maxMilliseconds = Math.Max(maxMilliseconds, seriesMax);
        }

        SetupPlot(readout.DurationSeconds, maxMilliseconds, compact: !useSeriesMenu && horizontalLegendWidth > plotWidth);
        if (!useSeriesMenu)
        {
            var legendFlags = ImPlotLegendFlags.Outside;
            if (horizontalLegendWidth <= plotWidth)
                legendFlags |= ImPlotLegendFlags.Horizontal;
            ImPlot.SetupLegend(ImPlotLocation.North, legendFlags);
        }

        this.cadenceBuckets = GetPlotBucketCount(ImPlot.GetPlotSize().X);
        var clicked = ImPlot.IsPlotHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        var mouse = clicked ? ImGui.GetMousePos() : default;
        var distance = 81f;
        (FrameTimingPlotSeries Series, int Index)? found = null;
        foreach (var cadence in range.Cadence)
        {
            if (cadence.Samples.Hitches.IsEmpty)
                continue;

            var display = readout.GetDisplay(cadence.Samples);
            var label = SourceLabel(cadence.Source);
            PlotPoints(label, display);
            if (!clicked || !ImPlot.GetItem(label).Show)
                continue;

            var index = FindPoint(display, mouse, ref distance);
            if (index >= 0)
                found = (cadence.Samples, index);
        }

        ImPlot.SetNextLineStyle(new Vector4(0.94f, 0.75f, 0.37f, 1), 1.5f);
        ImPlot.PlotInfLines(budgetLabel, &budget, 1, ImPlotInfLinesFlags.Horizontal);
        this.DrawSelectedMarker(range);

        if (found is { } selected)
        {
            this.Select(
                range,
                selected.Series.Hitches[selected.Index],
                "Cadence interval",
                selected.Series.Milliseconds[selected.Index],
                selected.Series.Hitches[selected.Index].EndTick);
        }
    }

    private void DrawMetricPlot(
        ReadOnlySpan<byte> title,
        FrameTimingPlotReadout readout,
        FrameTimingPlotSeries? samples,
        string seriesLabel,
        ReadOnlySpan<byte> emptyMessage,
        ref int bucketCount,
        bool labelSelectionBySpan = false,
        bool scaleToPlottedValues = false)
    {
        using var plot = ImRaii.Plot(title, new Vector2(-1, 8 * ImGui.GetFontSize()), PlotFlags | ImPlotFlags.NoLegend);
        if (!plot)
            return;

        var range = readout.Range;
        var display = samples is { Hitches.IsEmpty: false } ? readout.GetDisplay(samples) : default;
        var maxMilliseconds = samples?.Statistics.Max ?? 0;
        if (scaleToPlottedValues)
        {
            // An age can contribute to the distribution even when its sample lies outside the chart.
            maxMilliseconds = 0;
            foreach (var milliseconds in display.Milliseconds.Span)
                maxMilliseconds = Math.Max(maxMilliseconds, milliseconds);
        }

        SetupPlot(readout.DurationSeconds, maxMilliseconds, compact: true);
        bucketCount = GetPlotBucketCount(ImPlot.GetPlotSize().X);
        if (samples is not { Hitches.IsEmpty: false } series)
        {
            ImPlot.PlotText(emptyMessage, range.DurationSeconds / 2, 0.05);
            this.DrawSelectedMarker(range);
            return;
        }

        PlotPoints(seriesLabel, display);
        this.DrawSelectedMarker(range);

        if (ImPlot.IsPlotHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            var distance = 81f;
            var index = FindPoint(display, ImGui.GetMousePos(), ref distance);
            if (index >= 0)
            {
                var hitch = series.Hitches[index];
                var selectionLabel = labelSelectionBySpan ? SpanLabel(hitch.Span) : seriesLabel;
                var plotTick = series.SampleTicks.IsEmpty ? hitch.StartTick : series.SampleTicks[index];
                this.Select(range, hitch, selectionLabel, series.Milliseconds[index], plotTick);
            }
        }
    }

    private unsafe void DrawSelectedMarker(FrameTimingRange range)
    {
        if (this.selection is not { } selected || selected.PlotTick < range.StartTick || selected.PlotTick >= range.EndTick)
            return;

        var seconds = (selected.PlotTick - range.StartTick) / (double)range.Summary.ClockFrequency;
        ImPlot.SetNextLineStyle(new Vector4(0.95f, 0.95f, 0.95f, 0.8f));
        ImPlot.PlotInfLines("##Selected time"u8, &seconds, 1);
    }

    private void Select(FrameTimingRange range, FrameTimingHitch hitch, string metric, double milliseconds, long plotTick)
    {
        this.selection = new(range.Summary.SessionId, range.Summary.StartedTick, range.Summary.ClockFrequency, hitch, metric, milliseconds, plotTick);
        this.controller.RequestHitch(range, hitch);
    }

    private void ClearSelection()
    {
        this.selection = null;
        this.controller.ClearHitch();
    }

    private void DrawHitchDetails(bool showingFrozenCapture)
    {
        if (this.selection is not { } selected)
        {
            ImGui.TextDisabled("Click a chart point to inspect nearby measured spans."u8);
            return;
        }

        var offsetSeconds = (selected.PlotTick - selected.SessionStartTick) / (double)selected.ClockFrequency;
        var origin = showingFrozenCapture ? "capture start" : "session start";
        var source = selected.Hitch.Span == FrameTimingSpan.None
                         ? SourceLabel(selected.Hitch.Source)
                         : PhaseSource(selected.Hitch.Source, selected.Hitch.Role);
        ImU8String heading = $"{selected.Metric} {selected.Milliseconds:F3} ms · {source} · {offsetSeconds:F3} s from {origin}";
        var clearLabel = "Clear selection"u8;
        var style = ImGui.GetStyle();
        var clearButtonWidth = ImGui.CalcTextSize(clearLabel).X + (2 * style.FramePadding.X);
        var rowWidth = ImGui.CalcTextSize(heading.Span).X + style.ItemSpacing.X + clearButtonWidth;
        if (rowWidth <= ImGui.GetContentRegionAvail().X)
        {
            ImGui.TextUnformatted(heading);
            ImGui.SameLine();
        }
        else
        {
            ImGui.TextWrapped(heading);
        }

        if (ImGui.SmallButton(clearLabel))
        {
            this.ClearSelection();
            return;
        }

        if (this.controller.HitchDetail is not { } detail ||
            detail.SessionId != selected.SessionId ||
            detail.Hitch != selected.Hitch)
        {
            if (this.controller.HitchError is { } error)
                ImGui.TextDisabled(error);
            else if (this.controller.IsReadingHitch)
                ImGui.TextDisabled("Reading nearby measured spans…"u8);
            else
                ImGui.TextDisabled("Hitch details unavailable."u8);
            return;
        }

        if (detail.Records.IsEmpty)
        {
            ImGui.TextDisabled("No completed spans observed near the selection."u8);
            return;
        }

        if (detail.Records.Length == FrameTimingRange.MaxHitchRecords)
            ImGui.TextDisabled($"Showing up to {FrameTimingRange.MaxHitchRecords} nearby spans.");

        ImGui.TextDisabled("Offsets are relative to the selected point. Elapsed times are inclusive."u8);
        using var table = ImRaii.Table(
            "Selected span details"u8,
            9,
            TableFlags | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new Vector2(0, Math.Min(9, detail.Records.Length + 1) * ImGui.GetTextLineHeightWithSpacing()),
            Math.Max(ImGui.GetContentRegionAvail().X, 119 * ImGui.GetFontSize()));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Boundary"u8);
        ImGui.TableSetupColumn("Source / role at entry"u8, ImGuiTableColumnFlags.WidthFixed, 24 * ImGui.GetFontSize());
        ImGui.TableSetupColumn("Start offset (ms)"u8);
        ImGui.TableSetupColumn("Elapsed (ms)"u8);
        ImGui.TableSetupColumn("Managed thread"u8);
        ImGui.TableSetupColumn("Outcome"u8);
        ImGui.TableSetupColumn("Target"u8);
        ImGui.TableSetupColumn("Snapshot"u8);
        ImGui.TableSetupColumn("Native status"u8);
        ImGui.TableHeadersRow();
        var tickMilliseconds = 1000d / selected.ClockFrequency;
        ImGuiClip.ClippedDraw(detail.Records, record =>
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(record.Kind == FrameTimingRecordKind.Publication ? "Main snapshot publication" : SpanLabel(record.Span));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(record.Span == FrameTimingSpan.CaptureReplayEntry
                                      ? OperationSource(record.Source, record.Span) : PhaseSource(record.Source, record.Role));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{(record.StartTick - selected.PlotTick) * tickMilliseconds:F3}");
            ImGui.TableNextColumn();
            if (record.Kind == FrameTimingRecordKind.Elapsed)
                ImGui.TextUnformatted($"{(record.EndTick - record.StartTick) * tickMilliseconds:F3}");
            else
                ImGui.TextDisabled("—"u8);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{record.ThreadId}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(OutcomeLabel(record.Outcome));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(record.Target.ToString());
            ImGui.TableNextColumn();
            if (record.SnapshotId is { } snapshotId)
                ImGui.TextUnformatted($"{snapshotId}");
            else if (record.Span == FrameTimingSpan.MainReplay)
                ImGui.TextDisabled("Unknown"u8);
            else
                ImGui.TextDisabled("—"u8);
            ImGui.TableNextColumn();
            if (record.NativeStatus is { } status)
                ImGui.TextUnformatted($"0x{status:X8}");
            else
                ImGui.TextDisabled("—"u8);
        }, -1f);
    }

    private readonly record struct SelectedPoint(
        long SessionId,
        long SessionStartTick,
        long ClockFrequency,
        FrameTimingHitch Hitch,
        string Metric,
        double Milliseconds,
        long PlotTick);

    private readonly record struct ComparisonRow(string Label, string Baseline = "", string Candidate = "", string Delta = "");

    private sealed record FormattedPhases(
        ImmutableArray<FrameTimingComparisonPhaseRow> Phases, NumberFormatInfo Format, List<ComparisonRow> Rows);

    private sealed record FormattedInspection(FrameTimingCaptureProjection Capture, NumberFormatInfo Format, List<string?[]> Rows);
}
