using System;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Logging.Internal;
using Dalamud.Utility.Timing;

namespace Dalamud.Interface.Internal;

/// <summary>
/// Controls frame timing collection and publishes immutable readouts for the monitor.
/// </summary>
/// <remarks>
/// Collection startup, range analysis, hitch analysis, file export, and file comparison run in background jobs.
/// The window serializes calls, and the controller publishes completed results during drawing.
/// </remarks>
internal sealed class FrameTimingMonitorController
{
    private static readonly ModuleLog Log = ModuleLog.Create<FrameTimingMonitorController>();
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(500);

    private readonly DalamudConfiguration configuration;
    private readonly FrameTimingRecorder recorder;
    private readonly Func<FrameTimingSource> getOverlaySource;
    private readonly TimeProvider timeProvider;
    private readonly TaskScheduler hitchScheduler;
    private readonly Func<string, CancellationToken, FrameTimingCaptureProjection> readComparisonCapture;
    private readonly Func<string, CancellationToken, FrameTimingCaptureProjection> readInspectionCapture;
    private readonly Action<string, byte[], string, CancellationToken> convertCapture;
    // Worker-only. Arming and activity transitions share one order without taking this lock during drawing.
    private readonly Lock analysisTransitions = new();

    private Task<string?>? enableJob;
    private Task<string?>? captureStartJob;
    private Task<ExportResult>? captureExportJob;
    private long? supersededAutomaticCapture;
    private Task<ComparisonCompletion>? comparisonJob;
    private CancellationTokenSource? comparisonCancellation;
    private ComparisonInputs comparisonInputs = new(string.Empty, string.Empty, null, null);
    private bool comparisonShutdown;
    private Task? readoutJob;
    private ReadoutRequest? readoutRequest;
    private Task<HitchResult?>? hitchJob;
    private HitchRequest? requestedHitch;
    private int analysisJobs;
    private string? captureStartError;
    private string? hitchError;
    private int hitchGeneration;
    private long? lastReadoutTick;
    private ViewSettings? requestedSettings;
    private ViewSettings? publishedSettings;
    private FrameTimingPlotReadout? publishedReadout;

    /// <summary>Initializes a new instance of the <see cref="FrameTimingMonitorController"/> class.</summary>
    /// <param name="configuration">The configuration that stores the startup preference.</param>
    /// <param name="recorder">The timing recorder controlled by the window.</param>
    /// <param name="getOverlaySource">Reads the installed overlay callback source.</param>
    /// <param name="timeProvider">The clock used to limit the readout refresh rate.</param>
    /// <param name="hitchScheduler">The scheduler used for hitch analysis.</param>
    /// <param name="readComparisonCapture">Reads and projects one saved capture on the comparison worker.</param>
    /// <param name="convertCapture">Revalidates and exports the inspected file on the same worker slot.</param>
    internal FrameTimingMonitorController(
        DalamudConfiguration configuration,
        FrameTimingRecorder recorder,
        Func<FrameTimingSource> getOverlaySource,
        TimeProvider? timeProvider = null,
        TaskScheduler? hitchScheduler = null,
        Func<string, CancellationToken, FrameTimingCaptureProjection>? readComparisonCapture = null,
        Action<string, byte[], string, CancellationToken>? convertCapture = null)
    {
        this.configuration = configuration;
        this.recorder = recorder;
        this.getOverlaySource = getOverlaySource;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.hitchScheduler = hitchScheduler ?? TaskScheduler.Default;
        this.readComparisonCapture = readComparisonCapture ?? FrameTimingCaptureComparison.Read;
        this.readInspectionCapture = readComparisonCapture ?? FrameTimingCaptureComparison.Inspect;
        this.convertCapture = convertCapture ?? ((source, digest, destination, token) =>
            FrameTimingCaptureFile.ConvertToSanitized(source, digest, destination, token, recorder.CaptureReviewShutdown));

        if (configuration.EnableFrameTimingOnStartup && !this.recorder.IsEnabled)
            this.CollectionError = "Frame timing collection could not start during launch.";
    }

    /// <summary>Gets a value indicating whether collection is active.</summary>
    internal bool IsEnabled => this.recorder.IsEnabled;

    /// <summary>Gets a value indicating whether the window has yet to process a collection start result.</summary>
    internal bool IsChangingCollection => this.enableJob is not null;

    /// <summary>Gets or sets a value indicating whether collection should begin at next launch.</summary>
    internal bool EnableOnStartup
    {
        get => this.configuration.EnableFrameTimingOnStartup;
        set
        {
            if (this.configuration.EnableFrameTimingOnStartup == value)
                return;

            this.configuration.EnableFrameTimingOnStartup = value;
            this.configuration.QueueSave();
        }
    }

