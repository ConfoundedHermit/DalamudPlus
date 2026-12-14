using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>Tracks buffer ownership and timing bounds for one collection session.</summary>
/// <param name="id">The recorder-assigned session ID.</param>
/// <param name="buffer">The history owned by this session.</param>
internal sealed class FrameTimingSession(long id, FrameTimingBuffer buffer)
{
    // The high bit closes probe admission. The remaining bits count admitted roots and summary readers.
    private long ownership;
    private long startedTick;
    private long openThroughTick;
    private long closedByTick;
    private long operationId;
    private long snapshotId;
    private FrameTimingActiveCapture? capture;
    private int captureAdmissionClosed;

    /// <summary>Gets the ID carried by summaries and snapshot metadata.</summary>
    internal long Id { get; } = id;

    /// <summary>Gets the history protected by the session's ownership count.</summary>
    internal FrameTimingBuffer Buffer { get; } = buffer;

    /// <summary>Gets the independently bounded capture attached to this session.</summary>
    internal FrameTimingActiveCapture? Capture => Volatile.Read(ref this.capture);

    /// <summary>Gets or sets the bounded identity table shared by detailed plugin captures in this session.</summary>
    internal DetailBuffer.OwnerTable? DetailOwners { get; set; }

    /// <summary>Gets a value indicating whether session closure has blocked new captures.</summary>
    internal bool CaptureAdmissionClosed => Volatile.Read(ref this.captureAdmissionClosed) != 0;

    /// <summary>Gets the inclusive session start tick, or zero while it is being initialized.</summary>
    internal long StartedTick => Volatile.Read(ref this.startedTick);

    /// <summary>Gets the sampled bounds on session closure, with zero for unavailable bounds.</summary>
    internal (long OpenThroughTick, long ClosedByTick) CloseBounds
    {
        get
        {
            var closedByTick = Volatile.Read(ref this.closedByTick);
            return closedByTick == 0 ? default : (this.openThroughTick, closedByTick);
        }
    }

    /// <summary>Gets a value indicating whether admission is closed and all owners have released the history.</summary>
    internal bool CanReuseBuffer => Volatile.Read(ref this.ownership) == long.MinValue;

    /// <summary>Publishes a prepared capture for probes and for concurrent session closure.</summary>
    /// <param name="prepared">The unarmed capture to publish.</param>
    /// <returns>Whether capture admission was still open after publication.</returns>
    internal bool TryAttachCapture(FrameTimingActiveCapture prepared)
    {
        if (this.CaptureAdmissionClosed)
            return false;

        this.Buffer.TrackCaptureWrites(prepared.ElapsedWrites);
        Interlocked.Exchange(ref this.capture, prepared);
        return !this.CaptureAdmissionClosed;
    }

    /// <summary>Prevents new captures from arming while leaving the current capture visible to admitted probes.</summary>
    /// <returns>The capture to stop before detaching the session.</returns>
    internal FrameTimingActiveCapture? CloseCaptureAdmission()
    {
        Interlocked.Exchange(ref this.captureAdmissionClosed, 1);
        return this.Capture;
    }

    /// <summary>Initializes the session start tick before probes sample their own timestamps.</summary>
    /// <param name="openedByTick">A known tick within the session, or zero to sample the clock.</param>
    internal void EnsureStarted(long openedByTick = 0)
    {
        if (this.StartedTick == 0)
            Interlocked.CompareExchange(ref this.startedTick, openedByTick == 0 ? this.Buffer.GetTimestamp() : openedByTick, 0);
    }

    /// <summary>Acquires ownership for a root probe while admission is open.</summary>
    /// <returns><c>true</c> if the caller owns a reference that must be released.</returns>
    internal bool TryAdmit()
    {
        if (Interlocked.Increment(ref this.ownership) >= 0)
        {
            this.EnsureStarted();
            return true;
        }

        this.Release();
        return false;
    }

    /// <summary>Pins the history for a summary read. Call under the recorder lifecycle lock.</summary>
    internal void RetainReader() => Interlocked.Increment(ref this.ownership);

    /// <summary>Releases ownership held by a root probe or summary reader.</summary>
    internal void Release() => Interlocked.Decrement(ref this.ownership);

