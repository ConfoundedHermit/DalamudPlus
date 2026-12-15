using System;

namespace Dalamud.Utility.Timing;

/// <summary>Owner-only D3D11 operations on one immediate context. A slot owns one disjoint interval and two timestamps.</summary>
internal interface IFrameTimingGpuQueries
{
    /// <summary>Creates the queries if necessary and issues the first marker.</summary>
    /// <param name="slot">The reserved query set.</param>
    /// <returns>Pending on successful issue, otherwise a failure status.</returns>
    FrameTimingGpuStatus Begin(int slot);

    /// <summary>Issues the last timestamp and closes the disjoint interval.</summary>
    /// <param name="slot">The issuing query set.</param>
    void End(int slot);

    /// <summary>Checks the result once without submitting or waiting for GPU work.</summary>
    /// <param name="slot">The pending query set.</param>
    /// <param name="start">The first GPU timestamp on success.</param>
    /// <param name="end">The last GPU timestamp on success.</param>
    /// <param name="frequency">The frequency reported by the disjoint query.</param>
    /// <returns>The observed status.</returns>
    FrameTimingGpuStatus Poll(int slot, out ulong start, out ulong end, out ulong frequency);

    /// <summary>Releases the native queries at an owner-controlled point.</summary>
    /// <param name="slot">The retired query set.</param>
    void Release(int slot);
}

/// <summary>Balances a sampled GPU range even when the CPU operation unwinds.</summary>
internal readonly struct FrameTimingGpuScope(FrameTimingGpuPool pool, long token) : IDisposable
{
    /// <inheritdoc/>
    public void Dispose() => pool?.End(token);
}

/// <summary>
/// Owned by one renderer. Only Invalidate and DeviceLost may run outside the existing graphics
/// guards. A revoked or expired query is released, never reassigned to another submission.
/// </summary>
internal sealed class FrameTimingGpuPool(IFrameTimingGpuQueries queries, int sampleStride = 8) : IDisposable
{
    /// <summary>Maximum number of query sets on this context.</summary>
    internal const int Capacity = 16;

    private const int PollBudget = 2;
    private static readonly DetailPhase[] Ranges =
    [
        DetailPhase.MainReplay, DetailPhase.LayerDraw, DetailPhase.CustomCallback, DetailPhase.CompositeLayer,
        DetailPhase.UnmapGeometry, DetailPhase.Blur, DetailPhase.ViewportCopy,
    ];

    private readonly Slot[] slots = new Slot[Capacity];
    private volatile FrameTimingGpuGeneration generation = new();
    private volatile FrameTimingGpuBuffer? capture;
    private volatile bool lost;
    private bool unsupported;
    private int nextPoll;
    private int active = -1;
    private long token;
    private int opportunity = -1;
    private int rotation = -1;
    private bool sampled;
    private int callbackCount;
    private int nextCallback;

    /// <inheritdoc/>
    public void Dispose()
    {
        this.Invalidate();
        this.ReleaseAll();
    }

    /// <summary>Revokes all pending associations before resize waits for graphics ownership.</summary>
    internal void Invalidate() => this.Revoke(false);

    /// <summary>Stops issuing and accepting results on a lost device.</summary>
    internal void DeviceLost()
    {
        this.lost = true;
        this.Revoke(true);
    }

    /// <summary>Polls older submissions at a later safe point under existing graphics ownership.</summary>
    /// <param name="enabled">Whether a GPU capture is armed at this safe point.</param>
    internal void Poll(bool enabled = true)
    {
        if (this.active >= 0)
            return;

        if (!enabled)
        {
            if (this.capture is not null)
                this.ReleaseAll();
            return;
        }

        if (this.capture is { IsOpen: false } || this.generation.Invalidation != 0)
        {
            this.ReleaseAll();
            if (this.lost)
                return;

            if (this.generation.Invalidation != 0)
                this.generation = new();
        }

        // A replay with no callbacks must not reset the position chosen during Step.
        if (this.callbackCount > 0 && this.nextCallback >= this.callbackCount)
            this.nextCallback = 0;
        this.callbackCount = 0;

        if (++this.opportunity == sampleStride)
        {
            this.opportunity = 0;
            this.rotation = (this.rotation + 1) % Ranges.Length;
            this.sampled = false;
        }

        if (this.capture is not { } buffer)
            return;

        var budget = PollBudget;
        for (var i = 0; i < Capacity; i++)
        {
            var index = this.nextPoll;
            this.nextPoll = (index + 1) % Capacity;
            ref var slot = ref this.slots[index];
            if (slot.Id == 0)
                continue;

            this.PollOne(buffer, index);
            if (--budget == 0)
                break;
        }
    }