    /// <summary>Gets or sets a value indicating whether the next capture must be sanitized on export.</summary>
    internal bool SanitizeCaptures
    {
        get => this.configuration.SanitizeFrameTimingCaptures;
        set
        {
            if (this.configuration.SanitizeFrameTimingCaptures == value)
                return;

            this.configuration.SanitizeFrameTimingCaptures = value;
            this.configuration.QueueSave();
        }
    }

    /// <summary>Gets the active overlay callback, if one has been installed.</summary>
    internal FrameTimingSource? ActiveOverlaySource
    {
        get
        {
            var source = this.getOverlaySource();
            return source == FrameTimingSource.None ? null : source;
        }
    }

    /// <summary>Gets the most recent collection control failure.</summary>
    internal string? CollectionError { get; private set; }

    /// <summary>Gets the capture being armed, recorded, or finalized.</summary>
    internal FrameTimingCaptureStatus? CaptureStatus => this.recorder.CaptureStatus;

    /// <summary>Gets the most recent immutable capture still in the recorder's slot.</summary>
    internal FrameTimingFrozenCapture? FrozenCapture => this.recorder.FrozenCapture;

    /// <summary>Gets the capture clock's current monotonic timestamp.</summary>
    internal long CaptureNow => this.recorder.CaptureNow;

    /// <summary>Gets a value indicating whether a capture start request is pending.</summary>
    internal bool IsStartingCapture => this.captureStartJob is not null;

    /// <summary>Gets a value indicating whether a manual request or the recorder's export lease is pending.</summary>
    internal bool IsExportingCapture => this.captureExportJob is not null || this.recorder.IsExportingCapture;

    /// <summary>Gets the destination and outcome bound to the accepted timed capture, even after collection stops.</summary>
    internal FrameTimingAutomaticExport? AutomaticExport =>
        this.recorder.AutomaticExport is { } export && export.CaptureId != this.supersededAutomaticCapture ? export : null;

    /// <summary>Gets a value indicating whether capture arming, measurement, finalization, or export occupies the capture workflow.</summary>
    internal bool HasCaptureWork => this.IsStartingCapture || this.CaptureStatus is not null || this.IsExportingCapture;

    /// <summary>Gets the most recent capture start or finalization failure.</summary>
    internal string? CaptureError => this.captureStartError ?? this.recorder.CaptureError;

    /// <summary>Gets the most recent manual export failure.</summary>
    internal string? CaptureExportError { get; private set; }

    /// <summary>Gets the destination of the most recent successful manual export.</summary>
    internal string? ExportedCapturePath { get; private set; }

    /// <summary>Gets the selected destination of the current manual export request.</summary>
    internal string? ExportDestination { get; private set; }

    /// <summary>Gets a value indicating whether the manual export request requires sanitization.</summary>
    internal bool ExportSanitized { get; private set; }

    /// <summary>Gets a value indicating whether the comparison slot is occupied.</summary>
    internal bool IsComparingCaptures => this.comparisonJob is not null;

    /// <summary>Gets a value indicating whether an invalidated comparison worker still occupies the slot.</summary>
    internal bool IsCancelingComparison => this.IsComparingCaptures && this.comparisonCancellation is null;

    /// <summary>Gets a value indicating whether the current inputs are ready and the comparison can start.</summary>
    internal bool CanStartComparison =>
        this.CanBeginCaptureWork &&
        (this.comparisonInputs.BaselinePath is null || !string.IsNullOrWhiteSpace(this.comparisonInputs.BaselinePath)) &&
        (this.comparisonInputs.FrozenCandidateIdentity is not null || !string.IsNullOrWhiteSpace(this.comparisonInputs.CandidatePath));

    /// <summary>Gets the compact result for the current comparison request, if available.</summary>
    internal FrameTimingCaptureComparisonResult? Comparison { get; private set; }

    /// <summary>Gets the compact result of inspecting a single saved capture, if available.</summary>
    internal FrameTimingCaptureProjection? Inspection { get; private set; }

    /// <summary>Gets a value indicating whether a fully validated inspection can be converted now.</summary>
    internal bool CanConvertInspection =>
        this.CanStartComparison && this.comparisonInputs.BaselinePath is null &&
        this.Inspection is { ConversionUnavailableReason: null, InspectedPath: not null, Digest: not null } &&
        this.readoutJob is not { IsCompleted: false } && this.hitchJob is not { IsCompleted: false };

    /// <summary>Gets a value indicating whether conversion still owns the comparison slot, including during cancellation.</summary>
    internal bool IsConvertingInspection { get; private set; }

