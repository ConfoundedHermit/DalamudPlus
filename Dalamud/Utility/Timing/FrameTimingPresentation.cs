using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

using Dalamud.Interface.Internal.ReShadeHandling;

namespace Dalamud.Utility.Timing;

/// <summary>The observation represented by a cadence entry.</summary>
internal enum FrameTimingMeasure
{
    /// <summary>Every callback entry from this source.</summary>
    Raw,

    /// <summary>The first qualifying delivery to the main display during one game call.</summary>
    Matched,
}

/// <summary>Measured route evidence and event counts, independent of the settings sampled at arming.</summary>
internal sealed record FrameTimingPresentation(
    FrameTimingMeasure Measure, ReShadeRoute? Start, ReShadeRoute? End, bool Mixed, bool Uncertain,
    int Deliveries, int Admissions, int Contentions, int Duplicates, int Misses, int AmbiguousRepeats,
    ImmutableArray<(RouteReason Reason, int Count)> Fallbacks)
{
    /// <summary>Gets the absence of measured attribution on older collectors.</summary>
    internal static FrameTimingPresentation Legacy { get; } = new(FrameTimingMeasure.Raw, null, null, false, true, 0, 0, 0, 0, 0, 0, []);

    /// <summary>Gets the single measured route's source, or None for a mixed or unknown selection.</summary>
    internal FrameTimingSource Source => !this.Mixed && !this.Uncertain && this.Start is { } route ? route.Source : FrameTimingSource.None;

    /// <summary>Consumes the range's time-ordered point records, including events from unfinished operations.</summary>
    internal sealed class Builder(FrameTimingRoutes routes)
    {
        private Dictionary<RouteReason, int>? fallbacks;
        private int change;
        private int deliveries;
        private int admissions;
        private int contentions;
        private int duplicates;
        private int misses;
        private int ambiguousRepeats;

        /// <summary>Accumulates an in-range decision at the tick when it became known.</summary>
        /// <param name="point">A point from the measured record stream.</param>
        internal void Add(in FrameTimingRecord point)
        {
            if (point.Span == FrameTimingSpan.MainMiss)
            {
                this.misses++;
                return;
            }

            // Kernel admission can fail before Step creates any overlay delivery.
            if (point.Span == FrameTimingSpan.MainContention &&
                (point.Source == FrameTimingSource.KernelPresent || point.Role == FrameTimingRole.Draw))
            {
                this.contentions++;
                return;
            }

            if (point.Role != FrameTimingRole.Draw)
                return;

            switch (point.Span)
            {
                case FrameTimingSpan.MainDelivery:
                    this.deliveries++;
                    if (point.Source == FrameTimingSource.GameOverlay && this.RouteAt(point.StartTick) is
                        { Route: PresentationRoute.Game, Reason: not RouteReason.Ready } route)
                    {
                        this.fallbacks ??= new();
                        this.fallbacks[route.Reason] = this.fallbacks.GetValueOrDefault(route.Reason) + 1;
                    }

                    break;
                case FrameTimingSpan.MainReadyAttempt:
                    this.admissions++;
                    break;
                case FrameTimingSpan.MainDuplicate:
                    this.duplicates++;
                    break;
                case FrameTimingSpan.MainAmbiguousRepeat:
                    this.ambiguousRepeats++;
                    break;
            }
        }

        /// <summary>Resolves route boundaries from the selected range, including periods with no callbacks.</summary>
        /// <param name="start">Inclusive selection start.</param>
        /// <param name="end">Exclusive selection end.</param>
        /// <param name="cadence">The listeners' measured coverage.</param>
        /// <returns>The presentation state for the selection.</returns>
        internal FrameTimingPresentation Build(long start, long end, ImmutableArray<FrameTimingCadenceView> cadence)
        {
            this.change = 0;
            var first = this.RouteAt(start);
            var previous = first;
            var mixed = false;
            while (this.change < routes.Changes.Length && routes.Changes[this.change].Tick < end)
            {
                var current = routes.Changes[this.change++].State;
                mixed |= previous is not null && current.Route != previous.Route;
                previous = current;
            }

            var last = end > routes.UncertainFromTick ? null : previous;
            var uncertain = first is null || last is null ||
                            cadence.Any(static series => series.Measure == FrameTimingMeasure.Matched && !series.CoverageComplete);
            return new(FrameTimingMeasure.Matched, first, last, mixed, uncertain, this.deliveries, this.admissions,
                       this.contentions, this.duplicates, this.misses, this.ambiguousRepeats,
                       this.fallbacks?.OrderBy(static item => item.Key).Select(static item => (item.Key, item.Value)).ToImmutableArray() ?? []);
        }

        private ReShadeRoute? RouteAt(long tick)
        {
            if (tick >= routes.UncertainFromTick)
                return null;

            while (this.change < routes.Changes.Length && routes.Changes[this.change].Tick <= tick)
                this.change++;
            return this.change == 0 ? null : routes.Changes[this.change - 1].State;
        }
    }
}