    /// <summary>Closes probe admission and publishes the sampled closure bounds.</summary>
    /// <param name="openThroughTick">A tick when admission was known open, or zero if unconfirmed.</param>
    internal void Close(long openThroughTick)
    {
        // A session can close immediately after publication, before its start tick is initialized.
        this.EnsureStarted(openThroughTick);
        var closedByTick = this.Buffer.GetTimestamp();
        if (Interlocked.Or(ref this.ownership, long.MinValue) >= 0)
        {
            this.openThroughTick = openThroughTick;
            // Publish the closed bound last so readers can see both samples together.
            Volatile.Write(ref this.closedByTick, closedByTick);
        }
    }

    /// <summary>Allocates the next session-local operation ID.</summary>
    /// <returns>The ID shared by related records from one root operation.</returns>
    internal long NextOperationId() => Interlocked.Increment(ref this.operationId);

    /// <summary>Allocates the next session-local snapshot ID.</summary>
    /// <returns>The ID shared by publication and replay records for one snapshot.</returns>
    internal long NextSnapshotId() => Interlocked.Increment(ref this.snapshotId);

    /// <summary>Samples a span start with a consistent capture identity.</summary>
    /// <param name="target">The live reservation counter and optional capture for completion.</param>
    /// <param name="cadenceCapture">The capture that received the preceding cadence event, if any.</param>
    /// <param name="cadenceTick">The original cadence sample for a named callback, if any.</param>
    /// <returns>The timestamp for the measured entry.</returns>
    internal long SampleCaptureEntry(out ElapsedTarget target, FrameTimingActiveCapture? cadenceCapture = null, long? cadenceTick = null)
    {
        var live = new ElapsedTarget(this.Buffer.LiveWrites, null);
        while (true)
        {
            var observed = this.Capture;
            var candidate = live;
            var bounds = (Start: 0L, End: long.MaxValue);
            if (observed?.ObserveAdmissionVersion() > 0)
            {
                bounds = observed.ElapsedBounds;
                candidate = new(observed.ElapsedWrites, observed, observed != cadenceCapture ? cadenceTick : null);
            }

            // Resolve capture state before the clock. Both paths perform the same local
            // range check to exclude lead-in and deadline crossings from pending writes.
            var tick = this.Buffer.GetTimestamp();
            // A newly attached capture could include this span, so verify attachment. A stop on the
            // same capture cannot include a span that has not started its measured work yet.
            if (this.Capture == observed)
            {
                target = tick >= bounds.Start && tick < bounds.End ? candidate : live;
                return tick;
            }
        }
    }

    /// <summary>Pins an entry or point through clock sampling and publication.</summary>
    /// <param name="cadenceSource">The source of a cadence sample, or None for another point.</param>
    /// <param name="tick">The timestamp sampled with a consistent capture identity.</param>
    /// <param name="capture">The capture that observed the sampled entry, if any.</param>
    /// <returns>A publication lease that the caller must release.</returns>
    internal FrameTimingActiveCapture.Writer SampleCapturePoint(FrameTimingSource cadenceSource, out long tick, out FrameTimingActiveCapture? capture)
    {
        while (true)
        {
            var observed = this.Capture;
            var version = observed?.ObserveAdmissionVersion() ?? 0;
            var writer = version <= 0 ? default :
                         cadenceSource == FrameTimingSource.None ? observed!.BeginWrite(mayPublishCadence: false) : observed!.BeginCadenceSample(cadenceSource);
            try
            {
                tick = this.Buffer.GetTimestamp();
            }
            catch
            {
                writer.Dispose();
                throw;
            }

            if (writer.IsActive)
            {
                // Keep the original live tick even if the sample proves this row cannot enter the capture.
                writer.CompletePointSample(tick, cadenceSource != FrameTimingSource.None);
                capture = writer.IsActive ? observed : null;
                return writer;
            }

            if (this.Capture == observed && (observed?.ObserveAdmissionVersion() ?? 0) == version)
            {
                capture = null;
                return default;
            }

            // No capture was pinned while the admission changed around the sample. Repeat the sample rather
            // than assigning a callback to a capture whose admission at its timestamp is unknown.
        }
    }

    /// <summary>Identifies the history observing a completion without holding a writer across work.</summary>
    internal readonly record struct ElapsedTarget(
        FrameTimingBuffer.PendingWrites Writes, FrameTimingActiveCapture? Capture, long? CadenceBeforeCaptureTick = null);
}