    /// <summary>Gets the requested destination for the inspected capture's sanitized copy.</summary>
    internal string? ConversionDestination { get; private set; }

    /// <summary>Gets the destination of a successfully published conversion for the current inspection.</summary>
    internal string? ConvertedCapturePath { get; private set; }

    /// <summary>Gets the failure for the current conversion request.</summary>
    internal string? ConversionError { get; private set; }

    /// <summary>Gets the load error for the current comparison request, if any.</summary>
    internal string? ComparisonError { get; private set; }

    /// <summary>Gets the read failure for the requested settings, if any.</summary>
    internal string? ReadoutError { get; private set; }

    /// <summary>Gets a value indicating whether a successful read found no timing session.</summary>
    internal bool HasConfirmedNoSession =>
        !this.IsChangingCollection && this.SettingsMatch && this.publishedReadout is null;

    /// <summary>Gets the error for the selected hitch, if reading it failed.</summary>
    internal string? HitchError => this.hitchError;

    /// <summary>Gets a value indicating whether a selected hitch is being read.</summary>
    internal bool IsReadingHitch => this.requestedHitch is not null || this.hitchJob is not null;

    /// <summary>Gets the immutable analysis for the requested settings.</summary>
    internal FrameTimingRange? Readout => this.PlotReadout?.Range;

    /// <summary>Gets the published range and geometry when they match the requested settings.</summary>
    internal FrameTimingPlotReadout? PlotReadout => this.SettingsMatch ? this.publishedReadout : null;

    /// <summary>Gets the latest published live-history summary while examining live history.</summary>
    internal FrameTimingSummary? LatestSummary => this.requestedSettings?.Capture is null ? this.publishedReadout?.Range.Summary : null;

    /// <summary>Gets the span details published for the current selection.</summary>
    internal FrameTimingHitchDetail? HitchDetail { get; private set; }

    private bool CanBeginCaptureWork =>
        !this.comparisonShutdown && !this.recorder.IsCaptureReviewClosed && !this.IsComparingCaptures && !this.HasCaptureWork;

    private bool SettingsMatch => this.publishedSettings is not null && this.publishedSettings == this.requestedSettings;

    /// <summary>Returns the record capacity for a prospective capture.</summary>
    /// <param name="duration">The requested measured duration, or null for manual capture.</param>
    /// <param name="expectedCyclesPerSecond">The callback rate used to plan timed storage.</param>
    /// <returns>The number of available record slots.</returns>
    internal int GetCaptureCapacity(TimeSpan? duration, int expectedCyclesPerSecond = FrameTimingCaptureLimits.DefaultPlanningCyclesPerSecond) =>
        this.recorder.GetCaptureCapacity(duration, expectedCyclesPerSecond);

    /// <summary>Starts collection in the background or stops admitting new probes immediately.</summary>
    /// <param name="enabled">Whether to collect timing records.</param>
    internal void SetEnabled(bool enabled)
    {
        if (this.IsChangingCollection || this.IsEnabled == enabled)
            return;

        this.CollectionError = null;
        if (!enabled)
        {
            this.recorder.SetEnabled(false);
            if (this.requestedSettings?.Capture is null)
                this.InvalidateReadout();

            return;
        }

        this.enableJob = Task.Run(() =>
        {
            try
            {
                return this.recorder.SetEnabled(true) ? null : "Collection could not start. Timing storage may still be in use.";
            }
            catch (Exception ex)
            {
                return ReportFailure("Capture: collection setup failed.", ex);
            }
        });
    }

