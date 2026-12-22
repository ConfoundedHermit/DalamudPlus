using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>A main delivery is attributed at admission. The enclosing callback need never return.</summary>
internal sealed class FrameTimingMatchedCadence
{
    private readonly Dictionary<long, FrameTimingRole>? decisions;

    private FrameTimingMatchedCadence(
        Dictionary<long, FrameTimingRole>? decisions, ImmutableArray<FrameTimingRecord> entries,
        ImmutableArray<FrameTimingInterval> intervals, ImmutableArray<FrameTimingInterval> periods,
        ImmutableArray<FrameTimingInterval> attributionLosses)
    {
        this.decisions = decisions;
        this.Entries = entries;
        this.Intervals = intervals;
        this.Periods = periods;
        this.AttributionLosses = attributionLosses;
    }

    /// <summary>Gets first matching entries on the selected route, including contended deliveries.</summary>
    internal ImmutableArray<FrameTimingRecord> Entries { get; }

    /// <summary>Gets confirmed adjacent pairs within continuous active periods.</summary>
    internal ImmutableArray<FrameTimingInterval> Intervals { get; }

    /// <summary>Gets the half-open periods when the source was selected, ending at MaxValue while active.</summary>
    internal ImmutableArray<FrameTimingInterval> Periods { get; }

    /// <summary>Gets ambiguous entry ticks. These are derived evidence, separate from raw collector losses.</summary>
    internal ImmutableArray<FrameTimingInterval> AttributionLosses { get; }

    /// <summary>Filters entries and rules out adjacency across unknown or inactive periods.</summary>
    /// <param name="source">The overlay listener.</param>
    /// <param name="raw">Raw callback entries from this listener.</param>
    /// <param name="decisions">Target decisions by operation, shared across sources.</param>
    /// <param name="routes">The retained route history.</param>
    /// <param name="losses">Raw cadence losses.</param>
    /// <param name="uncertainFromTick">Earliest unresolved entry for this source.</param>
    /// <param name="canEstablishAdjacency">Whether the raw stream supports adjacency.</param>
    /// <param name="cancellationToken">Cancels the attribution scan.</param>
    /// <returns>The listener's measured cadence.</returns>
    internal static FrameTimingMatchedCadence Create(
        FrameTimingSource source, ImmutableArray<FrameTimingRecord> raw, Dictionary<long, FrameTimingRole>? decisions,
        FrameTimingRoutes routes, ImmutableArray<FrameTimingInterval> losses, long? uncertainFromTick,
        bool canEstablishAdjacency, CancellationToken cancellationToken)
    {
        var periods = ActivePeriods(source, routes);
        bool[]? excluded = null;
        var count = raw.Length;
        ImmutableArray<FrameTimingInterval>.Builder? missing = null;
        var period = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if ((i & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            ref readonly var entry = ref raw.ItemRef(i);
            var role = entry.Role == FrameTimingRole.Draw
                           ? decisions?.GetValueOrDefault(entry.OperationId) ?? FrameTimingRole.Unknown
                           : entry.Role;
            if (role == FrameTimingRole.Draw)
            {
                while (period < periods.Length && periods[period].EndTick <= entry.StartTick)
                    period++;

                if (period < periods.Length && periods[period].StartTick <= entry.StartTick)
                {
                    continue;
                }

                // A retained delivery without a matching route cannot confirm adjacency.
                role = FrameTimingRole.Unknown;
            }

            if (role == FrameTimingRole.Unknown)
                (missing ??= ImmutableArray.CreateBuilder<FrameTimingInterval>()).Add(new(entry.StartTick, entry.StartTick));

            (excluded ??= new bool[raw.Length])[i] = true;
            count--;
        }

        // Reuse the raw array for a wholly matched listener. Mixed callbacks need
        // one exact-sized copy, regardless of where the first exclusion occurred.
        var entries = raw;
        if (count == 0)
        {
            entries = [];
        }
        else if (excluded != null)
        {
            var filtered = ImmutableArray.CreateBuilder<FrameTimingRecord>(count);
            for (var i = 0; i < raw.Length; i++)
            {
                if ((i & 1023) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                if (!excluded[i])
                    filtered.Add(raw.ItemRef(i));
            }

            entries = filtered.MoveToImmutable();
        }

        var attributionLosses = missing?.DrainToImmutable() ?? [];
        if (!attributionLosses.IsEmpty)
        {
            losses = losses.IsEmpty ? attributionLosses : losses.AddRange(attributionLosses)
                           .Sort(static (left, right) => left.StartTick.CompareTo(right.StartTick));
        }

        var intervals = FrameTimingCaptureSummary.BuildIntervals(
            entries, losses, uncertainFromTick, canEstablishAdjacency, cancellationToken, periods);
        return new(decisions, entries, intervals, periods, attributionLosses);
    }

    /// <summary>Checks the first independent target decision without consulting callback completion.</summary>
    /// <param name="operationId">The enclosing callback.</param>
    /// <returns>The draw decision, or unknown if the decision was not retained.</returns>
    internal FrameTimingRole GetRole(long operationId) => this.decisions?.GetValueOrDefault(operationId) ?? FrameTimingRole.Unknown;

    private static ImmutableArray<FrameTimingInterval> ActivePeriods(FrameTimingSource source, FrameTimingRoutes routes)
    {
        var periods = ImmutableArray.CreateBuilder<FrameTimingInterval>();
        var changes = routes.Changes.AsSpan();
        var through = routes.UncertainFromTick ?? long.MaxValue;
        long? start = null;
        for (var i = 0; i < changes.Length; i++)
        {
            ref readonly var change = ref changes[i];
            if (change.Tick >= through)
                break;

            // Strikes and reasons may change without a route switch. DXGI and Unwrap
            // share a callback source but select different presentation targets.
            if (start is { } previous && changes[i - 1].State.Route != change.State.Route)
            {
                if (previous < change.Tick)
                    periods.Add(new(previous, change.Tick));
                start = null;
            }

            if (change.State.Source == source)
                start ??= change.Tick;
        }

        if (start is { } last)
            periods.Add(new(last, through));
        return periods.DrainToImmutable();
    }
}
