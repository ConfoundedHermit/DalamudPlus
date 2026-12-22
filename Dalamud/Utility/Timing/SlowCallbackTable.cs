using System;
using System.Collections.Immutable;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>Local review labels. These stages have no collector codes.</summary>
internal enum CallbackPhase : byte
{
    /// <summary>A plugin's full Draw dispatch, including any suppressed attempt.</summary>
    PluginDraw,

    /// <summary>Invoking one subscribed Draw handler.</summary>
    PluginDrawHandler,

    /// <summary>Invoking one plugin Update handler.</summary>
    PluginUpdateHandler,

    /// <summary>Invoking one handler to open the plugin's main UI.</summary>
    OpenMain,

    /// <summary>Invoking one handler to open the plugin's configuration UI.</summary>
    OpenConfig,

    /// <summary>Updating a window on its first attempt to open.</summary>
    WindowUpdate,

    /// <summary>Checking draw conditions on the first attempt to open a window.</summary>
    WindowConditions,

    /// <summary>Invoking OnOpen when the window opens.</summary>
    WindowOnOpen,

    /// <summary>Running PreDraw on the opening frame.</summary>
    WindowPreDraw,

    /// <summary>Drawing window contents for the first time after opening.</summary>
    WindowFirstDraw,

    /// <summary>Running PostDraw on the opening frame.</summary>
    WindowPostDraw,

    /// <summary>Updating the framework configuration.</summary>
    Configuration,

    /// <summary>Running scheduled work on the framework thread.</summary>
    Scheduler,
}

/// <summary>A completed callback, independent of the rolling detail slots and their owner prefix.</summary>
/// <remarks>Invocation, parent and root share the detail ID space. Operation is the root's Summary link or zero.</remarks>
internal readonly record struct SlowCallbackRecord(
    long Id, long ParentId, long RootId, long OperationId, long StartTick, long EndTick, DetailOwner Owner,
    int Ordinal, CallbackPhase Phase, DetailResult Result)
{
    /// <summary>Orders longer spans first, breaking ties by earlier entry and then invocation.</summary>
    /// <param name="left">The first completion.</param>
    /// <param name="right">The second completion.</param>
    /// <returns>A negative value if the first ranks higher, zero for a tie, or a positive value otherwise.</returns>
    internal static int Compare(in SlowCallbackRecord left, in SlowCallbackRecord right)
    {
        var duration = (right.EndTick - right.StartTick).CompareTo(left.EndTick - left.StartTick);
        if (duration != 0)
            return duration;

        var start = left.StartTick.CompareTo(right.StartTick);
        return start != 0 ? start : left.Id.CompareTo(right.Id);
    }
}

/// <summary>Shorter completions outside the quotas are distinct from observations lost before publication.</summary>
internal sealed record SlowCallbackSummary(
    ImmutableArray<SlowCallbackRecord> Records, int CapacityPerGroup, long Discarded, long Lost);

/// <summary>Independent quotas prevent inclusive dispatches from displacing their children.</summary>
internal sealed class SlowCallbackTable(int capacity)
{
    /// <summary>Maximum retained completions in each of the three groups.</summary>
    internal const int DefaultCapacity = 16;

    private readonly Group dispatches = new(capacity);
    private readonly Group stages = new(capacity);
    private long started;
    private long startsAtSeal = -1;

    /// <summary>Gets the publication slots for individual Draw and Update handlers.</summary>
    internal Group Handlers { get; } = new(capacity);

    /// <summary>Counts attempts so unfinished, failed and contended observations are visible at cutoff.</summary>
    internal void Start() => Interlocked.Increment(ref this.started);

    /// <summary>Offers one completion without waiting for another producer.</summary>
    /// <param name="row">The completed callback to rank within its group.</param>
    internal void Offer(in SlowCallbackRecord row)
    {
        var group = row.Phase switch
        {
            CallbackPhase.PluginDraw => this.dispatches,
            CallbackPhase.PluginDrawHandler or CallbackPhase.PluginUpdateHandler => this.Handlers,
            _ => this.stages,
        };
        if (group.TryReserve(out var state))
            group.Publish(state, row);
    }

    /// <summary>Stops replacements immediately, including publications in progress.</summary>
    internal void Seal()
    {
        this.dispatches.Seal();
        this.Handlers.Seal();
        this.stages.Seal();
        Interlocked.CompareExchange(ref this.startsAtSeal, Volatile.Read(ref this.started), -1);
    }

    /// <summary>Copies only published completions within the measured range.</summary>
    /// <param name="start">The inclusive start tick.</param>
    /// <param name="cutoff">The exclusive stop tick.</param>
    /// <returns>The ranked callbacks and counts of discarded and lost observations.</returns>
    internal SlowCallbackSummary Freeze(long start, long cutoff)
    {
        this.Seal();
        var rows = ImmutableArray.CreateBuilder<SlowCallbackRecord>(3 * capacity);
        var discarded = this.dispatches.CopyTo(rows, start, cutoff) +
                        this.Handlers.CopyTo(rows, start, cutoff) +
                        this.stages.CopyTo(rows, start, cutoff);
        var lost = Volatile.Read(ref this.startsAtSeal) - discarded - rows.Count;
        rows.Sort(static (left, right) => SlowCallbackRecord.Compare(left, right));
        return new(rows.DrainToImmutable(), capacity, discarded, lost);
    }