    /// <summary>Posts a request to prepare and start a capture outside the rendering path.</summary>
    /// <param name="leadIn">The time allowed for closing the controls before measurement.</param>
    /// <param name="duration">The requested measurement length, or null for a manual capture.</param>
    /// <param name="targetRate">The target cadence used for this capture's analysis.</param>
    /// <param name="notes">The operator's notes for the run.</param>
    /// <param name="expectedCyclesPerSecond">The callback rate used to plan timed storage, independent of the analysis target.</param>
    /// <param name="automaticExportPath">Optional destination to validate and bind to this timed run before arming.</param>
    /// <param name="details">Contributor groups to record during this capture only.</param>
    /// <param name="gpuTiming">Whether to sample D3D11 command ranges in this capture.</param>
    internal void StartCapture(
        TimeSpan leadIn, TimeSpan? duration, double targetRate, FrameTimingCaptureNotes notes,
        int expectedCyclesPerSecond = FrameTimingCaptureLimits.DefaultPlanningCyclesPerSecond, string? automaticExportPath = null,
        DetailGroup details = DetailGroup.None, bool gpuTiming = false)
    {
        if (!this.CanBeginCaptureWork)
            return;

        this.BeginExportRequest();
        this.captureStartError = null;
        var sanitize = this.SanitizeCaptures;
        this.captureStartJob = Task.Run(() =>
        {
            try
            {
                var settings = FrameTimingCaptureSettings.FromRuntime(targetRate, this.getOverlaySource());
                var options = new FrameTimingCaptureOptions(leadIn, duration, settings, notes)
                {
                    Details = details,
                    GpuTiming = gpuTiming,
                    Sanitize = sanitize,
                };
                if (!this.recorder.TryPrepareCapture(options, automaticExportPath, out var prepared, out var error))
                    return error ?? "Capture could not start.";

                using var guard = this.analysisTransitions.EnterScope();
                if (!this.recorder.TryArmCapture(prepared, out error, this.analysisJobs > 0, expectedCyclesPerSecond))
                    return error ?? "Capture could not start.";

                return null;
            }
            catch (Exception ex)
            {
                return ReportFailure("Capture: setup failed.", ex);
            }
        });
    }

    /// <summary>Requests the capture cutoff now and leaves finalization to the recorder's worker.</summary>
    internal void StopCapture() => this.recorder.StopCapture();

    /// <summary>Posts a bounded file export of the selected capture.</summary>
    /// <param name="capture">The capture displayed when the operator requested export.</param>
    /// <param name="destinationPath">The destination for the new capture file.</param>
    /// <param name="notes">The operator's notes and post-run confirmation.</param>
    /// <param name="sanitize">Whether to request a sanitized copy even for a standard capture.</param>
    internal void ExportCapture(FrameTimingFrozenCapture capture, string destinationPath, FrameTimingCaptureNotes notes, bool sanitize = false)
    {
        if (!this.CanBeginCaptureWork)
            return;

        this.BeginExportRequest();
        sanitize |= capture.Options.Sanitize;
        this.ExportSanitized = sanitize;
        this.ExportDestination = destinationPath;
        this.captureExportJob = Task.Run(() =>
        {
            try
            {
                using var lease = this.recorder.TryAcquireCaptureExport();
                if (lease is null || !ReferenceEquals(lease.Capture, capture))
                    return new ExportResult(null, "Capture: export failed. Select an available capture and retry. No new copy was saved.");

                var path = Path.GetFullPath(destinationPath);
                FrameTimingCaptureFile.Write(path, capture, notes, sanitize);
                return new ExportResult(path, null, capture.Identity);
            }
            catch (Exception ex)
            {
                return new ExportResult(null, ReportFailure("Capture: export failed.", ex, export: true), capture.Identity);
            }
        });
    }

    /// <summary>Discards the previous manual result or suppresses publication for a superseded request.</summary>
    internal void ClearExportResult()
    {
        this.ExportDestination = null;
        this.ExportSanitized = false;
        this.ExportedCapturePath = null;
        this.CaptureExportError = null;
    }

    /// <summary>Publishes completed capture control and export jobs on the window thread.</summary>
    internal void UpdateCaptureControls()
    {
        if (this.captureStartJob is { IsCompletedSuccessfully: true } start)
        {
            this.captureStartJob = null;
            this.captureStartError = start.Result;
            if (this.captureStartError is null && this.comparisonInputs.FrozenCandidateIdentity is not null)
                this.InvalidateComparison();
        }

        if (this.captureExportJob is { IsCompletedSuccessfully: true } export)
        {
            this.captureExportJob = null;
            if (this.ExportDestination is null || this.comparisonShutdown || this.recorder.IsCaptureReviewClosed ||
                (export.Result.CaptureId is { } identity && this.FrozenCapture?.Identity != identity))
            {
                this.ClearExportResult();
                return;
            }

            this.CaptureExportError = export.Result.Error;
            if (export.Result.Path is { } path)
                this.ExportedCapturePath = this.ExportDestination = path;
        }
    }

    /// <summary>Selects a single saved capture for inspection on the comparison worker.</summary>
    /// <param name="path">The saved capture path.</param>
    internal void SetInspectionPath(string path) => this.SetComparisonInputs(new(null, path, null, null));

    /// <summary>Updates the inputs and invalidates the previous comparison when the selection changes.</summary>
    /// <param name="baselinePath">The current baseline path.</param>
    /// <param name="candidatePath">The current candidate path, used when no frozen capture is selected.</param>
    /// <param name="frozenCandidateIdentity">The recorder identity of the selected frozen capture, if any.</param>
    /// <param name="frozenCandidateNotes">The frozen candidate's post-run notes as they would be exported.</param>
    internal void SetComparisonPaths(
        string baselinePath, string candidatePath, long? frozenCandidateIdentity = null, FrameTimingCaptureNotes? frozenCandidateNotes = null)
    {
        this.SetComparisonInputs(new(
            baselinePath, candidatePath, frozenCandidateIdentity, frozenCandidateIdentity is null ? null : frozenCandidateNotes));
    }

