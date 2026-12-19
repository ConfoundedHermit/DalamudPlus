using System.Collections.Immutable;
using System.Threading;

using Dalamud.Interface.Internal.ReShadeHandling;

namespace Dalamud.Utility.Timing;

/// <summary>A route decision effective from the given inclusive tick.</summary>
internal readonly record struct FrameTimingRouteChange(long Tick, ReShadeRoute State);

/// <summary>Route evidence for one retained window. An absent initial decision means unknown.</summary>
internal sealed record FrameTimingRoutes(ImmutableArray<FrameTimingRouteChange> Changes, long? UncertainFromTick = null)
{
    /// <summary>Bounds both the in-memory evidence and the separate transition section in the file.</summary>
    internal const int MaximumChanges = 4096;
}

/// <summary>Retains recent live decisions or the first decisions in an independently bounded capture.</summary>
internal sealed class FrameTimingRouteHistory
{
    private readonly FrameTimingRouteChange[] changes;
    private readonly bool rolling;
    private Lock? gate;
    private int first;
    private int count;
    private long? lostFrom;

    /// <summary>Initializes a new instance of the <see cref="FrameTimingRouteHistory"/> class.</summary>
    /// <param name="liveCapacity">The live ring size, or null for an append-only capture.</param>
    internal FrameTimingRouteHistory(int? liveCapacity = null)
    {
        this.rolling = liveCapacity.HasValue;
        this.changes = new FrameTimingRouteChange[Math.Min(liveCapacity ?? int.MaxValue, FrameTimingRoutes.MaximumChanges)];
    }

    /// <summary>Seeds the history before admission is published, including a mid-route start.</summary>
    /// <param name="routeGate">Serializes attachment and changes from before the transition clock sample.</param>
    /// <param name="initial">The last published decision, when available.</param>
    internal void Start(Lock routeGate, ReShadeRoute? initial)
    {
        this.gate = routeGate;
        if (initial != null)
            this.Add(long.MinValue, initial);
    }

    /// <summary>Records a changed decision under the recorder's route gate.</summary>
    /// <param name="tick">The transition clock sample.</param>
    /// <param name="state">The newly active state.</param>
    /// <param name="start">Collapse any lead-in changes into the measured starting state.</param>
    internal void Add(long tick, ReShadeRoute state, long? start = null)
    {
        if (this.count > 0)
        {
            var last = (this.first + this.count - 1) % this.changes.Length;
            if (tick <= start || this.changes[last].Tick == tick)
            {
                this.changes[last] = new(tick, state);
                return;
            }
        }

        if (this.count == this.changes.Length)
        {
            if (!this.rolling)
            {
                this.lostFrom ??= tick;
                return;
            }

            this.first = (this.first + 1) % this.changes.Length;
            this.count--;
        }

        this.changes[(this.first + this.count++) % this.changes.Length] = new(tick, state);
    }

    /// <summary>Copies only the retained interval, carrying forward its last preceding decision.</summary>
    /// <param name="start">Inclusive history boundary.</param>
    /// <param name="cutoff">Exclusive history boundary.</param>
    /// <param name="previous">An earlier view that may be reused when nothing changed.</param>
    /// <returns>The measured history, or null for a buffer without route collection.</returns>
    internal FrameTimingRoutes? Read(long start, long cutoff, FrameTimingRoutes? previous = null)
    {
        if (this.gate is not { } routeGate)
            return null;

        if (start >= cutoff)
            return new([]);

        // A stalled transition must never hold up the deadline worker or appear as confirmed coverage.
        if (!routeGate.TryEnter())
            return new([], start);

        try
        {
            var index = 0;
            while (index + 1 < this.count && this.At(index + 1).Tick <= start)
                index++;

            var end = index;
            while (end < this.count && this.At(end).Tick < cutoff)
                end++;

            var uncertain = this.lostFrom is { } tick && tick < cutoff ? Math.Max(start, tick) : (long?)null;
            if (previous != null && previous.UncertainFromTick == uncertain && previous.Changes.Length == end - index)
            {
                var same = true;
                for (var i = index; i < end && same; i++)
                    same = previous.Changes[i - index] == this.At(i, start);
                if (same)
                    return previous;
            }

            var measured = ImmutableArray.CreateBuilder<FrameTimingRouteChange>(end - index);
            for (; index < end; index++)
                measured.Add(this.At(index, start));
            return new(measured.MoveToImmutable(), uncertain);
        }
        finally
        {
            routeGate.Exit();
        }
    }

    private FrameTimingRouteChange At(int index, long start = long.MinValue)
    {
        var change = this.changes[(this.first + index) % this.changes.Length];
        return change.Tick < start ? change with { Tick = start } : change;
    }
}
