using System;

namespace Dalamud.Utility.Timing;

/// <summary>Holds a short, nonblocking publication lease across an observed controls transition.</summary>
internal struct FrameTimingCaptureObservation(FrameTimingSession session, FrameTimingActiveCapture.Writer writer) : IDisposable
{
    /// <summary>Gets a value indicating whether a capture may receive the observation.</summary>
    internal readonly bool IsActive => writer.IsActive;

    /// <summary>Releases the publication lease.</summary>
    public void Dispose() => writer.Dispose();

    /// <summary>Samples the recorder's clock for an active observation.</summary>
    /// <returns>The sampled tick, or zero if inactive.</returns>
    internal readonly long SampleTick() => this.IsActive ? session.Buffer.GetTimestamp() : 0;

    /// <summary>Samples renderer entry and releases a lease that cannot publish in the measured range.</summary>
    /// <returns>The original entry tick for live timing even if it falls outside the capture.</returns>
    internal long SampleReplayEntryTick()
    {
        var tick = this.SampleTick();
        writer.CompletePointSample(tick, measuredRangeOnly: true);
        return tick;
    }

    /// <summary>Records the ordered visibility transition, retaining its clock uncertainty for qualification.</summary>
    /// <param name="point">The new visibility state.</param>
    /// <param name="generation">The generation installed by the successful mutation.</param>
    /// <param name="beforeTick">The tick sampled before the successful mutation.</param>
    /// <param name="controlsWereVisible">Whether the previous aggregate state was known visible.</param>
    internal void RecordControlsTransition(FrameTimingSpan point, long generation, long beforeTick, bool controlsWereVisible)
    {
        if (!this.IsActive)
            return;

        var observedBy = this.SampleTick();
        // Anchor the record at the earlier bound so a post-cutoff confirmation cannot erase a possible change.
        writer.Add(new(session.NextOperationId(), beforeTick, beforeTick, Environment.CurrentManagedThreadId,
                       FrameTimingSource.None, point, FrameTimingRecordKind.Point,
                       ControlsWereVisible: controlsWereVisible, ControlsGeneration: generation), captureEvidence: true, controlsObservedByTick: observedBy);
    }

    /// <summary>Records a single evidence point from this observation.</summary>
    /// <param name="point">The observed transition or activity.</param>
    /// <param name="snapshot">The replayed snapshot, when known.</param>
    /// <param name="observedTick">A timestamp already sampled while this observation was held, when available.</param>
    /// <returns>Whether the capture retained the event.</returns>
    internal bool Record(FrameTimingSpan point, FrameTimingSnapshot snapshot = default, long? observedTick = null)
        => this.Record(point, snapshot, observedTick, 0, out _);

    /// <summary>Publishes a renderer entry that can be completed independently of the parent probe.</summary>
    /// <param name="snapshot">The snapshot passed to the renderer.</param>
    /// <param name="tick">The clock tick sampled at renderer entry.</param>
    /// <param name="render">The enclosing render probe, used to link the entry to a parent in the same session.</param>
    /// <returns>The handle for recording the renderer's return, or a default handle if the entry was not retained.</returns>
    internal FrameTimingActiveCapture.Replay RecordReplay(FrameTimingSnapshot snapshot, long tick, FrameTimingProbe render)
    {
        if (!this.IsActive)
            return default;

        var parent = render.OperationIdFor(session);
        var (source, role) = parent == 0 ? default : render.ReplayAttribution;
        this.Record(FrameTimingSpan.CaptureReplayEntry, snapshot, tick, parent, out var replay, source);
        return replay with { Source = source, Role = role };
    }

    private bool Record(
        FrameTimingSpan point, FrameTimingSnapshot snapshot, long? observedTick, long parentId,
        out FrameTimingActiveCapture.Replay replay, FrameTimingSource source = default)
    {
        replay = default;
        if (!this.IsActive)
            return false;

        var tick = observedTick ?? session.Buffer.GetTimestamp();
        var known = snapshot.SessionId == session.Id && snapshot.Id > 0 && snapshot.RenderedTick <= tick;
        return writer.Add(new(session.NextOperationId(), tick, tick, Environment.CurrentManagedThreadId,
                              source, point, FrameTimingRecordKind.Point,
                              SnapshotId: known ? snapshot.Id : null,
                              SnapshotAgeTicks: known ? tick - snapshot.RenderedTick : null,
                              HasCaptureControls: snapshot.HasCaptureControls, ReplayParentId: parentId), out replay, captureEvidence: true);
    }
}