    /// <summary>Posts one background inspection or comparison using the current inputs.</summary>
    /// <returns>Whether a job was admitted.</returns>
    internal bool TryStartComparison()
    {
        this.UpdateComparison();
        if (!this.CanStartComparison)
            return false;

        this.InvalidateComparison();
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var inputs = this.comparisonInputs;
        this.comparisonJob = Task.Run(() => this.RunComparison(inputs, token));
        this.comparisonCancellation = cancellation;
        return true;
    }

    /// <summary>Reopens and converts the inspected file while retaining the comparison worker slot.</summary>
    /// <param name="destinationPath">A new destination for the sanitized copy.</param>
    /// <returns>Whether the conversion request was admitted.</returns>
    internal bool TryConvertInspection(string destinationPath)
    {
        if (!this.CanConvertInspection || this.Inspection is not { } inspection)
            return false;

        this.BeginExportRequest();
        this.IsConvertingInspection = true;
        this.ConversionDestination = destinationPath;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(this.recorder.CaptureReviewShutdown);
        var token = cancellation.Token;
        this.comparisonJob = Task.Run(() => this.RunConversion(inspection, destinationPath, token));
        this.comparisonCancellation = cancellation;
        return true;
    }

    /// <summary>Discards the previous conversion outcome and cancels a superseded request.</summary>
    internal void ClearConversionResult()
    {
        if (this.IsConvertingInspection)
            this.CancelPendingComparison();

        this.ConversionDestination = null;
        this.ConvertedCapturePath = null;
        this.ConversionError = null;
    }

    /// <summary>Publishes a matching finished result on the window thread without waiting for the worker.</summary>
    internal void UpdateComparison()
    {
        // Recorder admission closes before the window's disposal callback runs.
        if (!this.comparisonShutdown && this.recorder.IsCaptureReviewClosed)
        {
            this.ShutdownComparison();
            return;
        }

        this.PollComparisonCompletion();
    }

    /// <summary>Clears the current result and requests cancellation without giving up a running worker's slot.</summary>
    internal void InvalidateComparison()
    {
        this.Comparison = null;
        this.Inspection = null;
        this.ComparisonError = null;
        this.ClearConversionResult();
        this.CancelPendingComparison();
    }

    /// <summary>Cancels or discards unpublished work without clearing the current result or releasing a running worker's slot.</summary>
    internal void CancelPendingComparison()
    {
        if (this.comparisonCancellation is { } cancellation)
        {
            if (this.IsConvertingInspection)
                this.ConversionDestination = null;

            this.comparisonCancellation = null;
            _ = CancelComparisonAsync(this.comparisonJob!, cancellation);
        }

        this.PollComparisonCompletion();
    }

    /// <summary>Invalidates the comparison and prevents any further requests during shutdown.</summary>
    internal void ShutdownComparison()
    {
        this.comparisonShutdown = true;
        this.InvalidateComparison();
    }

    /// <summary>Records that the monitor reached its draw path.</summary>
    internal void RecordCaptureMonitorDraw() => this.recorder.RecordCapturePoint(FrameTimingSpan.CaptureMonitorActivity);

    /// <summary>Publishes collection startup independently of the selected monitor view.</summary>
    internal void UpdateCollectionControls()
    {
        if (this.enableJob is not { IsCompletedSuccessfully: true } job)
            return;

        this.enableJob = null;
        this.CollectionError = job.Result;
        if (this.CollectionError is null && this.requestedSettings?.Capture is null)
        {
            this.InvalidateReadout();
            this.publishedReadout = null;
            this.ClearHitch();
        }
    }

