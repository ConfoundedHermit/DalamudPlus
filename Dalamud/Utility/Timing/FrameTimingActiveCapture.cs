using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.ReShadeHandling;

namespace Dalamud.Utility.Timing;

/// <summary>Owns append-only storage and the monotonic bounds of one active capture.</summary>
internal sealed class FrameTimingActiveCapture(
    long id, FrameTimingCaptureOptions options, long sessionId, int capacity, TimeProvider clock, FrameTimingRecorder? recorder = null,
    bool monitorAnalysisActive = false, Action? afterCapacityPublication = null, DetailBuffer.OwnerTable? owners = null,
    int slowCallbackCapacity = SlowCallbackTable.DefaultCapacity)
{
    // A single seal also snapshots which possible publications can still affect cadence adjacency.
    private const long UntrackedCadenceWriter = 1L << 42;
    private const long TrackedCadenceWriter = 1L << 21;
    private const long NonCadenceWriter = 1;
    // Elapsed publication takes over the buffer reservation already visible to Freeze.
    private const long ElapsedWriter = 0;

    private const int Committed = 1;
    private const int ReservedNonCadence = 2;
    private const int ReservedCadence = 3;
    private static readonly int SourceCount = Enum.GetValues<FrameTimingSource>().Length;

    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long leadInTicks = FrameTimingCaptureTicks.FromDuration(options.LeadIn, clock.TimestampFrequency);
    private readonly long? durationTicks = options.Duration is { } duration ? FrameTimingCaptureTicks.FromDuration(duration, clock.TimestampFrequency) : null;
    private readonly TimeProvider clock = clock;
    private readonly FrameTimingRouteHistory routes = new();
    private readonly DetailBuffer? details = options.Details == DetailGroup.None ? null :
        new(options.Details, id, sessionId, clock, Math.Min(DetailBuffer.Capacity, capacity * 3), owners, options.GpuTiming, slowCallbackCapacity);

    private ReShadeRoute? armedRoute;
    private Storage? storage = new(capacity);
    private StopRequest? stop;
    private ArmBoundary? arm;
    private long writers;
    private bool initialAnalysisUnpublished = monitorAnalysisActive;

    private enum CapacityPublication
    {
        None,
        FinalRecord,
        FirstLoss,
    }

    /// <summary>Gets the unique capture ID or zero while there is no open capture to observe.</summary>
    internal long ObservationId => this.ObserveAdmissionVersion() > 0 ? id : 0;

    /// <summary>Gets a value indicating whether any writers can still publish records for this capture.</summary>
    internal bool HasWriters => this.ElapsedWrites.HasPending || (Volatile.Read(ref this.writers) & long.MaxValue) != 0 ||
                                this.details is { HasWriters: true };

    /// <summary>Gets the selected probes after establishing the same arm boundary used for Summary.</summary>
    internal DetailBuffer? Details
    {
        get
        {
            if (this.details is null || this.ObservationId == 0)
                return null;

            var bounds = this.ElapsedBounds;
            this.details.SetBounds(bounds.Start, bounds.End);
            return this.details;
        }
    }

    /// <summary>Gets the live reservation counter shared with this capture for elapsed completions.</summary>
    internal FrameTimingBuffer.PendingWrites ElapsedWrites { get; } = new();

    /// <summary>Gets the fixed elapsed bounds before sampling the work start.</summary>
    internal (long Start, long End) ElapsedBounds
    {
        get
        {
            var boundary = Volatile.Read(ref this.arm)!;
            return (boundary.StartTick, boundary.DeadlineTick ?? long.MaxValue);
        }
    }

    /// <summary>Gets the current progress and any accepted stop.</summary>
    internal FrameTimingCaptureStatus Status
    {
        get
        {
            var request = Volatile.Read(ref this.stop);
            return new(this.StartTick, this.DeadlineTick, request?.Tick, request?.Reason, id, options.Sanitize);
        }
    }

    private long ArmedTick => Volatile.Read(ref this.arm)?.Tick ?? 0;

    private long StartTick => FrameTimingCaptureTicks.Add(this.ArmedTick, this.leadInTicks);

    private long? DeadlineTick => this.durationTicks is { } duration ? FrameTimingCaptureTicks.Add(this.StartTick, duration) : null;

    private long WriteCutoff => Volatile.Read(ref this.stop)?.Tick ?? this.DeadlineTick ?? long.MaxValue;

    /// <summary>Snapshots the active route before the session makes this capture visible.</summary>
    /// <param name="gate">Serializes attachment and route publication.</param>
    /// <param name="state">The last published decision.</param>
    internal void StartRoutes(Lock gate, ReShadeRoute? state)
    {
        this.armedRoute = state;
        this.routes.Start(gate, state);
    }

    /// <summary>Records a transition before cutoff, even when the capture is still in lead-in.</summary>
    /// <param name="tick">The transition clock sample.</param>
    /// <param name="state">The new route.</param>
    internal void RecordRoute(long tick, ReShadeRoute state)
    {
        // A stop can publish while the recorder holds the route gate after sampling this tick.
        if (tick < this.WriteCutoff)
            this.routes.Add(tick, state, this.StartTick);
    }

    /// <summary>Publishes a monotonic arm tick once the capture is attached to its session.</summary>
    internal void Arm()
    {
        if (Volatile.Read(ref this.arm) is null && Volatile.Read(ref this.stop) is null)
        {
            // Only a mutation without a writer could escape this capture's evidence. If one is pending
            // after attachment, check from its completion whether it could have crossed the sampled boundary.
            var controlsWereUnbound = recorder?.HasUnboundControlsChanges == true;
            var tick = this.clock.GetTimestamp();
            var controlsMayBeUnobserved = controlsWereUnbound && recorder?.UnboundControlsChangesCanOverlap(tick) == true;
            var start = FrameTimingCaptureTicks.Add(tick, this.leadInTicks);
            long? deadline = this.durationTicks is { } duration ? FrameTimingCaptureTicks.Add(start, duration) : null;
            Interlocked.CompareExchange(ref this.arm, new(tick, start, deadline, controlsMayBeUnobserved), null);
        }
    }

    /// <summary>Publishes the monitor activity that was already ongoing when this capture armed.</summary>
    /// <param name="session">The session that owns this capture.</param>
    internal void RecordInitialMonitorAnalysis(FrameTimingSession session)
    {
        using var observation = new FrameTimingCaptureObservation(session, this.BeginWrite(mayPublishCadence: false));
        if (observation.Record(FrameTimingSpan.CaptureLiveAnalysisActive))
            Volatile.Write(ref this.initialAnalysisUnpublished, false);
    }

    /// <summary>Observes the admission identity and arms an attached capture before sampling a record.</summary>
    /// <returns>The open capture ID, its negative if stopped, or zero if not armed.</returns>
    internal long ObserveAdmissionVersion()
    {
        if (Volatile.Read(ref this.stop) is not null)
            return -id;

        if (Volatile.Read(ref this.arm) is not null)
            return id;

        // A probe can publish its own arm sample without waiting for the starter. No older sample can
        // overwrite that boundary and include records taken while capture admission was still closed.
        this.Arm();
        return Volatile.Read(ref this.stop) is not null ? -id : Volatile.Read(ref this.arm) is not null ? id : 0;
    }

    /// <summary>Samples a stop after closing local callback publication.</summary>
    /// <param name="reason">The event that requested the stop.</param>
    /// <returns>True if this call established the stop boundary.</returns>
    internal bool RequestStop(FrameTimingCaptureStopReason reason) => this.RequestStop(this.SampleCutoff(), reason);

    /// <summary>Accepts a cutoff or keeps the existing stop. A due deadline takes precedence over a later request.</summary>
    /// <param name="tick">The requested exclusive cutoff on the capture clock.</param>
    /// <param name="reason">The event that requested the stop.</param>
    /// <returns>True if this call established the stop boundary.</returns>
    internal bool RequestStop(long tick, FrameTimingCaptureStopReason reason) =>
        this.RequestStop(tick, reason, CapacityPublication.None);

    /// <summary>Waits for the monotonic deadline or accepted stop, then freezes the capture without waiting for writers.</summary>
    /// <returns>The records and coverage evidence retained at the accepted cutoff.</returns>
    internal async Task<FrameTimingFrozenCapture> FinalizeAsync()
    {
        await this.WaitForStopAsync().ConfigureAwait(false);
        return this.Freeze();
    }

    /// <summary>Finalizes the capture for review unless shutdown has already closed the review slot.</summary>
    /// <returns>The frozen capture, or null when its storage was discarded.</returns>
    internal async Task<FrameTimingFrozenCapture?> FinalizeForReviewAsync()
    {
        await this.WaitForStopAsync().ConfigureAwait(false);
        if (recorder?.IsCaptureReviewClosed != true)
            return this.Freeze();

        // The finalizer can see the accepted stop before its publisher seals the writers.
        // Already admitted writers keep their storage alive without delaying finalization.
        Interlocked.Or(ref this.writers, long.MinValue);
        this.ElapsedWrites.Seal();
        this.details?.Discard();
        Interlocked.Exchange(ref this.storage, null);
        return null;
    }

    /// <summary>Detaches a capture that could not be started or whose finalization failed.</summary>
    internal void Abandon()
    {
        this.RequestStop(FrameTimingCaptureStopReason.Disabled);
        this.details?.Discard();
        Interlocked.Exchange(ref this.storage, null);
    }

    /// <summary>Pins one point publication that can straddle the cutoff.</summary>
    /// <param name="observedPointTick">An already sampled point that may still be published in range.</param>
    /// <param name="mayPublishCadence">Whether this writer can publish a callback entry.</param>
    /// <returns>The possible publication lease, inactive when the record cannot be in range.</returns>
    internal Writer BeginWrite(long? observedPointTick = null, bool mayPublishCadence = true) =>
        this.BeginWrite(observedPointTick, mayPublishCadence, FrameTimingSource.None);

    /// <summary>Pins a cadence entry whose actual clock sample follows admission.</summary>
    /// <param name="source">The callback source whose adjacency may be affected.</param>
    /// <returns>The lease for the pending callback entry, if capture admission is still open.</returns>
    internal Writer BeginCadenceSample(FrameTimingSource source) => this.BeginWrite(null, mayPublishCadence: true, source);

    /// <summary>Takes ownership of a live reservation for a span that started in this capture.</summary>
    /// <param name="endTick">The span's completion tick, sampled after reserving a write.</param>
    /// <returns>A writer for the completion, or an inactive writer if the reservation was released.</returns>
    internal Writer BeginElapsedWrite(long endTick)
    {
        if (endTick < this.WriteCutoff && Volatile.Read(ref this.storage) is { } target)
            return new(this, target, ElapsedWriter);

        this.ElapsedWrites.Release();
        return default;
    }

    private static int CopyCommitted(
        Slot[] slots, FrameTimingRecord[] records, long startTick, long cutoff, bool finalSlotPublishedByStop,
        Span<long> cadenceBounds, out int unread, out bool unknownUnread, out bool unreadNonCadence, out bool controlsCoverageComplete)
    {
        var count = 0;
        unread = 0;
        unknownUnread = false;
        unreadNonCadence = false;
        controlsCoverageComplete = true;
        for (var i = 0; i < records.Length; i++)
        {
            ref var slot = ref slots[i];
            var state = Volatile.Read(ref slot.State);
            if (state != Committed && !(finalSlotPublishedByStop && i == slots.Length - 1))
            {
                unread++;
                if (state == ReservedCadence && (int)slot.Record.Source is var source && source > 0 && source < cadenceBounds.Length)
                    cadenceBounds[source] = Math.Min(cadenceBounds[source], slot.Record.StartTick);
                else if (state == ReservedNonCadence)
                    unreadNonCadence = true;
                else
                    unknownUnread = true;
            }
            else if (slot.Record.Span == FrameTimingSpan.CaptureReplayEntry)
            {
                // Pair by the reserved invocation slot, even for repeated replays of the same snapshot.
                // A delayed freeze can see a return after an earlier stop won the cutoff race.
                var outcome = (FrameTimingOutcome)Volatile.Read(ref slot.ReplayOutcome);
                records[count++] = outcome != FrameTimingOutcome.Unknown && slot.ObservedByTick < cutoff
                                       ? slot.Record with { Outcome = outcome }
                                       : slot.Record;
            }
            else if (slot.Record.StartTick < cutoff && slot.ObservedByTick >= cutoff)
            {
                controlsCoverageComplete = false;
                if (slot.Record is { Span: FrameTimingSpan.CaptureControlsHidden, ControlsWereVisible: true } &&
                    slot.Record.StartTick > startTick)
                {
                    // The successful change proves the previous state was still visible at the pre-change tick.
                    // Keep that observation, not the uncertain closure or its new generation.
                    records[count++] = slot.Record with
                    {
                        Span = FrameTimingSpan.CaptureControlsVisible,
                        ControlsWereVisible = false,
                        ControlsGeneration = 0,
                    };
                }
            }
            else
            {
                records[count++] = slot.Record;
            }
        }

        return count;
    }

    private long SampleCutoff()
    {
        // If this thread pauses after sampling, later completions must not displace
        // the slow calls that were eligible at the sampled tick.
        this.details?.SealSlowCallbacks();
        return this.clock.GetTimestamp();
    }

    private bool RequestStop(
        long tick, FrameTimingCaptureStopReason reason, CapacityPublication publication, long? sampledCapacityTick = null)
    {
        if (Volatile.Read(ref this.arm) is not null && this.DeadlineTick is { } deadline && tick >= deadline)
        {
            tick = deadline;
            reason = FrameTimingCaptureStopReason.Deadline;
        }

        // Extending the cutoff to retain the terminal row may include later entries at the same clock tick,
        // even though the stop closes admission immediately. Preserve the row without claiming full coverage.
        var extendsCapacitySample = sampledCapacityTick is { } sample && tick > sample;
        var accepted = Volatile.Read(ref this.stop) is null &&
                       Interlocked.CompareExchange(ref this.stop, new(tick, reason, publication, extendsCapacitySample), null) is null;
        Interlocked.Or(ref this.writers, long.MinValue);
        this.ElapsedWrites.Seal();
        this.details?.Seal();
        try
        {
            if (accepted && publication != CapacityPublication.None)
                afterCapacityPublication?.Invoke();
        }
        finally
        {
            // Any stopper can wake finalization if the winner was paused after publishing the boundary.
            this.stopped.TrySetResult();
        }

        return accepted;
    }

    private Writer BeginWrite(long? observedPointTick, bool mayPublishCadence, FrameTimingSource source)
    {
        if (this.ObservationId == 0)
            return default;

        if (this.DeadlineTick is { } deadline)
        {
            observedPointTick ??= this.clock.GetTimestamp();
            if (observedPointTick >= deadline)
                return default;
        }

        if (Volatile.Read(ref this.storage) is not { } target)
            return default;

        // Timed preflight already supplied an inclusive lower bound. No extra clock read
        // is needed for untimed writers, which still have a known source and measured start.
        var stamp = source == FrameTimingSource.None ? -1 : target.TryStampCadence(source, observedPointTick ?? this.StartTick);
        var increment = !mayPublishCadence ? NonCadenceWriter : stamp >= 0 ? TrackedCadenceWriter : UntrackedCadenceWriter;
        if (this.TryPinWriter(increment))
            return new(this, target, increment, stamp);

        if (stamp >= 0)
            target.SetCadenceStamp(stamp, 0);
        return default;
    }

    private bool TryPinWriter(long increment)
    {
        if (Interlocked.Add(ref this.writers, increment) > 0)
            return true;

        this.UnpinWriter(increment);
        return false;
    }

    private void UnpinWriter(long increment)
    {
        if (increment == ElapsedWriter)
            this.ElapsedWrites.Release();
        else
            Interlocked.Add(ref this.writers, -increment);
    }

    private async Task WaitForStopAsync()
    {
        while (Volatile.Read(ref this.stop) is null)
        {
            if (this.DeadlineTick is not { } deadline)
            {
                await this.stopped.Task.ConfigureAwait(false);
                break;
            }

            var now = this.clock.GetTimestamp();
            if (now >= deadline)
            {
                this.RequestStop(now, FrameTimingCaptureStopReason.Deadline);
                break;
            }

            using var cancelTimer = new CancellationTokenSource();
            var remaining = this.clock.GetElapsedTime(now, deadline);
            // Task.Delay truncates submillisecond delays to zero. Round up only the wait, not the cutoff.
            var minimumDelay = TimeSpan.FromMilliseconds(1);
            var timer = Task.Delay(remaining < minimumDelay ? minimumDelay : remaining, this.clock, cancelTimer.Token);
            // A scheduling pause while installing a relative timer must not move the monotonic deadline.
            if (this.clock.GetElapsedTime(now, this.clock.GetTimestamp()) < minimumDelay)
                await Task.WhenAny(this.stopped.Task, timer).ConfigureAwait(false);

            cancelTimer.Cancel();
        }
    }

    private FrameTimingFrozenCapture Freeze()
    {
        // The finalizer can see the accepted stop before its publisher seals the writers.
        var request = Volatile.Read(ref this.stop)!;
        // Sample before reading slots. Seeing the flag cleared implies the initial analysis point was committed.
        var analysisUnpublished = Volatile.Read(ref this.initialAnalysisUnpublished);
        var pendingWriters = Interlocked.Or(ref this.writers, long.MinValue) & long.MaxValue;
        // A stalled elapsed sample can hide a completion but cannot alter cadence adjacency.
        var pendingElapsed = this.ElapsedWrites.Seal();
        var pending = pendingElapsed || pendingWriters != 0;
        var target = Interlocked.Exchange(ref this.storage, null)!;
        var cutoff = request.Tick;
        var startTick = Math.Min(this.StartTick, cutoff);
        // Publication writes the Step first, then the GPU link. Read in reverse order so a
        // resolved link always has its matching publication if the Step is still retained.
        var gpu = this.details?.Gpu?.Freeze(startTick, cutoff);
        var callbacks = this.details?.FreezeSlowCallbacks(startTick, cutoff);
        var contributors = this.details?.Freeze(startTick, cutoff);

        // Read the stamps before copying slots. A stamp that disappeared since the seal has
        // already settled; any newly visible stamp from a rejected pin can only widen uncertainty.
        Span<long> cadenceBounds = stackalloc long[SourceCount];
        cadenceBounds.Fill(cutoff);
        if (pendingWriters >= TrackedCadenceWriter && pendingWriters < UntrackedCadenceWriter)
            target.ReadCadenceStamps(cadenceBounds);
        var reservations = target.Reservations;
        var leadInReservations = target.LeadInReservations;
        var records = new FrameTimingRecord[Math.Min(reservations, target.Records.Length)];
        var observed = CopyCommitted(target.Records, records, startTick, cutoff, request.Publication == CapacityPublication.FinalRecord,
                                     cadenceBounds, out var unread, out var unknownUnread, out var unreadNonCadence, out var controlsCoverageComplete);

        var leadIn = ImmutableArray.CreateBuilder<FrameTimingRecord>(Math.Min(leadInReservations, target.LeadInRecords.Length));
        // A transition that straddles a range boundary does not establish the new state within that range.
        // Keep this uncertainty in the qualification evidence, separate from cadence coverage.
        var leadInComplete = controlsCoverageComplete && !pending && !analysisUnpublished && leadInReservations <= target.LeadInRecords.Length &&
                             Volatile.Read(ref this.arm)?.ControlsMayBeUnobserved != true;
        for (var i = 0; i < leadIn.Capacity; i++)
        {
            ref var slot = ref target.LeadInRecords[i];
            if (Volatile.Read(ref slot.State) != Committed)
            {
                leadInComplete = false;
            }
            else if (slot.Record.StartTick < cutoff)
            {
                if (slot.ObservedByTick >= startTick)
                    leadInComplete = false;
                else
                    leadIn.Add(slot.Record);
            }
        }

        var dropped = Math.Max(0, reservations - target.Records.Length);
        var hasLocalizedLoss = dropped == 1 &&
                               (request.Publication == CapacityPublication.FirstLoss || Volatile.Read(ref target.FirstLoss.State) == Committed);
        var cadenceLosses = ImmutableArray<FrameTimingCaptureCadenceLoss>.Empty;
        var nonCadenceLosses = ImmutableArray<FrameTimingRecordLoss>.Empty;
        if (hasLocalizedLoss)
        {
            var lost = target.FirstLoss.Record;
            if (lost.StartTick >= startTick && lost.EndTick < cutoff)
            {
                if (lost.Kind == FrameTimingRecordKind.Cadence)
                    cadenceLosses = [new(lost.Source, lost.StartTick, lost.StartTick)];
                else
                    nonCadenceLosses = [new(lost.StartTick, lost.EndTick)];
            }
        }

        var lossesValidated = !request.ExtendsCapacitySample && (dropped == 0 || hasLocalizedLoss);
        var cadenceReadValidated = lossesValidated && !unknownUnread && pendingWriters < UntrackedCadenceWriter;
        // Only known cadence entries can be ignored when looking for missing returns. The low bits
        // include independent renderer returns, and an unread final slot can outlive its writer.
        var completionReadValidated = cadenceReadValidated && !pendingElapsed && !unreadNonCadence &&
                                      (pendingWriters & (TrackedCadenceWriter - 1)) == 0;
        var cadenceUncertainty = ImmutableArray<FrameTimingCadenceBound>.Empty;
        if (cadenceReadValidated)
        {
            ImmutableArray<FrameTimingCadenceBound>.Builder? bounds = null;
            for (var i = 1; i < cadenceBounds.Length; i++)
            {
                if (cadenceBounds[i] < cutoff)
                    (bounds ??= ImmutableArray.CreateBuilder<FrameTimingCadenceBound>()).Add(new((FrameTimingSource)i, Math.Max(startTick, cadenceBounds[i])));
            }

            if (bounds is not null)
                cadenceUncertainty = bounds.ToImmutable();
        }

        if (observed != records.Length)
            Array.Resize(ref records, observed);

        var summary = FrameTimingCaptureSummary.CreateOwned(
            sessionId, startTick, cutoff, this.clock.TimestampFrequency, target.Records.Length, dropped, unread,
            lossesValidated && unread == 0 && !pending, records, nonCadenceLosses, cadenceLosses,
            cadenceReadValidated, cadenceUncertainty: cadenceUncertainty, completionReadValidated: completionReadValidated,
            routes: this.routes.Read(startTick, cutoff));
        leadIn.Sort(FrameTimingCaptureSummary.CompareRecordTime);
        var armedOptions = this.armedRoute is { } state
                               ? options with { Settings = options.Settings with { Route = state, EffectivePresentationSource = state.Source } }
                               : options;
        return new(armedOptions, request.Reason, summary, this.ArmedTick, leadIn.ToImmutable(), leadInComplete)
        {
            Identity = id,
            Details = contributors,
            SlowCallbacks = callbacks,
            Gpu = gpu,
            DetailView = contributors is null ? null : FrameTimingDetailProjection.Create(contributors, summary),
        };
    }

    /// <summary>Identifies an entry without pinning its storage or keeping a publication in flight.</summary>
    internal readonly record struct Replay(
        FrameTimingActiveCapture? Capture, int Index, long OperationId = 0, FrameTimingSource Source = default, FrameTimingRole Role = default)
    {
        /// <summary>Records the renderer's return when no enclosing span can publish it.</summary>
        /// <param name="outcome">The outcome of this replay invocation.</param>
        /// <param name="detail">The associated contributor entry, if selected.</param>
        internal void CompleteIndependent(FrameTimingOutcome outcome, DetailScope detail = default)
        {
            if (this.Capture is not { } capture)
            {
                detail.End((DetailResult)outcome);
                return;
            }

            var writer = capture.BeginWrite(mayPublishCadence: false);
            try
            {
                using var returning = detail.BeginReturn();
                if (!writer.IsActive)
                    return;

                var tick = capture.clock.GetTimestamp();
                returning.Commit((DetailResult)outcome, sampledTick: tick);
                writer.CompleteReplay(this.Index, tick, outcome);
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    /// <summary>Represents a brief publication, not the duration of a measured operation.</summary>
    internal struct Writer
    {
        private readonly FrameTimingActiveCapture? owner;
        private readonly Storage target;
        private readonly long increment;
        private readonly int cadenceStamp;

        /// <summary>Initializes a new instance of the <see cref="Writer"/> struct for a reserved publication.</summary>
        /// <param name="owner">The capture that admitted this writer.</param>
        /// <param name="target">The storage retained until the writer releases its reservation.</param>
        /// <param name="increment">The writer counter increment to undo, or zero for an elapsed reservation.</param>
        /// <param name="cadenceStamp">The pending cadence timestamp slot, or -1 if none was reserved.</param>
        internal Writer(FrameTimingActiveCapture owner, Storage target, long increment, int cadenceStamp = -1)
        {
            this.owner = owner;
            this.target = target;
            this.increment = increment;
            this.cadenceStamp = cadenceStamp;
        }

        /// <summary>Gets a value indicating whether the writer holds a publication reservation.</summary>
        internal readonly bool IsActive => this.owner is not null;

        /// <summary>Updates the pending cadence time or releases a reservation outside the capture bounds.</summary>
        /// <param name="tick">The actual point timestamp sampled after admission.</param>
        /// <param name="measuredRangeOnly">Whether to exclude points sampled during the lead-in.</param>
        internal void CompletePointSample(long tick, bool measuredRangeOnly)
        {
            if (this.owner is not { } capture)
                return;

            // Cadence and replay entries are not retained during lead-in. Other points can qualify the capture.
            if (tick >= capture.WriteCutoff || (measuredRangeOnly && tick < capture.StartTick))
            {
                this.Dispose();
                return;
            }

            if (this.cadenceStamp >= 0)
                this.target.SetCadenceStamp(this.cadenceStamp, tick);
        }

        /// <summary>Publishes the renderer's return tick before exposing its outcome to the freeze worker.</summary>
        /// <param name="index">The slot reserved for this replay entry.</param>
        /// <param name="tick">The renderer's return tick.</param>
        /// <param name="outcome">The observed result of the renderer call.</param>
        internal readonly void CompleteReplay(int index, long tick, FrameTimingOutcome outcome)
        {
            if (this.owner is null)
                return;

            ref var slot = ref this.target.Records[index];
            slot.ObservedByTick = tick;
            Volatile.Write(ref slot.ReplayOutcome, (int)outcome);
        }

        /// <summary>Appends a timing record or qualifying lead-in evidence.</summary>
        /// <param name="record">The event or completed span to publish.</param>
        /// <param name="captureEvidence">Whether the record can contribute to lead-in qualification.</param>
        /// <param name="controlsObservedByTick">The tick confirming a controls change, or zero for other records.</param>
        /// <returns>True if the record was stored.</returns>
        internal bool Add(in FrameTimingRecord record, bool captureEvidence = false, long controlsObservedByTick = 0) =>
            this.Add(record, out _, captureEvidence, controlsObservedByTick);

        /// <summary>Appends a record and identifies its slot when a renderer return can follow.</summary>
        /// <param name="record">The event or completed span to publish.</param>
        /// <param name="replay">The handle for a stored replay entry, or the default value otherwise.</param>
        /// <param name="captureEvidence">Whether the record can contribute to lead-in qualification.</param>
        /// <param name="controlsObservedByTick">The tick confirming a controls change, or zero for other records.</param>
        /// <returns>True if the record was stored.</returns>
        internal bool Add(in FrameTimingRecord record, out Replay replay, bool captureEvidence = false, long controlsObservedByTick = 0)
        {
            replay = default;
            if (this.owner is not { } capture || record.EndTick >= capture.WriteCutoff)
                return false;

            if (record.StartTick < capture.StartTick)
            {
                // Neither draw activity nor replay-entry points are used for lead-in qualification.
                if (!captureEvidence || record.Span is FrameTimingSpan.CaptureReplayEntry or FrameTimingSpan.CaptureMonitorActivity ||
                    record.StartTick < capture.ArmedTick)
                    return false;

                var leadInIndex = this.target.ReserveLeadIn();
                if (leadInIndex >= this.target.LeadInRecords.Length)
                    return false;

                Commit(ref this.target.LeadInRecords[leadInIndex], record, controlsObservedByTick);
                return true;
            }

            var index = this.target.ReserveRecord();
            if (index >= this.target.Records.Length)
            {
                if (index == this.target.Records.Length)
                {
                    this.target.FirstLoss.Record = record;
                    this.CommitAtCapacity(capture, ref this.target.FirstLoss, record.EndTick, CapacityPublication.FirstLoss);
                }
                else
                {
                    var cutoff = capture.SampleCutoff();
                    this.Dispose();
                    capture.RequestStop(cutoff, FrameTimingCaptureStopReason.Capacity);
                }

                return false;
            }

            ref var slot = ref this.target.Records[index];
            // Publish the immutable row metadata before the capacity clock can stall. Freeze may
            // use its source/tick for cadence without treating the reserved row as committed.
            slot.Record = record;
            slot.ObservedByTick = controlsObservedByTick;
            if (record.Span == FrameTimingSpan.CaptureReplayEntry)
                replay = new(capture, index, record.OperationId);
            Volatile.Write(ref slot.State, record.Kind == FrameTimingRecordKind.Cadence ? ReservedCadence : ReservedNonCadence);
            if (index == this.target.Records.Length - 1)
                this.CommitAtCapacity(capture, ref slot, Math.Max(record.EndTick, controlsObservedByTick), CapacityPublication.FinalRecord);
            else
                Volatile.Write(ref slot.State, Committed);

            return true;
        }

        /// <summary>Releases the writer reservation and any pending cadence timestamp.</summary>
        internal void Dispose()
        {
            if (this.owner is { } owner)
            {
                if (this.cadenceStamp >= 0)
                    this.target.SetCadenceStamp(this.cadenceStamp, 0);
                owner.UnpinWriter(this.increment);
                this = default;
            }
        }

        private static void Commit(ref Slot slot, in FrameTimingRecord record, long controlsObservedByTick = 0)
        {
            slot.Record = record;
            slot.ObservedByTick = controlsObservedByTick;
            Volatile.Write(ref slot.State, Committed);
        }

        private void CommitAtCapacity(
            FrameTimingActiveCapture capture, ref Slot slot, long lastObserved, CapacityPublication publication)
        {
            var sample = capture.SampleCutoff();
            var cutoff = Math.Max(sample, FrameTimingCaptureTicks.Add(lastObserved, 1));

            // The stop CAS publishes the boundary and this slot together. A competing stopper can
            // never see the committed slot without its cutoff, and only other writers are still pending.
            this.Dispose();
            if (!capture.RequestStop(cutoff, FrameTimingCaptureStopReason.Capacity, publication, sample))
                Volatile.Write(ref slot.State, Committed);
        }
    }

    /// <summary>Holds one record and the publication state read by the freeze worker.</summary>
    internal struct Slot
    {
        /// <summary>The row whose contents become visible through <see cref="State"/>.</summary>
        internal FrameTimingRecord Record;

        /// <summary>The controls confirmation or renderer return tick, when available.</summary>
        internal long ObservedByTick;

        /// <summary>The renderer outcome published after its return tick.</summary>
        internal int ReplayOutcome;

        /// <summary>The reservation kind while publication is pending, or the committed state.</summary>
        internal int State;
    }

    /// <summary>Owns the bounded record and lead-in slots shared by writers and the freeze worker.</summary>
    internal sealed class Storage(int capacity)
    {
        private const int StampsPerSource = 8;
        private readonly long[] cadenceStamps = new long[SourceCount * StampsPerSource];
        private Slot firstLoss;
        private int reservations;
        private int leadInReservations;

        /// <summary>Gets the slots reserved for the measured range.</summary>
        internal Slot[] Records { get; } = new Slot[capacity];

        /// <summary>Gets the separate slots for evidence collected before the measured range.</summary>
        internal Slot[] LeadInRecords { get; } = new Slot[4 * 1024];

        /// <summary>Gets the first overflow slot by reference so its state can be published and read atomically.</summary>
        internal ref Slot FirstLoss => ref this.firstLoss;

        /// <summary>Gets the number of measured reservations, including attempts beyond capacity.</summary>
        internal int Reservations => Volatile.Read(ref this.reservations);

        /// <summary>Gets the number of lead-in reservations, including attempts beyond capacity.</summary>
        internal int LeadInReservations => Volatile.Read(ref this.leadInReservations);

        /// <summary>Reserves the next measured record index.</summary>
        /// <returns>The zero-based index, which can exceed the available storage.</returns>
        internal int ReserveRecord() => Interlocked.Increment(ref this.reservations) - 1;

        /// <summary>Reserves the next lead-in evidence index.</summary>
        /// <returns>The zero-based index, which can exceed the available storage.</returns>
        internal int ReserveLeadIn() => Interlocked.Increment(ref this.leadInReservations) - 1;

        /// <summary>Tracks the earliest possible entry time of a pending cadence writer.</summary>
        /// <param name="source">The callback whose next interval may be affected.</param>
        /// <param name="tick">The lower bound for the pending entry.</param>
        /// <returns>The reserved timestamp index, or -1 if the entry cannot be tracked individually.</returns>
        internal int TryStampCadence(FrameTimingSource source, long tick)
        {
            if (tick <= 0 || (int)source <= 0 || (int)source >= SourceCount)
                return -1;

            var first = (int)source * StampsPerSource;
            for (var i = first; i < first + StampsPerSource; i++)
            {
                if (Interlocked.CompareExchange(ref this.cadenceStamps[i], tick, 0) == 0)
                    return i;
            }

            // The packed writer state still tracks any overlapping writer without a timestamp slot.
            return -1;
        }

        /// <summary>Updates or releases a pending callback's timestamp.</summary>
        /// <param name="index">The reserved timestamp index.</param>
        /// <param name="tick">The sampled entry time, or zero to release the slot.</param>
        internal void SetCadenceStamp(int index, long tick) => Volatile.Write(ref this.cadenceStamps[index], tick);

        /// <summary>Limits each source's confirmed coverage to its earliest pending entry.</summary>
        /// <param name="bounds">The current exclusive cutoff for each source, updated in place.</param>
        internal void ReadCadenceStamps(Span<long> bounds)
        {
            for (var i = StampsPerSource; i < this.cadenceStamps.Length; i++)
            {
                var tick = Volatile.Read(ref this.cadenceStamps[i]);
                if (tick != 0)
                {
                    ref var bound = ref bounds[i / StampsPerSource];
                    bound = Math.Min(bound, tick);
                }
            }
        }
    }

    private sealed record ArmBoundary(long Tick, long StartTick, long? DeadlineTick, bool ControlsMayBeUnobserved);

    private sealed record StopRequest(long Tick, FrameTimingCaptureStopReason Reason, CapacityPublication Publication, bool ExtendsCapacitySample);
}