    /// <summary>
    /// Keep the ranking just before the latest return tick as well as the current ranking.
    /// A manual cutoff can exclude several returns with that same tick. Publish both views
    /// and their counts in one step so sealing never needs to wait for the writer.
    /// </summary>
    internal sealed class Group(int capacity)
    {
        private const int Writing = 2;
        private const int Closed = 4;

        // Two published lists and room to replace both if a delayed return belongs in each.
        // Most completions only update counts and reuse the lists without copying any rows.
        private readonly Ranking[] rankings = [new(capacity), new(capacity), new(capacity), new(capacity)];
        private readonly Snapshot[] snapshots = new Snapshot[2];
        private int state;

        /// <summary>Attempts to claim the group's only writer slot.</summary>
        /// <param name="previous">On success, the published snapshot index to pass to <see cref="Publish"/>.</param>
        /// <returns>Whether the group was open and the writer slot was acquired.</returns>
        internal bool TryReserve(out int previous)
        {
            previous = Volatile.Read(ref this.state);
            return (previous & (Closed | Writing)) == 0 &&
                   Interlocked.CompareExchange(ref this.state, previous | Writing, previous) == previous;
        }

        /// <summary>Publishes updated rankings and counts unless the group was sealed during the write.</summary>
        /// <param name="previous">The snapshot index returned by the successful reservation.</param>
        /// <param name="row">The completed callback to rank.</param>
        internal void Publish(int previous, in SlowCallbackRecord row)
        {
            var current = this.snapshots[previous];
            var next = current;
            var spare = 0;
            if (row.EndTick > current.LatestTick)
            {
                next.Earlier = current.All;
                next.LatestTick = row.EndTick;
                next.OnLatestTick = 1;
            }
            else if (row.EndTick == current.LatestTick)
            {
                next.OnLatestTick++;
            }
            else
            {
                // Another producer may have published between timestamping and reservation.
                next.Earlier = this.Insert(current, current.Earlier, row, ref spare);
            }

            next.All = this.Insert(current, current.All, row, ref spare);
            next.Completed++;
            this.snapshots[1 - previous] = next;
            Interlocked.CompareExchange(ref this.state, 1 - previous, previous | Writing);
        }

        /// <summary>Closes the group to further reservations and publications.</summary>
        internal void Seal() => Interlocked.Or(ref this.state, Closed);

        /// <summary>Appends retained completions in the measured range from the sealed group.</summary>
        /// <param name="rows">The destination for the retained callbacks.</param>
        /// <param name="start">The inclusive start tick.</param>
        /// <param name="cutoff">The exclusive stop tick.</param>
        /// <returns>The count of completions discarded by the group's capacity limit.</returns>
        internal long CopyTo(ImmutableArray<SlowCallbackRecord>.Builder rows, long start, long cutoff)
        {
            var snapshot = this.snapshots[Volatile.Read(ref this.state) & 1];
            var excludeLatest = cutoff <= snapshot.LatestTick;
            var ranking = this.rankings[excludeLatest ? snapshot.Earlier : snapshot.All];
            foreach (ref readonly var row in ranking.Rows.AsSpan())
            {
                if (row.Id != 0 && row.StartTick >= start && row.EndTick < cutoff)
                    rows.Add(row);
            }

            var completed = snapshot.Completed - (excludeLatest ? snapshot.OnLatestTick : 0);
            return Math.Max(0, completed - capacity);
        }

        private int Insert(in Snapshot current, int index, in SlowCallbackRecord row, ref int spare)
        {
            var source = this.rankings[index];
            ref readonly var last = ref source.Rows[source.Weakest];
            if (last.Id != 0 && SlowCallbackRecord.Compare(row, last) >= 0)
                return index;

            // Never touch a list that the freeze worker could see if the seal wins.
            while (spare == current.All || spare == current.Earlier)
                spare++;

            this.rankings[spare].ReplaceWeakest(source, row);
            return spare++;
        }

        private struct Snapshot
        {
            internal long LatestTick;
            internal long OnLatestTick;
            internal long Completed;
            internal int All;
            internal int Earlier;
        }

        private sealed class Ranking(int capacity)
        {
            internal SlowCallbackRecord[] Rows { get; } = capacity > 0
                ? new SlowCallbackRecord[capacity]
                : throw new ArgumentOutOfRangeException(nameof(capacity));

            internal int Weakest { get; private set; }

            internal void ReplaceWeakest(Ranking source, in SlowCallbackRecord row)
            {
                source.Rows.CopyTo(this.Rows, 0);
                this.Rows[source.Weakest] = row;
                this.Weakest = source.Weakest;
                for (var i = 0; i < this.Rows.Length; i++)
                {
                    if (this.Rows[i].Id == 0)
                    {
                        this.Weakest = i;
                        break;
                    }

                    if (SlowCallbackRecord.Compare(this.Rows[i], this.Rows[this.Weakest]) > 0)
                        this.Weakest = i;
                }
            }
        }
    }
}