    /// <summary>Updates the monitor from completed jobs and schedules a readout refresh when needed.</summary>
    /// <param name="historySeconds">The trailing duration to display, in seconds.</param>
    /// <param name="targetHz">The rate used for the frame budget.</param>
    /// <param name="includeUncertainStopBoundary">Whether to extend stopped history to the sampled cutoff when the stop boundary is uncertain.</param>
    /// <param name="plotBuckets">The requested horizontal resolution of the charts.</param>
    /// <param name="deferPublication">Whether to defer completed plot work so hit testing uses the displayed geometry.</param>
    /// <param name="capture">The frozen capture to display, or null to read live history.</param>
    internal void RequestReadout(
        double historySeconds,
        double targetHz,
        bool includeUncertainStopBoundary = false,
        FrameTimingPlotBuckets plotBuckets = default,
        bool deferPublication = false,
        FrameTimingFrozenCapture? capture = null)
    {
        if (this.IsConvertingInspection)
            return;

        var settings = capture is null
                           ? new ViewSettings(historySeconds, targetHz, includeUncertainStopBoundary, null)
                           : new ViewSettings(0, capture.Options.Settings.TargetRate, false, capture);
        if (this.requestedSettings != settings)
        {
            if (!ReferenceEquals(this.requestedSettings?.Capture, capture))
            {
                this.InvalidateReadout();
                this.publishedReadout = null;
                this.ClearHitch();
            }

            this.requestedSettings = settings;
            this.ReadoutError = null;
        }

        this.UpdateHitchDetail();
        if (!deferPublication && this.readoutJob is { IsCompleted: true })
        {
            this.readoutJob = null;
            var completedRequest = this.readoutRequest;
            this.readoutRequest = null;
            if (completedRequest is not null && completedRequest.Settings == settings && completedRequest.Result is { } result)
            {
                this.ReadoutError = result.Error;
                if (result.Error is null)
                {
                    this.publishedSettings = settings;
                    this.publishedReadout = result.Readout;
                }
            }
        }

        if (this.readoutJob is not null || this.IsChangingCollection)
            return;

        // A final summary needs no further reads. Rebuild the range or geometry only when the view changes.
        var settledRange = ReferenceEquals(this.publishedSettings?.Capture, capture) &&
                           this.publishedReadout?.Range is { Summary.IsFinal: true } range ? range : null;
        if (this.SettingsMatch && (capture is not null || !this.IsEnabled) &&
            (this.publishedReadout is null || (settledRange is not null && this.publishedReadout.Buckets == plotBuckets)))
        {
            this.ReadoutError = null;
            return;
        }

        var now = this.timeProvider.GetTimestamp();
        if (this.lastReadoutTick is { } lastTick && this.timeProvider.GetElapsedTime(lastTick, now) < RefreshInterval)
        {
            return;
        }

        this.lastReadoutTick = now;
        var request = new ReadoutRequest(settings);
        // Frozen ranges retain only their current plot resolution. Stopped live history still has full points to reuse.
        var reusableRange = capture is null && this.SettingsMatch ? settledRange : null;
        var previousSummary = this.LatestSummary;
        this.readoutRequest = request;
        this.readoutJob = Task.Run(() =>
        {
            if (request.IsDiscarded)
                return;

            this.ChangeMonitorAnalysisCount(1);

            try
            {
                var currentSummary = settings.Capture?.Summary ?? settledRange?.Summary ?? this.recorder.ReadSummary(previousSummary: previousSummary);
                if (request.IsDiscarded)
                    return;

                var buckets = (plotBuckets.Cadence, plotBuckets.Phase, plotBuckets.Age);
                var updatedRange = reusableRange ?? (currentSummary is null
                    ? null
                    : settings.Capture is not null
                        ? FrameTimingRange.Create(currentSummary, currentSummary.RetainedFromTick, currentSummary.CutoffTick, settings.TargetHz, buckets)
                        : FrameTimingRange.CreateRecent(
                            currentSummary,
                            settings.Seconds,
                            settings.TargetHz,
                            settings.IncludeUncertainStopBoundary,
                            currentSummary.IsFinal ? null : buckets));
                if (request.IsDiscarded)
                    return;

                var readout = updatedRange is null ? null : new FrameTimingPlotReadout(updatedRange, plotBuckets);
                request.Publish(new(readout, null));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not read frame timing history");
                request.Publish(new(null, "Could not read frame timing history."));
            }
            finally
            {
                this.ChangeMonitorAnalysisCount(-1);
            }
        });
    }

    /// <summary>Requests span details for a selection in a particular immutable view.</summary>
    /// <param name="range">The view from which the selection was made.</param>
    /// <param name="hitch">The interval or span associated with the selected plot point.</param>
    internal void RequestHitch(FrameTimingRange range, FrameTimingHitch hitch)
    {
        if (this.IsConvertingInspection)
            return;

        this.ClearHitch();
        this.requestedHitch = new(range, hitch);
        this.UpdateHitchDetail();
    }

    /// <summary>Clears hitch details and invalidates pending results for the selection.</summary>
    internal void ClearHitch()
    {
        Interlocked.Increment(ref this.hitchGeneration);
        this.requestedHitch = null;
        this.HitchDetail = null;
        this.hitchError = null;
    }

