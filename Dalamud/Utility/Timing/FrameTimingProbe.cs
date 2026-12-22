namespace Dalamud.Utility.Timing;

/// <summary>A synchronous measurement tied to the session that admitted the root operation.</summary>
internal readonly ref struct FrameTimingProbe
{
    private readonly FrameTimingSession session;
    private readonly long operationId;
    private readonly FrameTimingSource source;
    private readonly FrameTimingRole role;
    private readonly FrameTimingSpan span;
    private readonly long startTick;
    private readonly int threadId;
    private readonly ref Admission admission;
    private readonly bool isRoot;
    private readonly FrameTimingSession.ElapsedTarget elapsed;
    private readonly DetailScope detail;

    /// <summary>Initializes a new instance of the <see cref="FrameTimingProbe"/> struct.</summary>
    /// <param name="session">The session that owns the measurement.</param>
    /// <param name="operationId">The ID shared by the root and its children.</param>
    /// <param name="source">The callback source, if any.</param>
    /// <param name="span">The phase being measured.</param>
    /// <param name="startTick">The sampled entry tick for this phase.</param>
    /// <param name="threadId">The managed thread that entered the root operation.</param>
    /// <param name="admission">The caller-local admission shared with this operation.</param>
    /// <param name="isRoot">Whether this probe releases session ownership when ended.</param>
    /// <param name="elapsed">The reservation target selected at the start of the measured work.</param>
    /// <param name="detail">The independently committed entry, if selected.</param>
    /// <param name="role">Listener role inherited from the root callback.</param>
    internal FrameTimingProbe(
        FrameTimingSession session,
        long operationId,
        FrameTimingSource source,
        FrameTimingSpan span,
        long startTick,
        int threadId,
        ref Admission admission,
        bool isRoot,
        FrameTimingSession.ElapsedTarget elapsed,
        DetailScope detail = default,
        FrameTimingRole role = default)
    {
        this.session = session;
        this.operationId = operationId;
        this.source = source;
        this.role = role;
        this.span = span;
        this.startTick = startTick;
        this.threadId = threadId;
        this.admission = ref admission;
        this.isRoot = isRoot;
        this.elapsed = elapsed;
        this.detail = detail;
    }

    /// <summary>Gets the ID of the staged or recording capture that can observe point events here.</summary>
    internal long CaptureObservationId => this.IsActive ? this.session.Capture?.ObservationId ?? 0 : 0;

    /// <summary>Gets the optional GPU evidence for the capture that admitted this operation.</summary>
    internal FrameTimingGpuBuffer? Gpu => this.detail.Cursor.Buffer?.Gpu;

    /// <summary>Gets the source and role associated with the active renderer invocation.</summary>
    internal (FrameTimingSource Source, FrameTimingRole Role) ReplayAttribution =>
        this.IsActive && this.source >= FrameTimingSource.DxgiPresent ? (this.source, this.role) : default;

    private bool IsActive => this.session is not null &&
                             this.admission.Session == this.session && this.admission.OperationId == this.operationId;

    /// <summary>Starts a child measurement that must end before the root releases admission.</summary>
    /// <param name="child">The child phase to measure.</param>
    /// <returns>An active child probe, or a default probe when the parent is inactive.</returns>
    internal FrameTimingProbe Begin(FrameTimingSpan child)
    {
        if (!this.IsActive)
            return default;

        var detail = FrameTimingDetail.BeginSpan(this.session, child, this.source, this.operationId, this.role);
        var start = this.session.SampleCaptureEntry(out var elapsed);
        return new(this.session, this.operationId, this.source, child, start, this.threadId, ref this.admission, false, elapsed, detail, this.role);
    }

    /// <summary>Samples renderer entry for a same-session snapshot without starting the measured draw.</summary>
    /// <param name="snapshot">The snapshot about to be replayed.</param>
    /// <returns>The entry sample, or zero when no replay age can be recorded.</returns>
    internal long SampleReplayEntryTick(FrameTimingSnapshot snapshot) =>
        this.IsActive && snapshot.Id > 0 && snapshot.SessionId == this.session.Id ? this.session.Buffer.GetTimestamp() : 0;

    /// <summary>Gets the enclosing operation only for an entry in the same session.</summary>
    /// <param name="owner">The session recording the entry.</param>
    /// <returns>The operation ID, or zero if the probe is inactive or belongs to another session.</returns>
    internal long OperationIdFor(FrameTimingSession owner) => this.IsActive && this.session == owner ? this.operationId : 0;

    /// <summary>Completes the independent capture point even when the renderer had no live parent.</summary>
    /// <param name="entry">The captured entry for this invocation, or the default value if none was recorded.</param>
    /// <param name="snapshot">The UI snapshot passed to the renderer.</param>
    /// <param name="entryTick">The renderer-entry tick for snapshot age, or zero to use the elapsed start.</param>
    /// <param name="outcome">The result of the renderer call.</param>
    /// <param name="detail">The contributor entry for this renderer invocation.</param>
    internal void EndReplay(
        FrameTimingActiveCapture.Replay entry, FrameTimingSnapshot snapshot, long entryTick, FrameTimingOutcome outcome, DetailScope detail = default)
    {
        var paired = entry.Capture is not null && entry.Capture == this.elapsed.Capture && this.IsActive;
        if (!paired)
        {
            entry.CompleteIndependent(outcome, detail);
            this.End(outcome, FrameTimingTarget.Display, snapshot: snapshot, snapshotAgeSampleTick: entryTick);
            return;
        }

        this.EndCore(outcome, FrameTimingTarget.Display, null, snapshot, entryTick, entry.Index, detail);
    }

    /// <summary>Completes the measurement and releases admission for a root probe.</summary>
    /// <remarks>Completing any copy of the root makes its copies and children inactive.</remarks>
    /// <param name="outcome">The result of the measured operation.</param>
    /// <param name="target">The presentation target classification, when available.</param>
    /// <param name="nativeStatus">The native return status, when available.</param>
    /// <param name="snapshot">The replayed snapshot. Replay metadata is recorded only for a snapshot from this session.</param>
    /// <param name="snapshotAgeSampleTick">The renderer-entry tick, or zero to use the start of this measurement.</param>
    /// <returns>The sampled end tick, or zero when the probe is inactive.</returns>
    internal long End(
        FrameTimingOutcome outcome = FrameTimingOutcome.Completed,
        FrameTimingTarget target = FrameTimingTarget.Unknown,
        int? nativeStatus = null,
        FrameTimingSnapshot snapshot = default,
        long snapshotAgeSampleTick = 0) =>
        this.EndCore(outcome, target, nativeStatus, snapshot, snapshotAgeSampleTick, -1, this.detail);

    /// <summary>Associates a finalized UI frame with a session-local snapshot ID.</summary>
    /// <param name="renderedTick">The UI finalization tick, or zero when unavailable.</param>
    /// <returns>The snapshot metadata, or a default value when the probe or finalization tick is unavailable.</returns>
    internal FrameTimingSnapshot CreateSnapshot(long renderedTick) =>
        this.IsActive && renderedTick > 0 ? new(this.session.Id, this.session.NextSnapshotId(), renderedTick) : default;

    /// <summary>Records snapshot publication under the caller's snapshot write lock.</summary>
    /// <param name="snapshot">The metadata stored with the published draw data.</param>
    internal void RecordPublication(FrameTimingSnapshot snapshot)
    {
        if (!this.IsActive || snapshot.Id == 0)
            return;

        this.detail.Publish(snapshot);
        this.WritePoint(this.span, FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, FrameTimingTarget.Unknown, snapshot.Id);
    }

    /// <summary>Records a point event within the measured operation.</summary>
    /// <param name="point">The event being recorded.</param>
    /// <param name="target">The presentation target classification, when available.</param>
    internal void RecordPoint(FrameTimingSpan point, FrameTimingTarget target = FrameTimingTarget.Unknown)
    {
        if (!this.IsActive)
            return;

        this.WritePoint(point, FrameTimingRecordKind.Point, FrameTimingOutcome.Unknown, target, null);
    }

    /// <summary>Measures a point needed for closed-window qualification without adding it to live history.</summary>
    /// <param name="point">The capture evidence boundary.</param>
    /// <param name="snapshot">The snapshot being observed, when available.</param>
    /// <param name="controlsClosedTick">The hidden continuity tick for a verified publication.</param>
    /// <param name="expectedCaptureId">The capture to receive the point, or zero for the current capture.</param>
    /// <param name="controlsGeneration">The generation of the visibility sample, if any.</param>
    /// <returns>Whether the capture retained the point.</returns>
    internal bool RecordCapturePoint(
        FrameTimingSpan point, FrameTimingSnapshot snapshot = default, long? controlsClosedTick = null, long expectedCaptureId = 0,
        long controlsGeneration = 0)
    {
        var writer = this.BeginCapturePointWrite(expectedCaptureId);
        try
        {
            if (!writer.IsActive)
                return false;

            var tick = this.session.Buffer.GetTimestamp();
            var known = snapshot.SessionId == this.session.Id && snapshot.Id > 0 && snapshot.RenderedTick <= tick;
            return writer.Add(new(
                this.operationId, tick, tick, this.threadId, this.source, point, FrameTimingRecordKind.Point,
                SnapshotId: known ? snapshot.Id : null,
                SnapshotAgeTicks: known ? tick - snapshot.RenderedTick : null,
                ControlsClosedTick: controlsClosedTick,
                HasCaptureControls: snapshot.HasCaptureControls,
                ControlsGeneration: controlsGeneration), captureEvidence: true);
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>Samples a visible-controls point while accounting for its publication through a concurrent cutoff.</summary>
    /// <param name="controls">The visibility tracker to sample.</param>
    /// <param name="expectedState">The visible state read at the beginning of the build.</param>
    /// <param name="expectedCaptureId">The capture to receive the point.</param>
    /// <returns>Whether the capture retained the observation.</returns>
    internal bool RecordVisibleControls(FrameTimingCaptureControls controls, long expectedState, long expectedCaptureId)
    {
        var writer = this.BeginCapturePointWrite(expectedCaptureId);
        try
        {
            if (!writer.IsActive)
                return false;

            // The initial read is only a candidate. Freeze must see a possible publication before we
            // sample the clock and confirm that the visible generation has not changed.
            var tick = this.session.Buffer.GetTimestamp();
            return controls.State == expectedState && writer.Add(new(
                this.operationId, tick, tick, this.threadId, this.source, FrameTimingSpan.CaptureControlsVisible, FrameTimingRecordKind.Point,
                ControlsGeneration: FrameTimingCaptureControls.GetGeneration(expectedState)), captureEvidence: true);
        }
        finally
        {
            writer.Dispose();
        }
    }

    private long EndCore(
        FrameTimingOutcome outcome, FrameTimingTarget target, int? nativeStatus, FrameTimingSnapshot snapshot,
        long snapshotAgeSampleTick, int replayIndex, in DetailScope contributor)
    {
        if (!this.IsActive)
            return 0;

        if (this.isRoot)
            this.admission = default;

        try
        {
            FrameTimingActiveCapture.Writer writer;
            long sequence;
            long stop;
            // The Summary append can seal both histories at capacity. Publish the same sampled
            // completion to the contributor first, with uncertainty visible during the sample.
            using (var returning = contributor.BeginReturn())
            {
                writer = this.session.Buffer.SampleElapsedEnd(this.elapsed, out sequence, out stop);
                returning.Commit((DetailResult)outcome, sampledTick: stop);
            }

            var ageTick = this.span == FrameTimingSpan.MainReplay && snapshotAgeSampleTick > 0 && snapshotAgeSampleTick < this.startTick
                              ? snapshotAgeSampleTick
                              : this.startTick;
            var knownSnapshot = snapshot.Id > 0 && snapshot.SessionId == this.session.Id && snapshot.RenderedTick <= ageTick;
            var record = new FrameTimingRecord(
                this.operationId,
                this.startTick,
                stop,
                this.threadId,
                this.source,
                this.span,
                FrameTimingRecordKind.Elapsed,
                outcome,
                target,
                nativeStatus,
                knownSnapshot ? snapshot.Id : null,
                knownSnapshot ? ageTick - snapshot.RenderedTick : null,
                SnapshotAgeSampleTick: knownSnapshot && ageTick != this.startTick ? ageTick : 0,
                CadenceBeforeCaptureTick: this.elapsed.CadenceBeforeCaptureTick,
                Role: this.role);
            try
            {
                if (replayIndex >= 0)
                    writer.CompleteReplay(replayIndex, stop, outcome);
                writer.Add(record);
            }
            finally
            {
                writer.Dispose();
            }

            this.session.Buffer.Write(sequence, record);
            return stop;
        }
        finally
        {
            if (this.isRoot)
                this.session.Release();
        }
    }

    private FrameTimingActiveCapture.Writer BeginCapturePointWrite(long expectedCaptureId) =>
        this.IsActive && this.session.Capture is { } capture && (expectedCaptureId == 0 || capture.ObservationId == expectedCaptureId)
            ? capture.BeginWrite(mayPublishCadence: false)
            : default;

    private void WritePoint(
        FrameTimingSpan point, FrameTimingRecordKind kind, FrameTimingOutcome outcome, FrameTimingTarget target, long? snapshotId)
    {
        var sequence = this.session.Buffer.ReserveWrite();
        var writer = this.session.SampleCapturePoint(FrameTimingSource.None, out var tick, out _);
        var record = new FrameTimingRecord(
            this.operationId, tick, tick, this.threadId, this.source, point, kind, outcome, target, SnapshotId: snapshotId, Role: this.role);
        writer.Add(record);
        writer.Dispose();
        this.session.Buffer.Write(sequence, record);
    }

    /// <summary>Caller-local admission shared by the root and its child measurements.</summary>
    internal readonly record struct Admission(FrameTimingSession Session, long OperationId);
}
