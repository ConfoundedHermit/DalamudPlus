using System;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>
/// A rolling history of paired entries. Open slots survive wraparound, including carry-in from
/// the lead-in. The producer only pins storage while publishing one marker. Cutoff never waits.
/// </summary>
internal sealed class DetailBuffer(
    DetailGroup groups, long captureId, long sessionId, TimeProvider clock, int capacity, DetailBuffer.OwnerTable? owners = null,
    bool gpuTiming = false, int slowCallbackCapacity = SlowCallbackTable.DefaultCapacity)
{
    /// <summary>The maximum number of invocation slots per capture.</summary>
    internal const int Capacity = 640 * 1024;

    /// <summary>The maximum number of distinct plugin loads tracked per session.</summary>
    internal const int MaxOwners = 512;

    private const long Reserved = long.MinValue;
    private const long Returning = 1L << 62;
    private static long nextId;
    private readonly OwnerTable? owners = owners ?? ((groups & DetailGroup.Plugins) == 0 ? null : new());
    private SlowCallbackTable? callbacks = (groups & DetailGroup.Plugins) == 0 ? null : new(slowCallbackCapacity);
    private Slot[]? slots = new Slot[capacity];
    private long start;
    private long deadline = long.MaxValue;
    private long position;
    private long dropped;
    private long evicted;
    private long lastEviction;
    private long unmapped;
    private int writers;
    private int uncertain;

    /// <summary>Gets the identity used to match submissions to this capture.</summary>
    internal long CaptureId { get; } = captureId;

    /// <summary>Gets the recording session that owns the snapshot IDs.</summary>
    internal long SessionId { get; } = sessionId;

    /// <summary>Gets the optional, independently bounded GPU observations for this capture.</summary>
    internal FrameTimingGpuBuffer? Gpu { get; } = gpuTiming ? new(sessionId, clock) : null;

    /// <summary>Gets a value indicating whether any marker publications are in progress.</summary>
    internal bool HasWriters => (Volatile.Read(ref this.writers) & int.MaxValue) != 0;

    /// <summary>Reads the snapshot inherited by an open invocation under its existing reader exclusion.</summary>
    /// <param name="cursor">The currently issuing operation.</param>
    /// <returns>The observed snapshot ID, or zero if unknown.</returns>
    internal long Snapshot(DetailCursor cursor)
    {
        if (Volatile.Read(ref this.slots) is not { } storage)
            return 0;

        ref readonly var row = ref storage[cursor.Index].Entry;
        return row.Id == cursor.Id ? row.SnapshotId : 0;
    }

    /// <summary>Checks whether the capture still accepts the selected probes.</summary>
    /// <param name="group">The requested probe group.</param>
    /// <returns>Whether the group is selected and the buffer is open.</returns>
    internal bool Enabled(DetailGroup group) => (groups & group) != 0 && Volatile.Read(ref this.writers) >= 0;

    /// <summary>Sets the measured range when the capture is armed.</summary>
    /// <param name="startTick">The first tick after the lead-in.</param>
    /// <param name="deadlineTick">The exclusive deadline, or the maximum tick for a manual capture.</param>
    internal void SetBounds(long startTick, long deadlineTick)
    {
        if (this.start != startTick)
            this.start = startTick;
        if (this.deadline != deadlineTick)
        {
            this.deadline = deadlineTick;
            this.Gpu?.SetDeadline(deadlineTick);
        }
    }

    /// <summary>Publishes an invocation entry and releases the writer before the observed call.</summary>
    /// <param name="phase">The operation about to start.</param>
    /// <param name="pass">The renderer path, when known.</param>
    /// <param name="ordinal">The operation's position or lock depth, or -1 if unknown.</param>
    /// <param name="layer">The callback layer index, or -1 if absent.</param>
    /// <param name="target">The viewport or guard identity, when known.</param>
    /// <param name="link">The related submission or Summary operation ID.</param>
    /// <param name="source">The callback source, inherited from the parent if unspecified.</param>
    /// <param name="detached">Whether to leave the thread's current parent unchanged.</param>
    /// <param name="plugin">The plugin load to resolve in the capture's owner table.</param>
    /// <param name="snapshot">The snapshot being replayed, if any.</param>
    /// <param name="role">The callback's role at admission, inherited together with its source.</param>
    /// <param name="operation">The Summary operation when this is a root without a persisted link.</param>
    /// <returns>A scope for reporting the return, or an inactive scope if entry failed.</returns>
    internal DetailScope Begin(
        DetailPhase phase, DetailPass pass = default, int ordinal = -1, int layer = -1, uint target = 0,
        long link = 0, FrameTimingSource source = default, bool detached = false,
        DetailOwner plugin = default, FrameTimingSnapshot snapshot = default, FrameTimingRole role = default, long operation = 0)
    {
        if (!this.TryPin(out var storage))
            return default;

        try
        {
            var tick = clock.GetTimestamp();
            if (tick >= this.deadline)
                return default;

            var isPlugin = phase is DetailPhase.PluginDraw or DetailPhase.PluginDrawHandler or DetailPhase.PluginUpdateHandler;
            if (isPlugin && tick >= this.start)
                this.callbacks?.Start();
            if (!this.TryReserve(storage, out var index))
                return default;

            var parent = FrameTimingDetail.Parent(this);
            ref readonly var ancestor = ref storage[parent.Index].Entry;
            var nested = parent.Id != 0 && ancestor.Id == parent.Id;
            var owner = plugin.Generation == 0 ? 0 : this.owners?.Resolve(plugin) ?? -2;
            if (owner == -2)
                Interlocked.Increment(ref this.unmapped);

            var id = Interlocked.Increment(ref nextId);
            var snapshotId = phase == DetailPhase.MainReplay
                                 ? snapshot.SessionId == this.SessionId && snapshot.RenderedTick <= tick ? snapshot.Id : 0
                                 : nested && phase != DetailPhase.Step ? ancestor.SnapshotId : 0;

            // A linked replay has its own admission evidence, even when its parent predates the capture.
            if (nested && source == FrameTimingSource.None && (phase != DetailPhase.MainReplay || link == 0))
            {
                source = ancestor.Source;
                role = ancestor.Role;
            }

            ref var slot = ref storage[index];
            slot.Entry = new(
                id, nested ? parent.Id : 0, nested ? ancestor.RootId : id, tick, 0, snapshotId, link,
                Environment.CurrentManagedThreadId, 0, target, ordinal, layer, owner, 0, 0, phase, source, pass, DetailResult.Unknown, role);
            slot.Publication = 0;
            slot.PublishedSnapshot = 0;
            Volatile.Write(ref slot.State, id);
            var step = phase == DetailPhase.Step ? id : nested && phase != DetailPhase.MainReplay ? parent.StepId : 0;
            if (nested)
                operation = parent.OperationId;
            else if (phase is DetailPhase.FrameworkUpdate or DetailPhase.KernelPresent or DetailPhase.OverlayCallback or DetailPhase.MainReplay)
                operation = link;

            var pluginSlot = isPlugin ? index + 1 : nested ? parent.PluginSlot : 0;
            return FrameTimingDetail.Push(new(this, id, index, step, operation, pluginSlot), detached);
        }
        catch (Exception)
        {
            // Diagnostics must not change the observed call, even if the clock fails.
            Interlocked.Increment(ref this.dropped);
            return default;
        }
        finally
        {
            Interlocked.Decrement(ref this.writers);
        }
    }

    /// <summary>Captures ancestry at entry without reserving or evicting a contributor slot.</summary>
    /// <param name="phase">The callback stage about to start.</param>
    /// <param name="owner">The plugin load, inherited from the enclosing callback for window stages.</param>
    /// <param name="ordinal">The handler's position in the invocation list, or -1 if absent.</param>
    /// <returns>The admitted stage, or an inactive stage if no entry was recorded.</returns>
    internal CallbackStage BeginStage(CallbackPhase phase, DetailOwner owner, int ordinal)
    {
        if (Volatile.Read(ref this.callbacks) is not { } table)
            return default;

        long tick;
        try
        {
            tick = clock.GetTimestamp();
        }
        catch (Exception)
        {
            table.Start();
            return default;
        }

        if (tick < this.start || tick >= this.deadline || !this.TryPin(out var storage))
            return default;

        try
        {
            table.Start();
            var id = Interlocked.Increment(ref nextId);
            var parent = FrameTimingDetail.Parent(this);
            var root = parent.Id == 0 ? id : storage[parent.Index].Entry.RootId;
            long? windowOwnerId = null;
            if (phase is >= CallbackPhase.WindowUpdate and <= CallbackPhase.WindowPostDraw)
            {
                windowOwnerId = 0;
                if (parent.PluginSlot != 0)
                {
                    ref readonly var plugin = ref storage[parent.PluginSlot - 1].Entry;
                    windowOwnerId = plugin.Id;
                    owner = this.owners!.Get(plugin.Owner);
                    ordinal = plugin.Ordinal;
                }
            }

            var row = new SlowCallbackRecord(id, parent.Id, root, parent.OperationId, tick, 0, owner, ordinal, phase, DetailResult.Unknown);
            CallbackStage.Link(this, ref row, windowOwnerId);
            return new(this, row);
        }
        finally
        {
            Interlocked.Decrement(ref this.writers);
        }
    }

    /// <summary>Observes the return only in the buffer that admitted this stage.</summary>
    /// <param name="row">The stage's entry and ancestry.</param>
    /// <param name="result">The observed outcome.</param>
    internal void EndStage(in SlowCallbackRecord row, DetailResult result)
    {
        if (Volatile.Read(ref this.callbacks) is not { } table || !this.Enabled(DetailGroup.Plugins))
            return;

        try
        {
            var tick = clock.GetTimestamp();
            if (tick >= row.StartTick && tick < this.deadline && result != DetailResult.Unknown)
                table.Offer(row with { EndTick = tick, Result = result });
        }
        catch (Exception)
        {
            // The unmatched start counts as lost. Never replace the callback's own result.
        }
    }

    /// <summary>Associates a Step with the snapshot it published and records the publication point.</summary>
    /// <param name="step">The active Step invocation.</param>
    /// <param name="snapshotId">The session-local ID of the newly available snapshot.</param>
    internal void Publish(DetailCursor step, long snapshotId)
    {
        if (!this.TryPin(out var storage))
            return;

        try
        {
            ref var slot = ref storage[step.Index];
            if (Volatile.Read(ref slot.State) != step.Id || slot.Entry.Phase != DetailPhase.Step)
                return;

            var tick = clock.GetTimestamp();
            if (tick >= this.deadline)
                return;

            slot.PublishedSnapshot = snapshotId;
            Volatile.Write(ref slot.Publication, tick);
            // An admitted publisher can resume after the CPU rows have been detached. Its
            // sampled tick alone cannot establish that the frozen Step received this snapshot.
            if (this.Gpu is { } gpu && Volatile.Read(ref this.slots) is not null)
                gpu.Publish(step.Id, snapshotId, tick);
            if (!this.TryReserve(storage, out var index))
                return;

            var id = Interlocked.Increment(ref nextId);
            ref var point = ref storage[index];
            point.Entry = slot.Entry with { Id = id, ParentId = step.Id, StartTick = tick, Phase = DetailPhase.Publication, SnapshotId = snapshotId };
            point.Publication = 0;
            point.Return = new(tick, Environment.CurrentManagedThreadId, DetailResult.Completed, 0, 0);
            Volatile.Write(ref point.State, -id);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref this.dropped);
        }
        finally
        {
            Interlocked.Decrement(ref this.writers);
        }
    }

    /// <summary>Protects the local rankings before sampling a stop that can be preempted.</summary>
    internal void SealSlowCallbacks() => Volatile.Read(ref this.callbacks)?.Seal();

    /// <summary>Closes admission without waiting for active writers.</summary>
    internal void Seal()
    {
        Interlocked.Or(ref this.writers, int.MinValue);
        this.SealSlowCallbacks();
        this.Gpu?.Seal();
    }

    /// <summary>Closes admission and releases the buffer's reference to its slots.</summary>
    internal void Discard()
    {
        this.Seal();
        this.Gpu?.Discard();
        Interlocked.Exchange(ref this.callbacks, null);
        Interlocked.Exchange(ref this.slots, null);
    }

    /// <summary>Detaches local evidence independently of the surviving contributor window.</summary>
    /// <param name="startTick">The inclusive start of the measured range.</param>
    /// <param name="cutoff">The exclusive stop tick.</param>
    /// <returns>The ranked callbacks and coverage counts, or null if no table remains.</returns>
    internal SlowCallbackSummary? FreezeSlowCallbacks(long startTick, long cutoff) =>
        Interlocked.Exchange(ref this.callbacks, null)?.Freeze(startTick, cutoff);

    /// <summary>Detaches the slots and copies the evidence visible at cutoff, including open operations.</summary>
    /// <param name="startTick">The inclusive start of the measured range.</param>
    /// <param name="cutoff">The exclusive stop tick.</param>
    /// <returns>Immutable entries, owner labels and coverage evidence.</returns>
    internal FrameTimingDetails Freeze(long startTick, long cutoff)
    {
        var pending = Interlocked.Or(ref this.writers, int.MinValue) & int.MaxValue;
        var storage = Interlocked.Exchange(ref this.slots, null)!;
        var length = startTick == cutoff ? 0 : (int)Math.Min(Volatile.Read(ref this.position), storage.Length);
        // Once all admitted writers have left, lead-in rows can be excluded before allocating.
        // A pending writer can still change eligibility, so keep the upper bound in that case.
        var rows = new DetailRecord[pending == 0 ? CountRetained(storage.AsSpan(0, length), startTick, cutoff) : length];
        var highestOwner = 0;
        var count = 0;
        for (var i = 0; i < length; i++)
        {
            ref var slot = ref storage[i];
            var state = Volatile.Read(ref slot.State);
            if (state is 0 or Reserved)
                continue;

            var row = slot.Entry;
            var published = Volatile.Read(ref slot.Publication);
            if (published > 0 && published < cutoff)
                row = row with { SnapshotId = slot.PublishedSnapshot };

            if (state < 0)
            {
                var end = slot.Return;
                if (end.Tick < startTick)
                    continue;
                if (end.Tick < cutoff)
                {
                    row = row with
                    {
                        EndTick = end.Tick,
                        EndThreadId = end.ThreadId,
                        Result = end.Result,
                        Value = end.Value,
                        Count = end.Count,
                    };
                }
            }

            // Only a writer already admitted at the seal could recycle a slot while we copy it.
            // Recheck its unique generation, allowing a pending return to leave the original entry.
            if (pending != 0)
            {
                Thread.MemoryBarrier();
                var after = Volatile.Read(ref slot.State);
                if (after != state && (state < 0 || (after != -row.Id && after != (row.Id | Returning))))
                    continue;
            }

            if (row.StartTick >= cutoff)
                continue;
            highestOwner = Math.Max(highestOwner, row.Owner);
            rows[count++] = row;
        }

        if (count != rows.Length)
            Array.Resize(ref rows, count);
        var labels = this.owners?.Snapshot(highestOwner) ?? [];
        // A concurrent first registration can leave a hole in the dense table at cutoff.
        // Retain the work but never associate it with a different load.
        if (labels.Length < highestOwner)
        {
            foreach (ref var row in rows.AsSpan())
            {
                if (row.Owner <= labels.Length)
                    continue;

                row = row with { Owner = -2 };
                Interlocked.Increment(ref this.unmapped);
            }
        }

        var retained = this.evicted == 0 ? startTick : Math.Clamp(FrameTimingCaptureTicks.Add(Volatile.Read(ref this.lastEviction), 1), startTick, cutoff);
        return new(groups, ImmutableCollectionsMarshal.AsImmutableArray(rows), labels,
                   Volatile.Read(ref this.dropped), Volatile.Read(ref this.evicted), pending + Volatile.Read(ref this.uncertain),
                   retained, Volatile.Read(ref this.unmapped));
    }

    private static int CountRetained(ReadOnlySpan<Slot> slots, long startTick, long cutoff)
    {
        var count = 0;
        foreach (ref readonly var slot in slots)
        {
            if (slot.State is not (0 or Reserved) && slot.Entry.StartTick < cutoff && (slot.State > 0 || slot.Return.Tick >= startTick))
                count++;
        }

        return count;
    }

    private void End(Slot[] storage, DetailCursor cursor, DetailResult result, int value, int count, long? sampledTick)
    {
        try
        {
            ref var slot = ref storage[cursor.Index];
            if (Interlocked.CompareExchange(ref slot.State, cursor.Id | Returning, cursor.Id) != cursor.Id)
                return;

            var tick = sampledTick ?? clock.GetTimestamp();
            if (tick >= this.deadline)
                return;

            if (tick == 0 || tick < slot.Entry.StartTick)
            {
                Interlocked.Increment(ref this.uncertain);
                return;
            }

            slot.Return = new(tick, Environment.CurrentManagedThreadId, result, value, count);
            if (cursor.PluginSlot == cursor.Index + 1 && slot.Entry.StartTick >= this.start &&
                result != DetailResult.Unknown && Volatile.Read(ref this.callbacks) is { } table)
            {
                this.OfferCallback(table, slot.Entry, cursor.OperationId, tick, result);
            }

            Volatile.Write(ref slot.State, -cursor.Id);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref this.uncertain);
        }
    }

    private void OfferCallback(SlowCallbackTable table, in DetailRecord entry, long operation, long tick, DetailResult result)
    {
        try
        {
            var phase = entry.Phase switch
            {
                DetailPhase.PluginDraw => CallbackPhase.PluginDraw,
                DetailPhase.PluginDrawHandler => CallbackPhase.PluginDrawHandler,
                _ => CallbackPhase.PluginUpdateHandler,
            };
            var row = new SlowCallbackRecord(entry.Id, entry.ParentId, entry.RootId, operation, entry.StartTick, tick,
                                             this.owners!.Get(entry.Owner), entry.Ordinal, phase, result);
            CallbackStage.Link(this, ref row);
            table.Offer(row);
        }
        catch (Exception)
        {
            // A lost local observation must never suppress the ordinary contributor return.
        }
    }

    private bool TryPin(out Slot[] storage)
    {
        // Account for the producer before taking any reference to the large array.
        // Once sealed, even a paused late return cannot keep a retired array alive.
        if (Interlocked.Increment(ref this.writers) > 0 && Volatile.Read(ref this.slots) is { } target)
        {
            storage = target;
            return true;
        }

        storage = null!;
        Interlocked.Decrement(ref this.writers);
        return false;
    }

    private bool TryReserve(Slot[] storage, out int index)
    {
        // Move past outstanding parents without waiting for them or displacing their evidence.
        for (var attempt = 0; attempt < Math.Min(32, storage.Length); attempt++)
        {
            index = (int)((Interlocked.Increment(ref this.position) - 1) % storage.Length);
            ref var slot = ref storage[index];
            var state = Volatile.Read(ref slot.State);
            if (state > 0 || state == Reserved || Interlocked.CompareExchange(ref slot.State, Reserved, state) != state)
                continue;

            if (state < 0 && slot.Return.Tick >= this.start)
            {
                Interlocked.Increment(ref this.evicted);
                var tick = slot.Return.Tick;
                long previous;
                while ((previous = Volatile.Read(ref this.lastEviction)) < tick &&
                       Interlocked.CompareExchange(ref this.lastEviction, tick, previous) != previous)
                {
                }
            }

            return true;
        }

        Interlocked.Increment(ref this.dropped);
        index = -1;
        return false;
    }

    /// <summary>Accounts for an in-flight return before its timestamp is sampled, including shared Summary samples.</summary>
    internal readonly ref struct ReturnWriter
    {
        private readonly DetailCursor cursor;
        private readonly Slot[]? storage;

        /// <summary>Initializes a new instance of the <see cref="ReturnWriter"/> struct.</summary>
        /// <param name="cursor">The original entry and slot.</param>
        internal ReturnWriter(DetailCursor cursor)
        {
            if (cursor.Buffer is { } buffer && buffer.TryPin(out this.storage))
                this.cursor = cursor;
        }

        /// <summary>Releases the brief publication reservation.</summary>
        public void Dispose()
        {
            if (this.cursor.Buffer is { } buffer)
                Interlocked.Decrement(ref buffer.writers);
        }

        /// <summary>Publishes a return only if the slot still belongs to this invocation.</summary>
        /// <param name="result">The observed outcome.</param>
        /// <param name="value">The phase-specific result value.</param>
        /// <param name="count">The number of items observed by this operation.</param>
        /// <param name="sampledTick">The shared completion tick, if already sampled by Summary.</param>
        internal void Commit(DetailResult result, int value = 0, int count = 0, long? sampledTick = null) =>
            this.cursor.Buffer?.End(this.storage!, this.cursor, result, value, count, sampledTick);
    }

    private readonly record struct Completion(long Tick, int ThreadId, DetailResult Result, int Value, int Count);

    private struct Slot
    {
        // Zero is free, Reserved is being written, a positive ID is open and its negative is completed.
        internal long State;
        internal DetailRecord Entry;
        internal Completion Return;
        internal long Publication;
        internal long PublishedSnapshot;
    }

    /// <summary>Stable one-based IDs for the session. Only precomputed load numbers and strings survive.</summary>
    internal sealed class OwnerTable
    {
        private readonly long[] generations = new long[MaxOwners];
        private readonly string?[] labels = new string?[MaxOwners];
        private readonly int[] cache = new int[MaxOwners];

        /// <summary>Copies an already resolved load or its explicit attribution status.</summary>
        /// <param name="owner">The one-based owner ID or a nonpositive attribution status.</param>
        /// <returns>The stored plugin identity or an unlabeled status.</returns>
        internal DetailOwner Get(int owner) => owner > 0
            ? new(this.labels[owner - 1]!, this.generations[owner - 1])
            : new(string.Empty, owner);

        /// <summary>Resolves a precomputed owner, using a bounded scan only on a cache miss.</summary>
        /// <param name="owner">The registration observed at dispatch.</param>
        /// <returns>Its ID, or a negative attribution status.</returns>
        internal int Resolve(DetailOwner owner)
        {
            if (owner.Generation < 0)
                return owner.Generation is -1 or -3 ? (int)owner.Generation : -2;
            if (owner.Label is not { Length: > 0 and <= DetailOwner.MaxLabelLength })
                return -2;

            ref var cached = ref this.cache[owner.Generation & (MaxOwners - 1)];
            var index = Volatile.Read(ref cached);
            if (Volatile.Read(ref this.generations[index]) == owner.Generation && Volatile.Read(ref this.labels[index]) is { } label)
                return label == owner.Label ? index + 1 : -1;

            for (var i = 0; i < MaxOwners; i++)
            {
                ref var key = ref this.generations[i];
                var generation = Volatile.Read(ref key);
                if (generation == 0)
                    generation = Interlocked.CompareExchange(ref key, owner.Generation, 0);
                if (generation != 0 && generation != owner.Generation)
                    continue;

                var known = Interlocked.CompareExchange(ref this.labels[i], owner.Label, null);
                Volatile.Write(ref cached, i);
                return known is null || known == owner.Label ? i + 1 : -1;
            }

            return -2;
        }

        /// <summary>Copies only the prefix needed to resolve retained IDs.</summary>
        /// <param name="count">The highest owner ID in the file.</param>
        /// <returns>Contiguous, published labels in session ID order.</returns>
        internal ImmutableArray<DetailOwner> Snapshot(int count)
        {
            var result = ImmutableArray.CreateBuilder<DetailOwner>(count);
            for (var i = 0; i < count && Volatile.Read(ref this.labels[i]) is { } label; i++)
                result.Add(new(label, this.generations[i]));
            return result.DrainToImmutable();
        }
    }
}