    /// <summary>Attempts one selected range without nesting disjoint intervals or waiting for a free set.</summary>
    /// <param name="phase">The CPU boundary.</param>
    /// <param name="pass">The renderer path actually executing.</param>
    /// <param name="operation">The invocation that submits the commands.</param>
    /// <returns>A scope to close around just this command range.</returns>
    internal FrameTimingGpuScope Begin(DetailPhase phase, DetailPass pass, in DetailScope operation)
    {
        if (this.active >= 0 || this.lost || this.opportunity < 0)
            return default;

        // Give each range three adjacent opportunities in its turn to avoid phase locking
        // to Step versus Render or to the first of two replays. Never sample nested commands.
        if (sampleStride > 1 && (this.opportunity >= 3 || (this.rotation >= 0 && Ranges[this.rotation] != phase)))
            return default;

        // Count later callbacks even after sampling so a background overlay cannot
        // monopolize every callback turn when another overlay follows it.
        var rotateCallback = sampleStride > 1 && phase == DetailPhase.CustomCallback;
        if (rotateCallback && this.callbackCount++ != this.nextCallback)
            return default;

        if (this.sampled || operation.Cursor.Buffer?.Gpu is not { IsOpen: true } buffer ||
            (this.capture is not null && this.capture != buffer))
            return default;

        this.capture = buffer;
        this.sampled = true;
        if (rotateCallback)
            this.nextCallback++;

        var id = buffer.Begin(this.generation, operation.Cursor, phase, pass, out var expires);
        if (id == 0)
            return default;

        if (this.unsupported)
        {
            buffer.Observe(id, buffer.Now, FrameTimingGpuStatus.Unsupported);
            return default;
        }

        for (var i = 0; i < Capacity; i++)
        {
            ref var slot = ref this.slots[i];
            if (slot.Id != 0)
                continue;

            slot = new(id, expires, true);
            this.active = i;
            FrameTimingGpuStatus status;
            try
            {
                status = queries.Begin(i);
            }
            catch (Exception)
            {
                status = FrameTimingGpuStatus.Failed;
            }

            if (status == FrameTimingGpuStatus.Pending)
                return new(this, ++this.token);

            this.active = -1;
            buffer.Observe(id, buffer.Now, status);
            this.CheckFailure(status);
            this.Release(i);
            return default;
        }

        buffer.Observe(id, buffer.Now, FrameTimingGpuStatus.Skipped);
        return default;
    }

    /// <summary>Closes an issued range once. Even an invalidated interval must be balanced by its owner.</summary>
    /// <param name="scope">The token of the outermost sampled command.</param>
    internal void End(long scope)
    {
        var index = this.active;
        if (index < 0 || this.token != scope || this.capture is not { } buffer)
            return;

        ref var slot = ref this.slots[index];
        try
        {
            queries.End(index);
            var tick = buffer.Now;
            if (buffer.Accepts(this.generation, tick) && tick < slot.Expires)
                buffer.End(slot.Id, tick);
            else
                this.Release(index);
        }
        catch (Exception)
        {
            buffer.Observe(slot.Id, buffer.Now, FrameTimingGpuStatus.Failed);
            this.Release(index);
        }
        finally
        {
            this.active = -1;
        }
    }

    private void PollOne(FrameTimingGpuBuffer buffer, int index)
    {
        ref var slot = ref this.slots[index];
        FrameTimingGpuStatus status;
        ulong start = 0, end = 0, frequency = 0;
        var before = buffer.Now;
        if (!buffer.Accepts(this.generation, before) || before >= slot.Expires)
        {
            this.Release(index);
            return;
        }

        buffer.BeginPoll(slot.Id, before);
        try
        {
            status = queries.Poll(index, out start, out end, out frequency);
        }
        catch (Exception)
        {
            status = FrameTimingGpuStatus.Failed;
        }

        var tick = buffer.Now;
        if (status == FrameTimingGpuStatus.Completed && (end <= start || frequency == 0))
            status = FrameTimingGpuStatus.Disjoint;
        if (buffer.Accepts(this.generation, tick) && tick < slot.Expires)
        {
            if (buffer.Observe(slot.Id, tick, status, true, start, end, frequency))
                return;

            if (status == FrameTimingGpuStatus.Completed)
            {
                slot = new(0, 0, true);
                return;
            }
        }

        this.CheckFailure(status);
        this.Release(index);
    }

    private void CheckFailure(FrameTimingGpuStatus status)
    {
        if (status == FrameTimingGpuStatus.DeviceLost)
            this.DeviceLost();
        if (status == FrameTimingGpuStatus.Unsupported)
            this.unsupported = true;
    }

    private void Revoke(bool deviceLost)
    {
        var generation = this.generation;
        // A sealed capture can still be freezing. Never backdate invalidation into its range.
        var tick = this.capture?.Now ?? long.MaxValue;
        generation.Invalidate(Math.Max(1, tick), deviceLost);
    }

    private void ReleaseAll()
    {
        for (var i = 0; i < Capacity; i++)
            this.Release(i);

        this.capture = null;
        this.active = -1;
        this.sampled = false;
        this.rotation = -1;
        this.opportunity = -1;
        this.callbackCount = 0;
        this.nextCallback = 0;
    }

    private void Release(int index)
    {
        if (!this.slots[index].Allocated)
            return;

        this.slots[index] = default;
        try
        {
            queries.Release(index);
        }
        catch (Exception)
        {
            // A diagnostic failure must not abort a resize, render or teardown.
        }
    }

    private readonly record struct Slot(int Id, long Expires, bool Allocated);
}