    /// <summary>Releases published views and discards pending readout results while the monitor is hidden.</summary>
    internal void StopReadout()
    {
        if (this.requestedSettings is null && !this.IsReadingHitch)
            return;

        this.publishedReadout = null;
        this.requestedSettings = null;
        this.InvalidateReadout();
        this.ClearHitch();
    }

    private static string ReportFailure(string operation, Exception exception, bool export = false)
    {
        var message = $"{operation} {FrameTimingCaptureFailure.Describe(exception)}";
        if (export)
            message += " No new copy was saved.";

        Log.Error("Frame timing monitor: {Failure}", message);
        return message;
    }

    private static async Task CancelComparisonAsync(Task worker, CancellationTokenSource cancellation)
    {
        try
        {
            // CancelAsync signals the token now without running callbacks or waiting on the window thread.
            await Task.WhenAll(worker, cancellation.CancelAsync()).ConfigureAwait(false);
        }
        catch (Exception)
        {
            Log.Error("Could not cancel frame timing analysis or conversion");
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private void BeginExportRequest()
    {
        this.supersededAutomaticCapture = this.recorder.AutomaticExport?.CaptureId;
        this.ClearExportResult();
        this.ClearConversionResult();
    }

    private void SetComparisonInputs(ComparisonInputs inputs)
    {
        if (this.comparisonInputs == inputs)
            return;

        this.comparisonInputs = inputs;
        this.InvalidateComparison();
    }

    private ComparisonCompletion RunComparison(ComparisonInputs inputs, CancellationToken cancellationToken)
    {
        var input = inputs.BaselinePath is null ? "Capture" : "Baseline";
        this.ChangeMonitorAnalysisCount(1);
        try
        {
            if (this.IsComparisonStopping(cancellationToken))
                return default;

            if (inputs.BaselinePath is null)
            {
                var inspection = this.readInspectionCapture(inputs.CandidatePath, cancellationToken);
                return this.IsComparisonStopping(cancellationToken) ? default : new(null, null, inspection);
            }

            // Each read releases the raw capture and returns only its projection before the next file opens.
            var baseline = this.readComparisonCapture(inputs.BaselinePath, cancellationToken);
            if (this.IsComparisonStopping(cancellationToken))
                return default;

            input = "Candidate";
            var candidate = this.ReadComparisonCandidate(inputs, cancellationToken);
            if (this.IsComparisonStopping(cancellationToken))
                return default;

            var comparison = FrameTimingCaptureComparison.Compare(baseline, candidate);
            return this.IsComparisonStopping(cancellationToken) ? default : new(comparison, null);
        }
        catch (Exception ex)
        {
            if (this.IsComparisonStopping(cancellationToken))
                return default;

            var operation = inputs.BaselinePath is null ? "inspection" : "comparison";
            return new(null, ReportFailure($"{input}: {operation} failed.", ex));
        }
        finally
        {
            this.ChangeMonitorAnalysisCount(-1);
        }
    }

    private ComparisonCompletion RunConversion(FrameTimingCaptureProjection inspection, string destination, CancellationToken token)
    {
        try
        {
            if (this.IsComparisonStopping(token))
                return default;

            var path = Path.GetFullPath(destination);
            this.convertCapture(inspection.InspectedPath!, inspection.Digest!, path, token);
            return new(null, null, inspection, path);
        }
        catch (Exception ex)
        {
            if (this.IsComparisonStopping(token))
                return default;

            var error = ReportFailure("Capture: conversion failed.", ex, export: true);
            return new(null, error, ex is FrameTimingSourceChangedException ? null : inspection);
        }
    }

    private bool IsComparisonStopping(CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested || this.recorder.IsCaptureReviewClosed;

    private void PollComparisonCompletion()
    {
        if (this.comparisonJob is not { IsCompleted: true } completed)
            return;

        this.comparisonJob = null;
        var converting = this.IsConvertingInspection;
        this.IsConvertingInspection = false;
        // Invalidation gives cancellation cleanup ownership of the source and prevents publication.
        if (this.comparisonCancellation is not { } cancellation)
            return;

        this.comparisonCancellation = null;
        cancellation.Dispose();
        if (completed.IsCompletedSuccessfully && !this.recorder.IsCaptureReviewClosed)
        {
            this.Comparison = completed.Result.Comparison;
            this.Inspection = completed.Result.Inspection;
            if (converting)
            {
                this.ConversionError = completed.Result.Error;
                if (completed.Result.ConvertedPath is { } path)
                    this.ConvertedCapturePath = this.ConversionDestination = path;
            }
            else
            {
                this.ComparisonError = completed.Result.Error;
            }
        }
    }

    private FrameTimingCaptureProjection ReadComparisonCandidate(ComparisonInputs inputs, CancellationToken cancellationToken)
    {
        if (inputs.FrozenCandidateIdentity is not { } identity)
            return this.readComparisonCapture(inputs.CandidatePath, cancellationToken);

        // Read the recorder's single slot only when the worker is ready to analyze the candidate.
        // The request and the returned projection never retain the frozen capture.
        if (this.recorder.FrozenCapture is not { } capture || capture.Identity != identity)
            throw new InvalidOperationException("The selected frozen capture is no longer available.");

        return FrameTimingCaptureComparison.Analyze(capture, inputs.FrozenCandidateNotes, cancellationToken);
    }

    private void InvalidateReadout()
    {
        this.readoutRequest?.Discard();
        this.readoutRequest = null;
        this.lastReadoutTick = null;
        this.publishedSettings = null;
        this.ReadoutError = null;
    }

    private void ChangeMonitorAnalysisCount(int change)
    {
        using var guard = this.analysisTransitions.EnterScope();
        var nextCount = this.analysisJobs + change;
        var changedActivity = (this.analysisJobs == 0) != (nextCount == 0);
        using var observation = changedActivity ? this.recorder.BeginCapturePoint() : default;
        this.analysisJobs = nextCount;
        observation.Record(nextCount == 0 ? FrameTimingSpan.CaptureLiveAnalysisIdle : FrameTimingSpan.CaptureLiveAnalysisActive);
    }

    private void UpdateHitchDetail()
    {
        // A selection change invalidates the result while the existing job retains its view until completion.
        if (this.hitchJob is { IsCompletedSuccessfully: true } job)
        {
            this.hitchJob = null;
            if (job.Result is { } result && result.Generation == this.hitchGeneration)
            {
                this.HitchDetail = result.Detail;
                this.hitchError = result.Error;
            }
        }

        if (this.hitchJob is not null || this.requestedHitch is not { } request)
            return;

        this.requestedHitch = null;
        var generation = this.hitchGeneration;
        this.hitchJob = Task.Factory.StartNew<HitchResult?>(() =>
        {
            if (generation != Volatile.Read(ref this.hitchGeneration))
                return null;

            this.ChangeMonitorAnalysisCount(1);

            try
            {
                var detail = new FrameTimingHitchDetail(request.Range.Summary.SessionId, request.Hitch, request.Range.GetHitch(request.Hitch));
                return new HitchResult(generation, detail, null);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not read frame timing hitch details");
                return new HitchResult(generation, null, "Could not read the selected hitch.");
            }
            finally
            {
                this.ChangeMonitorAnalysisCount(-1);
            }
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.hitchScheduler);
    }

    private readonly record struct ViewSettings(double Seconds, double TargetHz, bool IncludeUncertainStopBoundary, FrameTimingFrozenCapture? Capture);

    private readonly record struct HitchRequest(FrameTimingRange Range, FrameTimingHitch Hitch);

    private readonly record struct HitchResult(int Generation, FrameTimingHitchDetail? Detail, string? Error);

    private readonly record struct ExportResult(string? Path, string? Error, long? CaptureId = null);

    private readonly record struct ComparisonInputs(
        string? BaselinePath, string CandidatePath, long? FrozenCandidateIdentity, FrameTimingCaptureNotes? FrozenCandidateNotes);

    private readonly record struct ComparisonCompletion(
        FrameTimingCaptureComparisonResult? Comparison, string? Error, FrameTimingCaptureProjection? Inspection = null, string? ConvertedPath = null);

    private sealed record ReadoutResult(FrameTimingPlotReadout? Readout, string? Error);

    private sealed class ReadoutRequest(ViewSettings settings)
    {
        // Discard replaces any completed result and prevents a late worker from publishing another.
        private static readonly ReadoutResult Discarded = new(null, null);
        private ReadoutResult? result;

        internal ViewSettings Settings { get; } = settings;

        internal bool IsDiscarded => ReferenceEquals(Volatile.Read(ref this.result), Discarded);

        internal ReadoutResult? Result => this.IsDiscarded ? null : Volatile.Read(ref this.result);

        internal void Discard() => Interlocked.Exchange(ref this.result, Discarded);

        internal void Publish(ReadoutResult value) => Interlocked.CompareExchange(ref this.result, value, null);
    }
}

/// <summary>Immutable timing records associated with the selected plot point.</summary>
internal sealed record FrameTimingHitchDetail(
    long SessionId,
    FrameTimingHitch Hitch,
    ImmutableArray<FrameTimingRecord> Records);
