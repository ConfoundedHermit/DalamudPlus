using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Logging.Internal;

namespace Dalamud.Utility.Timing;

/// <summary>Controls collection and manages a bounded pool of live-history buffers across sessions.</summary>
/// <param name="capacity">The record capacity of each buffer.</param>
/// <param name="beforeStopCommit">An optional callback between sampling the open bound and closing admission.</param>
/// <param name="captureCapacity">An optional capacity override for the single capture slot.</param>
/// <param name="captureClock">An optional monotonic clock and timer for deterministic tests.</param>
/// <param name="beforeAutomaticExport">An optional worker callback after reserving the export lease and before writing.</param>
internal sealed class FrameTimingRecorder(
    int capacity = 32 * 1024,
    Action<FrameTimingRecorder>? beforeStopCommit = null,
    int? captureCapacity = null,
    TimeProvider? captureClock = null,
    Action? beforeAutomaticExport = null)
{
    private const int BufferCount = 2;
    private static readonly ModuleLog Log = ModuleLog.Create<FrameTimingRecorder>();
    private static readonly object ShutDown = new();
    private static long nextSessionId;
    private static long nextCaptureId;
    private readonly Lock lifecycle = new();
    private readonly Lock captureLifecycle = new();
    private readonly Lock routeGate = new();
    private ReShadeRoute? route;
    private readonly CancellationTokenSource captureReviewShutdown = new();
    private readonly FrameTimingSession?[] sessions = new FrameTimingSession?[BufferCount];
    // Null is disabled, a session admits probes, and ShutDown is terminal.
    private object? admission;
    private FrameTimingSession? latest;
    private FrameTimingActiveCapture? activeCapture;
    private FrameTimingActiveCapture? retiredCapture;
    // Null is empty. ShutDown prevents any future capture or export result from being retained for review.
    private object? frozenCapture;
    private object? automaticExport;
    private bool exportingCapture;
    private string? captureError;
    private int pendingUnboundControlsChanges;
    private long lastUnboundControlsChangeCompletedTick = long.MinValue;

    /// <summary>Gets the recorder shared by the game's timing probes.</summary>
    internal static FrameTimingRecorder Instance { get; } = new();

    /// <summary>Gets a value indicating whether the recorder currently admits probes.</summary>
    internal bool IsEnabled => Volatile.Read(ref this.admission) is FrameTimingSession;

    /// <summary>Publishes an immutable decision even when live collection is off.</summary>
    /// <param name="state">Session state shared with Settings and the route log.</param>
    internal void SetRoute(ReShadeRoute state)
    {
        // Serialize only transitions and attachment. Never take a lifecycle lock on the drawing thread.
        using var held = this.routeGate.EnterScope();
        if (state == this.route)
            return;

        this.route = state;
        if (Volatile.Read(ref this.admission) is FrameTimingSession session)
        {
            // Like an entering probe, a transition can finish arming an attached capture.
            // Resolve that boundary before sampling a decision that could be inside it.
            var capture = session.Capture;
            capture?.Arm();
            var tick = this.CaptureNow;
            session.Buffer.Routes.Add(tick, state);
            capture?.RecordRoute(tick, state);
        }
    }

    /// <summary>Gets the capture accepting contributor entries, independent of the live Summary toggle.</summary>
    internal DetailBuffer? Details => (Volatile.Read(ref this.admission) as FrameTimingSession)?.Capture?.Details;

    /// <summary>Gets a value indicating whether to initialize the optional renderer query pool.</summary>
    internal bool GpuTiming => this.Details?.Gpu is { IsOpen: true };

    /// <summary>Gets the monotonic capture clock used by the probes and timer.</summary>
    internal long CaptureNow => captureClock?.GetTimestamp() ?? Stopwatch.GetTimestamp();

    /// <summary>Gets the latest staged or active capture's progress until finalization finishes.</summary>
    internal FrameTimingCaptureStatus? CaptureStatus => Volatile.Read(ref this.activeCapture)?.Status;

    /// <summary>Gets the immutable capture available for review and export, independent of live collection.</summary>
    internal FrameTimingFrozenCapture? FrozenCapture => Volatile.Read(ref this.frozenCapture) as FrameTimingFrozenCapture;

    /// <summary>Gets a value indicating whether a manual or automatic export holds the export lease.</summary>
    internal bool IsExportingCapture => Volatile.Read(ref this.exportingCapture);

    /// <summary>Gets the current capture's automatic export request or result, when requested and review is open.</summary>
    internal FrameTimingAutomaticExport? AutomaticExport => Volatile.Read(ref this.automaticExport) as FrameTimingAutomaticExport;

    /// <summary>Gets a value indicating whether shutdown has permanently closed the capture review slot.</summary>
    internal bool IsCaptureReviewClosed => Volatile.Read(ref this.frozenCapture) == ShutDown;

    /// <summary>Gets the shutdown signal for saved-file review workers. Automatic recovery remains independent.</summary>
    internal CancellationToken CaptureReviewShutdown => this.captureReviewShutdown.Token;

    /// <summary>Gets any failure during background capture finalization.</summary>
    internal string? CaptureError => Volatile.Read(ref this.captureError);

    /// <summary>Gets a value indicating whether a control change is pending without a capture writer.</summary>
    internal bool HasUnboundControlsChanges => Volatile.Read(ref this.pendingUnboundControlsChanges) != 0;

    /// <summary>Returns the record capacity that Start would allocate for this duration.</summary>
    /// <param name="duration">The measured duration, or null for manual capture.</param>
    /// <param name="expectedCyclesPerSecond">The callback rate used to plan timed storage.</param>
    /// <returns>The bounded record capacity.</returns>
    internal int GetCaptureCapacity(TimeSpan? duration, int expectedCyclesPerSecond = FrameTimingCaptureLimits.DefaultPlanningCyclesPerSecond) =>
        captureCapacity is { } capacityOverride
        ? Math.Min(capacityOverride, FrameTimingCaptureLimits.MaximumRecords)
        : FrameTimingCaptureLimits.ForDuration(duration, expectedCyclesPerSecond);

    /// <summary>Checks whether a previously pending unbound change could have overlapped the arm tick.</summary>
    /// <param name="armTick">The capture clock sample for the arm boundary.</param>
    /// <returns>Whether the change is still pending or is not known to have completed before the boundary.</returns>
    internal bool UnboundControlsChangesCanOverlap(long armTick) =>
        this.HasUnboundControlsChanges || Volatile.Read(ref this.lastUnboundControlsChangeCompletedTick) >= armTick;

    /// <summary>Starts collection when requested by the startup preference.</summary>
    /// <param name="enabled">Whether to begin collection at startup.</param>
    /// <returns><c>true</c> if collection was unrequested or could be enabled.</returns>
    internal bool ApplyStartupPreference(bool enabled) => !enabled || this.SetEnabled(true);

    /// <summary>Enables collection or detaches the active session without waiting for owners to release it.</summary>
    /// <remarks>Enable collection off the rendering path.</remarks>
    /// <param name="enabled">Whether to collect timing records.</param>
    /// <param name="beforeEnableCommit">An optional callback before the prepared session is published.</param>
    /// <param name="afterEnableCommit">An optional callback after publication and before this call initializes the start tick.</param>
    /// <returns>Whether the request succeeded. An enable can fail if shutdown has begun or storage is unavailable.</returns>
    internal bool SetEnabled(bool enabled, Action? beforeEnableCommit = null, Action? afterEnableCommit = null)
    {
        if (!enabled)
        {
            if (Volatile.Read(ref this.admission) is FrameTimingSession active)
            {
                var openThroughTick = this.CaptureNow;
                beforeStopCommit?.Invoke(this);
                // Only detach the session observed by this stop request.
                active.CloseCaptureAdmission()?.RequestStop(this.CaptureNow, FrameTimingCaptureStopReason.Disabled);
                if (Interlocked.CompareExchange(ref this.admission, null, active) == active)
                    active.Close(openThroughTick);
            }

            return true;
        }

        using var guard = this.lifecycle.EnterScope();
        var admission = Volatile.Read(ref this.admission);
        if (admission == ShutDown)
            return false;

        if (admission is FrameTimingSession)
            return true;

        for (var i = 0; i < this.sessions.Length; i++)
        {
            var previous = this.sessions[i];
            if (previous is not null && !previous.CanReuseBuffer)
                continue;

            FrameTimingSession session;
            try
            {
                var buffer = previous?.Buffer.CreateSuccessor() ?? new FrameTimingBuffer(capacity, captureClock);
                session = new(Interlocked.Increment(ref nextSessionId), buffer);
            }
            catch (OutOfMemoryException)
            {
                return false;
            }

            beforeEnableCommit?.Invoke();
            using (this.routeGate.EnterScope())
            {
                session.Buffer.Routes.Start(this.routeGate, this.route);
                if (Interlocked.CompareExchange(ref this.admission, session, null) is not null)
                    return false;
            }

            afterEnableCommit?.Invoke();
            session.EnsureStarted();
            this.sessions[i] = session;
            this.latest = session;
            return true;
        }

        return false;
    }

    /// <summary>Closes admission immediately, without waiting on readers or in-flight operations.</summary>
    internal void Shutdown()
    {
        _ = this.captureReviewShutdown.CancelAsync();
        var observedAdmission = Volatile.Read(ref this.admission);
        var openThroughTick = this.CaptureNow;
        beforeStopCommit?.Invoke(this);
        // Drop the review slot before waking the finalizer. Any acquired export still owns its capture.
        Interlocked.Exchange(ref this.frozenCapture, ShutDown);
        Interlocked.Exchange(ref this.automaticExport, ShutDown);
        while (true)
        {
            var current = Volatile.Read(ref this.admission);
            var session = current as FrameTimingSession;
            // Close the capture at a sampled point while live admission can still accept pre-cutoff entries.
            session?.CloseCaptureAdmission()?.RequestStop(this.CaptureNow, FrameTimingCaptureStopReason.Shutdown);
            if (Interlocked.CompareExchange(ref this.admission, ShutDown, current) != current)
                continue;

            // A replacement session has no confirmed open bound from the initial shutdown sample.
            session?.Close(observedAdmission == session ? openThroughTick : 0);
            return;
        }
    }

    /// <summary>Arms one manual or timed capture. Call outside rendering guards.</summary>
    /// <param name="options">The timing bounds, analysis settings, and operator notes.</param>
    /// <param name="error">The reason the existing capture slot could not be replaced.</param>
    /// <param name="monitorAnalysisActive">Whether monitor analysis is already running while the capture is armed.</param>
    /// <param name="expectedCyclesPerSecond">The callback rate used to plan timed storage.</param>
    /// <param name="automaticExportPath">An optional destination for this timed capture only.</param>
    /// <returns>Whether the new capture was accepted.</returns>
    internal bool TryStartCapture(
        FrameTimingCaptureOptions options, out string? error, bool monitorAnalysisActive = false,
        int expectedCyclesPerSecond = FrameTimingCaptureLimits.DefaultPlanningCyclesPerSecond, string? automaticExportPath = null)
        => this.TryPrepareCapture(options, automaticExportPath, out var prepared, out error) &&
           this.TryArmCapture(prepared, out error, monitorAnalysisActive, expectedCyclesPerSecond);

    /// <summary>Checks the run and its destination before entering any monitor analysis transition.</summary>
    /// <param name="options">The timing bounds, analysis settings, and operator notes.</param>
    /// <param name="automaticExportPath">The destination for this timed capture, or <c>null</c> to skip automatic export.</param>
    /// <param name="prepared">The validated settings and resolved destination on success.</param>
    /// <param name="error">The reason preparation failed, or <c>null</c> on success.</param>
    /// <returns>Whether the inputs passed validation. Arming still requires an available capture slot.</returns>
    internal bool TryPrepareCapture(
        FrameTimingCaptureOptions options, string? automaticExportPath, out PreparedCapture prepared, out string? error)
    {
        prepared = default;
        if (options.LeadIn < TimeSpan.Zero || options.LeadIn > TimeSpan.FromMinutes(10) ||
            (options.Duration is { } duration && (duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(1))) ||
            !double.IsFinite(options.Settings.TargetRate) || options.Settings.TargetRate <= 0 ||
            (options.Details & ~DetailGroup.All) != 0)
        {
            error = "Capture timing or analysis settings are invalid.";
            return false;
        }

        if (automaticExportPath is not null)
        {
            if (options.Duration is null)
            {
                error = "Automatic export requires a timed capture.";
                return false;
            }

            // Reject a busy or closed slot before touching the filesystem. Recheck after the probe.
            using (this.captureLifecycle.EnterScope())
            {
                if (this.GetAvailableCaptureSession(out error) is null)
                    return false;
            }

            try
            {
                // Path resolution and the directory write probe can block. Keep both outside the lifecycle guard.
                automaticExportPath = FrameTimingAutomaticExport.ResolveDestination(automaticExportPath);
            }
            catch (Exception ex)
            {
                error = $"Automatic capture export setup failed. {FrameTimingCaptureFailure.Describe(ex)} No new copy was saved.";
                return false;
            }
        }

        if (options.GpuTiming)
            options = options with { Details = options.Details | FrameTimingGpu.RequiredGroups };

        prepared = new(options, automaticExportPath);
        error = null;
        return true;
    }

    /// <summary>Rechecks admission and arms the prepared run with the current monitor activity.</summary>
    /// <param name="prepared">The inputs validated by <see cref="TryPrepareCapture"/>.</param>
    /// <param name="error">The reason arming failed, or <c>null</c> on success.</param>
    /// <param name="monitorAnalysisActive">Whether monitor analysis is already running at arm time.</param>
    /// <param name="expectedCyclesPerSecond">The callback rate used to plan timed storage.</param>
    /// <returns>Whether the recorder accepted the new capture.</returns>
    internal bool TryArmCapture(PreparedCapture prepared, out string? error, bool monitorAnalysisActive, int expectedCyclesPerSecond)
    {
        var (options, automaticExportPath) = prepared;
        FrameTimingActiveCapture capture;
        FrameTimingSession session;
        using (this.captureLifecycle.EnterScope())
        {
            if (this.GetAvailableCaptureSession(out error) is not { } activeSession)
                return false;

            session = activeSession;
            var id = Interlocked.Increment(ref nextCaptureId);
            var export = automaticExportPath is null ? null : new FrameTimingAutomaticExport(id, automaticExportPath, options.Sanitize);
            try
            {
                capture = new(id, options, session.Id,
                              this.GetCaptureCapacity(options.Duration, expectedCyclesPerSecond),
                              captureClock ?? TimeProvider.System, this, monitorAnalysisActive,
                              owners: (options.Details & DetailGroup.Plugins) != 0 ? session.DetailOwners ??= new() : null);
            }
            catch (OutOfMemoryException)
            {
                error = "Could not allocate the capture buffer.";
                return false;
            }

            // Publish before arming and check again afterwards. A concurrent close either sees this capture or
            // prevents Start from reporting it as accepted.
            bool attached;
            using (this.routeGate.EnterScope())
            {
                capture.StartRoutes(this.routeGate, this.route);
                attached = session.TryAttachCapture(capture);
            }
            if (attached)
                capture.Arm();

            if (!attached || session.CaptureAdmissionClosed || Volatile.Read(ref this.admission) != session)
            {
                capture.Abandon();
                this.retiredCapture = capture;
                error = "Frame timing collection stopped before the capture could start.";
                return false;
            }

            this.retiredCapture = null;
            Volatile.Write(ref this.captureError, null);
            // Clear only a retained result, not a concurrent terminal stop.
            Interlocked.CompareExchange(ref this.frozenCapture, null, this.FrozenCapture);
            Interlocked.CompareExchange(ref this.automaticExport, export, this.AutomaticExport);
            Volatile.Write(ref this.activeCapture, capture);
            _ = Task.Run(() => this.FinishCaptureAsync(capture, export));
        }

        if (monitorAnalysisActive)
            capture.RecordInitialMonitorAnalysis(session);

        error = null;
        return true;
    }

    /// <summary>Accepts a manual cutoff without waiting for frame progress or background finalization.</summary>
    /// <returns>Whether this request ended the capture.</returns>
    internal bool StopCapture() =>
        Volatile.Read(ref this.activeCapture)?.RequestStop(this.CaptureNow, FrameTimingCaptureStopReason.Manual) == true;

    /// <summary>Reserves the single export slot and pins its frozen data. Call outside rendering guards.</summary>
    /// <returns>A lease to dispose after exporting, or <c>null</c> if no capture is available for export.</returns>
    internal FrameTimingCaptureExportLease? TryAcquireCaptureExport()
    {
        using var guard = this.captureLifecycle.EnterScope();
        if (this.exportingCapture || this.FrozenCapture is not { } capture)
            return null;

        return this.ReserveCaptureExport(capture);
    }

    /// <summary>Records a standalone observation for the active capture without requiring a rendering probe.</summary>
    /// <param name="point">The observed point.</param>
    internal void RecordCapturePoint(FrameTimingSpan point)
    {
        using var observation = this.BeginCapturePoint();
        observation.Record(point);
    }

    /// <summary>Pins a possible standalone observation before the caller changes the observed controls state.</summary>
    /// <returns>The observation lease, inactive when no capture is observing the transition.</returns>
    internal FrameTimingCaptureObservation BeginCapturePoint()
    {
        if (Volatile.Read(ref this.admission) is not FrameTimingSession { Capture: { } capture } session)
            return default;

        return new(session, capture.BeginWrite(mayPublishCadence: false));
    }

    /// <summary>Acquires a capture observation or tracks an unbound mutation across capture attachment.</summary>
    /// <param name="unboundChange">The scope to hold until the mutation finishes when there is no observation.</param>
    /// <returns>The observation to hold through recording the change, if active.</returns>
    internal FrameTimingCaptureObservation BeginControlsCapturePoint(out ControlsChangeScope unboundChange)
    {
        while (true)
        {
            var session = Volatile.Read(ref this.admission) as FrameTimingSession;
            var capture = session?.Capture;
            if (capture is not null)
            {
                // The writer may arm this capture itself. Once held, it also keeps the slot from being replaced.
                var writer = capture.BeginWrite(mayPublishCadence: false);
                if (writer.IsActive)
                {
                    unboundChange = default;
                    return new(session!, writer);
                }
            }

            Interlocked.Increment(ref this.pendingUnboundControlsChanges);
            // A capture attached after the recheck will see the unbound mutation when it arms.
            // If attachment raced the registration, retry the writer before making any change.
            if (capture == (Volatile.Read(ref this.admission) as FrameTimingSession)?.Capture)
            {
                unboundChange = new(this);
                return default;
            }

            Interlocked.Decrement(ref this.pendingUnboundControlsChanges);
        }
    }

    /// <summary>Measures a root operation and records a cadence entry for a named callback source.</summary>
    /// <param name="source">The source of the cadence entry, or <see cref="FrameTimingSource.None"/> for elapsed timing only.</param>
    /// <param name="span">The root phase to measure.</param>
    /// <param name="root">Fresh caller-local storage shared by synchronous probes until the root ends.</param>
    /// <param name="role">What the listener was selected to do at entry.</param>
    /// <returns>A root probe to end on completion, or a default probe when admission is unavailable.</returns>
    internal FrameTimingProbe Begin(
        FrameTimingSource source, FrameTimingSpan span, [UnscopedRef] out FrameTimingProbe.Admission root, FrameTimingRole role = default)
    {
        root = default;
        if (Volatile.Read(ref this.admission) is not FrameTimingSession session || !session.TryAdmit())
            return default;

        // Sample the cadence tick before the final admission check so accepted entries precede detachment.
        FrameTimingActiveCapture? cadenceCapture = null;
        FrameTimingActiveCapture.Writer captureCadence = default;
        long entryTick = 0;
        if (source != FrameTimingSource.None)
        {
            session.Buffer.ReserveCadenceWrite();
            captureCadence = session.SampleCapturePoint(source, out entryTick, out cadenceCapture);
        }

        var admitsLive = Volatile.Read(ref this.admission) == session;
        if (!admitsLive && !captureCadence.IsActive)
        {
            if (source != FrameTimingSource.None)
                session.Buffer.CancelCadenceWrite();

            session.Release();
            return default;
        }

        var thread = Environment.CurrentManagedThreadId;
        var operationId = session.NextOperationId();
        if (source != FrameTimingSource.None)
        {
            var record = new FrameTimingRecord(operationId, entryTick, entryTick, thread, source, span, FrameTimingRecordKind.Cadence, Role: role);
            // The entry may precede the capture cutoff even when the later live-admission check rejects it.
            captureCadence.Add(record);
            captureCadence.Dispose();
            if (admitsLive)
                session.Buffer.WriteCadence(record);
            else
                session.Buffer.CancelCadenceWrite();
        }

        if (!admitsLive)
        {
            session.Release();
            return default;
        }

        root = new(session, operationId);
        // The measured work starts after cadence publication and can enter a capture that did
        // not see that cadence, including an attachment at the same clock tick.
        var detail = FrameTimingDetail.BeginSpan(session, span, source, operationId, role);
        var startTick = session.SampleCaptureEntry(out var elapsed, cadenceCapture, source == FrameTimingSource.None ? null : entryTick);
        return new(session, operationId, source, span, startTick, thread, ref root, true, elapsed, detail, role);
    }

    /// <summary>Measures an operation whose caller has no callback cadence source.</summary>
    /// <param name="span">The phase to measure.</param>
    /// <param name="root">Fresh caller-local storage for this operation.</param>
    /// <returns>A root probe to end on completion, or a default probe when admission is unavailable.</returns>
    internal FrameTimingProbe Begin(FrameTimingSpan span, [UnscopedRef] out FrameTimingProbe.Admission root) =>
        this.Begin(FrameTimingSource.None, span, out root);

    /// <summary>Reads retained records and coverage for a session.</summary>
    /// <remarks>Call outside rendering guards.</remarks>
    /// <param name="sessionId">The requested session ID, or <c>null</c> for the latest session.</param>
    /// <param name="beforeCutoffSampled">An optional callback after pinning the session and before sampling the read cutoff.</param>
    /// <param name="previousSummary">A prior summary of this session whose immutable history may be reused.</param>
    /// <returns>An immutable summary, or <c>null</c> if the requested session is unavailable.</returns>
    internal FrameTimingSummary? ReadSummary(
        long? sessionId = null, Action? beforeCutoffSampled = null, FrameTimingSummary? previousSummary = null)
    {
        FrameTimingSession? session;
        bool isFinal;
        using (this.lifecycle.EnterScope())
        {
            session = sessionId is null ? this.latest : Array.Find(this.sessions, candidate => candidate?.Id == sessionId);
            if (session is null)
                return null;

            // Check for a settled session before retaining a reader, which makes the buffer ineligible for reuse.
            isFinal = session.CanReuseBuffer && session.CloseBounds.ClosedByTick != 0;
            session.RetainReader();
        }

        try
        {
            var summary = session.Buffer.Read(
                session.Id, session.StartedTick, ReadAdmission, beforeCutoffSampled: beforeCutoffSampled, previousSummary: previousSummary);
            return isFinal ? summary with { IsFinal = true } : summary;
        }
        finally
        {
            session.Release();
        }

        (bool AdmitsProbes, long OpenThroughTick, long ClosedByTick) ReadAdmission()
        {
            // Detachment is permanent for this session, even while publication of its close bounds is pending.
            var admitsProbes = Volatile.Read(ref this.admission) == session;
            var (openThroughTick, closedByTick) = session.CloseBounds;
            return (admitsProbes, openThroughTick, closedByTick);
        }
    }

    private FrameTimingSession? GetAvailableCaptureSession(out string? error)
    {
        if (Volatile.Read(ref this.admission) is not FrameTimingSession session || session.CaptureAdmissionClosed || this.IsCaptureReviewClosed)
        {
            error = "Enable frame timing collection before starting a capture.";
            return null;
        }

        if (this.exportingCapture || this.activeCapture is not null || this.retiredCapture is { HasWriters: true })
        {
            error = "The capture slot is still in use.";
            return null;
        }

        error = null;
        return session;
    }

    private FrameTimingCaptureExportLease ReserveCaptureExport(FrameTimingFrozenCapture capture)
    {
        var lease = new FrameTimingCaptureExportLease(capture, this.ReleaseCaptureExport);
        Volatile.Write(ref this.exportingCapture, true);
        return lease;
    }

    private void ReleaseCaptureExport()
    {
        using var guard = this.captureLifecycle.EnterScope();
        Volatile.Write(ref this.exportingCapture, false);
    }

    private async Task FinishCaptureAsync(FrameTimingActiveCapture capture, FrameTimingAutomaticExport? export)
    {
        FrameTimingFrozenCapture? finished = null;
        try
        {
            // An opted-in export owns its freeze even when shutdown has closed the review slot.
            finished = export is null
                           ? await capture.FinalizeForReviewAsync().ConfigureAwait(false)
                           : await capture.FinalizeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            capture.Abandon();
            var error = $"Capture finalization failed. {FrameTimingCaptureFailure.Describe(ex)}";
            if (export is not null)
                error += " No new copy was saved.";

            Log.Error("{CaptureError}", error);
            Volatile.Write(ref this.captureError, error);
            if (export is not null)
                Interlocked.CompareExchange(ref this.automaticExport, export with { IsCompleted = true, Error = error }, export);
        }

        FrameTimingCaptureExportLease? lease = null;
        using (this.captureLifecycle.EnterScope())
        {
            // Transfer ownership directly from capture to export. A reader observing no active capture
            // must already see the lease, even if the review slot has been closed by shutdown.
            if (finished is not null && export is not null)
                lease = this.ReserveCaptureExport(finished);

            this.retiredCapture = capture;
            Interlocked.CompareExchange(ref this.frozenCapture, finished, null);
            Volatile.Write(ref this.activeCapture, null);
        }

        if (lease is not null)
        {
            using (lease)
                this.WriteAutomaticExport(lease.Capture, export!);
        }
    }

    private void WriteAutomaticExport(FrameTimingFrozenCapture capture, FrameTimingAutomaticExport export)
    {
        string? error = null;
        try
        {
            beforeAutomaticExport?.Invoke();
            FrameTimingCaptureFile.Write(export.Path, capture, sanitize: export.Sanitize);
        }
        catch (Exception ex)
        {
            error = $"Automatic capture export failed. {FrameTimingCaptureFailure.Describe(ex)} No new copy was saved.";
        }

        Interlocked.CompareExchange(ref this.automaticExport, export with { IsCompleted = true, Error = error }, export);
        if (error is null)
            Log.Information("Saved frame timing capture {CaptureId} (sanitized: {Sanitized})", export.CaptureId, export.Sanitize);
        else
            Log.Error("Frame timing capture {CaptureId} (sanitized: {Sanitized}) {CaptureError}", export.CaptureId, export.Sanitize, error);
    }

    private void EndUnboundControlsChange()
    {
        // Publish the monotonic completion bound before releasing the scope so an arming reader that
        // sees no pending changes can distinguish a completed change from one that crossed its sample.
        var completedTick = this.CaptureNow;
        var previousTick = Volatile.Read(ref this.lastUnboundControlsChangeCompletedTick);
        while (completedTick > previousTick)
        {
            var actualTick = Interlocked.CompareExchange(ref this.lastUnboundControlsChangeCompletedTick, completedTick, previousTick);
            if (actualTick == previousTick)
                break;

            previousTick = actualTick;
        }

        Interlocked.Decrement(ref this.pendingUnboundControlsChanges);
    }

    /// <summary>Run inputs validated off the rendering path before the recorder samples activity at arm time.</summary>
    internal readonly record struct PreparedCapture(FrameTimingCaptureOptions Options, string? AutomaticExportPath);

    /// <summary>Tracks a control mutation that may outlast its sampled capture admission.</summary>
    internal readonly struct ControlsChangeScope(FrameTimingRecorder? recorder) : IDisposable
    {
        /// <inheritdoc/>
        public void Dispose() => recorder?.EndUnboundControlsChange();
    }
}
