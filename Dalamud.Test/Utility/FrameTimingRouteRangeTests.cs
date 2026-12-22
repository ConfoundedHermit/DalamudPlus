using System;
using System.IO;
using System.Linq;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingRouteRangeTests
{
    private static readonly ReShadeRoute Late = new(SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Late, RouteReason.Ready);
    private static readonly ReShadeRoute Game = new(SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Game, RouteReason.Strike, 1);
    private static readonly ReShadeRoute Early = Late with { Route = PresentationRoute.Present };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyAdjacentActivePairsAndGapsCountAcrossRouteSwitches(bool loseEntry)
    {
        var summary = FrameTimingCaptureSummary.Create(
            1, 100, 600, 1000, 128, loseEntry ? 1 : 0, 0, true,
            [
                .. Delivery(110, Late), .. Delivery(120, Late), .. Delivery(250, Game), .. Delivery(270, Game),
                .. Delivery(410, Late), .. Delivery(420, Late),
                Kernel(105), Kernel(205), Kernel(405), Kernel(505),
            ],
            cadenceLosses: loseEntry ? [new(Late.Source, 115, 115)] : [],
            routes: new([new(100, Late), new(150, Game), new(260, Game with { Reason = RouteReason.NoRuntime }),
                         new(400, Late), new(500, Game)]));
        var range = FrameTimingRange.Create(summary, 100, 600, 60, null, TestContext.Current.CancellationToken);
        var late = Series(range, Late.Source);
        Assert.Equal(FrameTimingMeasure.Matched, late.Measure);
        Assert.Equal(4, late.EntryCount);
        Assert.Equal(loseEntry ? 1 : 2, late.Samples.Statistics.Count);
        Assert.Equal(loseEntry ? 1 : 0, late.UnconfirmedIntervalCount);
        Assert.Equal(10, late.Samples.Statistics.Max);
        Assert.Equal(80, late.TrailingGapMilliseconds);
        Assert.True(late.TrailingGapIsLowerBound);
        Assert.True(range.Presentation.Mixed);
        Assert.Equal(loseEntry, range.Presentation.Uncertain);
        Assert.Equal(6, range.Presentation.Deliveries);
        Assert.Equal(6, range.Presentation.Admissions);
        Assert.Contains((RouteReason.Strike, 1), range.Presentation.Fallbacks);
        Assert.Contains((RouteReason.NoRuntime, 1), range.Presentation.Fallbacks);
        Assert.Equal(20, Series(range, Game.Source).Samples.Statistics.Max);
        Assert.Equal(130, Series(range, Game.Source).TrailingGapMilliseconds);
        Assert.Equal(3, Series(range, FrameTimingSource.KernelPresent).Samples.Statistics.Count);
        Assert.Equal(200, Series(range, FrameTimingSource.KernelPresent).Samples.Statistics.Max);

        var selection = FrameTimingRange.Create(summary, 120, 150, 60, null, TestContext.Current.CancellationToken);
        Assert.Equal(Late.Source, selection.Presentation.Source);
        Assert.False(selection.Presentation.Mixed);
        Assert.Equal(1, selection.Presentation.Deliveries);
        Assert.Equal(30, Series(selection, Late.Source).TrailingGapMilliseconds);
        Assert.Equal(0, Series(selection, Late.Source).UnconfirmedIntervalCount);
        Assert.Equal(0, Series(selection, Game.Source).EntryCount);
    }

    [Fact]
    public void DeliveryAtAdmissionSurvivesContentionAndAnUnfinishedDraw()
    {
        var summary = Create(new([new(100, Late)]),
        [
            .. Delivery(100, Late),
            Entry(120, Late), Point(120, Late, FrameTimingSpan.MainDelivery), Point(121, Late, FrameTimingSpan.MainContention, 120),
            Exit(120, Late) with { Outcome = FrameTimingOutcome.Contended },
            Entry(130, Late), Point(130, Late, FrameTimingSpan.MainRejected) with { Target = FrameTimingTarget.Other }, Exit(130, Late),
            Entry(140, Late), Point(140, Late, FrameTimingSpan.MainDuplicate), Exit(140, Late),
            Entry(150, Late), Point(150, Late, FrameTimingSpan.MainAmbiguousRepeat), Exit(150, Late),
            Kernel(159), Kernel(160) with { Span = FrameTimingSpan.MainMiss, Kind = FrameTimingRecordKind.Point, OperationId = 159 },
            Entry(180, Late), Point(180, Late, FrameTimingSpan.MainDelivery),
            Point(200, Late, FrameTimingSpan.MainReadyAttempt, 180),
        ]);
        var range = FrameTimingRange.Create(summary, 100, 200, 60, null, TestContext.Current.CancellationToken);
        var late = Series(range, Late.Source);
        Assert.Equal(6, summary.Cadence.Single(item => item.Source == Late.Source).Entries.Length);
        Assert.Equal(3, late.EntryCount);
        Assert.Equal<double>([20, 60], late.Samples.Milliseconds);
        Assert.Equal(180, late.UnfinishedEntry?.OperationId);
        Assert.Equal(3, range.Presentation.Deliveries);
        Assert.Equal(1, range.Presentation.Admissions);
        Assert.Equal(1, range.Presentation.Contentions);
        Assert.Equal(1, range.Presentation.Duplicates);
        Assert.Equal(1, range.Presentation.AmbiguousRepeats);
        Assert.Equal(1, range.Presentation.Misses);
        Assert.Equal(2, range.OverlayOutcomes.Sum(static item => item.Count));
        Assert.Equal(2, Assert.Single(range.Phases, phase => phase.Role == FrameTimingRole.Draw).Samples.Statistics.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KernelContentionUsesTheDecisionTickEvenWhenTheCallIsUnfinished(bool routePublished)
    {
        var summary = Create(new(routePublished ? [new(100, Game)] : []),
        [
            Kernel(105), Contention(105, 109),
            Kernel(119), Contention(119, 120),
            Kernel(130), Contention(130, 140),
        ]);
        var range = FrameTimingRange.Create(summary, 120, 140, 60, null, TestContext.Current.CancellationToken);
        Assert.Equal(1, range.Presentation.Contentions);
        Assert.Equal(!routePublished, range.Presentation.Uncertain);
        Assert.Equal(0, range.Presentation.Deliveries);
        Assert.Equal(0, range.Presentation.Admissions);

        static FrameTimingRecord Contention(long call, long tick) =>
            Kernel(tick) with { OperationId = call, Span = FrameTimingSpan.MainContention, Kind = FrameTimingRecordKind.Point, Target = FrameTimingTarget.Display };
    }

    [Fact]
    public void MissingAttributionOrBoundaryDisablesOverlayDeltasButPreservesKernelComparison()
    {
        var summary = Create(new([new(100, Late)], 160),
        [
            .. Delivery(100, Late), Entry(110, Late), .. Delivery(120, Late), .. Delivery(130, Late),
            Kernel(105), Kernel(125), Kernel(165),
        ]);
        var range = FrameTimingRange.Create(summary, 100, 200, 60, null, TestContext.Current.CancellationToken);
        var late = Series(range, Late.Source);
        Assert.Equal(1, late.UnconfirmedIntervalCount);
        Assert.False(late.CoverageComplete);
        Assert.Equal(10, Assert.Single(late.Samples.Milliseconds));
        Assert.Equal(30, late.TrailingGapMilliseconds);
        Assert.False(late.TrailingGapIsLowerBound);
        Assert.True(range.Presentation.Uncertain);
        Assert.Null(range.Presentation.End);
        Assert.False(FrameTimingRange.Create(summary, 120, 160, 60, null, TestContext.Current.CancellationToken).Presentation.Uncertain);

        var projected = Project(summary);
        var comparison = FrameTimingCaptureComparison.Compare(projected, projected);
        var overlay = Assert.Single(comparison.Cadence, row => row.Source == Late.Source);
        Assert.Null(overlay.Entries.Delta);
        Assert.Null(overlay.Statistics.P50.Delta);
        Assert.Null(overlay.TrailingGap.Delta);
        Assert.Null(Assert.Single(comparison.Phases).Statistics.P50.Delta);
        Assert.Contains(FrameTimingComparisonLimit.RouteUncertain, comparison.Limits);
        Assert.Equal(0, Assert.Single(comparison.Cadence, row => row.Source == FrameTimingSource.KernelPresent).Statistics.P50.Delta);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void RawEntriesNeverPairWithMatchedDeliveries(bool gpu, bool legacyFirst)
    {
        FrameTimingRecord[] rows =
        [
            .. Delivery(100, Early), Entry(110, Early), Point(110, Early, FrameTimingSpan.MainDuplicate), Exit(110, Early),
            .. Delivery(130, Early), Entry(140, Early), Point(140, Early, FrameTimingSpan.MainDuplicate), Exit(140, Early),
            Kernel(105), Kernel(105) with { Span = FrameTimingSpan.MainContention, Kind = FrameTimingRecordKind.Point, Target = FrameTimingTarget.Display },
            Kernel(135), Kernel(107, true), Kernel(137, true),
        ];
        var matched = ConvertAndInspect(Create(new([new(100, Early)]), rows));
        Assert.Equal(1, matched.Metadata.Presentation.Contentions);
        var legacy = ConvertAndInspect(Create(null, rows.Where(static row => row.Kind != FrameTimingRecordKind.Point)
                                                         .Select(static row => row with { Role = FrameTimingRole.Unknown }).ToArray()));
        var comparison = legacyFirst ? FrameTimingCaptureComparison.Compare(legacy, matched) : FrameTimingCaptureComparison.Compare(matched, legacy);
        var early = comparison.Cadence.Where(row => row.Source == Early.Source).ToArray();
        Assert.Equal(2, early.Length);
        var raw = Assert.Single(early, row => row.Measure == FrameTimingMeasure.Raw);
        Assert.Equal(4, (legacyFirst ? raw.Baseline : raw.Candidate)?.EntryCount);
        var deliveries = Assert.Single(early, row => row.Measure == FrameTimingMeasure.Matched);
        Assert.Equal(2, (legacyFirst ? deliveries.Candidate : deliveries.Baseline)?.EntryCount);
        Assert.All(early, row => Assert.Null(row.Statistics.P50.Delta));
        Assert.All(comparison.Phases, row => Assert.Null(row.Statistics.P50.Delta));
        Assert.Contains(FrameTimingComparisonLimit.CadenceMeasuresDiffer, comparison.Limits);
        Assert.Equal(0, Assert.Single(comparison.Cadence, row => row.Source == FrameTimingSource.KernelPresent).Statistics.P50.Delta);
        Assert.Equal(0, Assert.Single(comparison.Cadence, row => row.Source == FrameTimingSource.FrameworkUpdate).Statistics.P50.Delta);

        FrameTimingCaptureProjection ConvertAndInspect(FrameTimingSummary summary)
        {
            var old = summary.Routes is null;
            var options = new FrameTimingCaptureOptions(TimeSpan.Zero, null, new(60, Early.Source, false, false, "1", "test", null), new("", "", false))
            {
                Details = FrameTimingGpu.RequiredGroups,
                GpuTiming = gpu,
            };
            var role = old ? FrameTimingRole.Unknown : FrameTimingRole.Draw;
            var callback = new DetailRecord(1, 0, 1, 100, 102, 0, 100, 1, 1, 0, -1, -1, 0, 0, 0,
                                            DetailPhase.OverlayCallback, Early.Source, DetailPass.Unknown, DetailResult.Completed, role);
            var draw = callback with { Id = 2, ParentId = 1, Link = 0, Phase = DetailPhase.CustomCallback, Pass = DetailPass.Direct };
            var capture = new FrameTimingFrozenCapture(options, FrameTimingCaptureStopReason.Manual, summary, 100, [], true)
            {
                CollectorVersion = old ? (gpu ? 6 : 5) : 0,
                Details = new(options.Details, [callback, draw], [], 0, 0, 0, 100, 0),
                Gpu = gpu ? new(1, 100, 200, 1000, 0,
                    [new(1, 1, draw.Id, 0, 0, 1, 0, draw.Phase, draw.Pass, 100, 101, [120], 120, FrameTimingGpuStatus.Completed, 10, 11, 1000)]) : null,
            };
            var directory = Directory.CreateTempSubdirectory("dalamud-route-comparison-");
            try
            {
                var path = Path.Combine(directory.FullName, "original.frametime");
                var shared = Path.Combine(directory.FullName, "shared.frametime");
                var token = TestContext.Current.CancellationToken;
                FrameTimingCaptureFile.Write(path, capture);
                var preview = FrameTimingCaptureComparison.Inspect(path, token);
                FrameTimingCaptureFile.ConvertToSanitized(path, preview.Digest!, shared, token);
                var result = FrameTimingCaptureComparison.Inspect(shared, token);
                Assert.Equal((old ? 5 : 7) + (gpu ? 1 : 0), result.Metadata.CollectorVersion);
                Assert.True(result.Metadata.IsSanitized);
                var detail = Assert.Single(result.Metadata.Details!.Distributions, row => row.Longest.Phase == draw.Phase);
                Assert.Equal((Early.Source, role), (detail.Longest.Source, detail.Longest.Role));
                if (gpu)
                    Assert.Equal(1, Assert.Single(result.Metadata.Gpu!.Records).Milliseconds);
                return result;
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }

    [Fact]
    public void CorrelationAndObservationDoNotContributeToDrawElapsedOrOutcomes()
    {
        var early = Project(Create(new([new(100, Early)]), Delivery(100, Early)));
        var mixed = Project(Create(new([new(100, Late), new(150, Game)]),
        [
            Entry(100, Early) with { Role = FrameTimingRole.Correlation },
            Exit(100, Early) with { Role = FrameTimingRole.Correlation, EndTick = 110 },
            .. Delivery(120, Late), .. Delivery(150, Game),
            Entry(160, Late) with { Role = FrameTimingRole.Observation },
            Point(160, Late, FrameTimingSpan.MainDelivery) with { Role = FrameTimingRole.Observation },
            Exit(160, Late) with { Role = FrameTimingRole.Observation, EndTick = 180 },
        ]));
        var result = FrameTimingCaptureComparison.Compare(early, mixed);
        Assert.Contains(FrameTimingComparisonLimit.MixedRoutes, result.Limits);
        Assert.Equal(2, mixed.Metadata.Presentation.Deliveries);
        Assert.DoesNotContain(mixed.Cadence, row => row.Source == Early.Source);
        Assert.Equal(10, Assert.Single(mixed.Phases, row => row.Role == FrameTimingRole.Correlation).Statistics.Max);
        Assert.Equal(20, Assert.Single(mixed.Phases, row => row.Role == FrameTimingRole.Observation).Statistics.Max);
        Assert.Equal(2, Assert.Single(mixed.Phases, row => row.Role == FrameTimingRole.Draw && row.Source == Late.Source).Statistics.Max);
        Assert.All(result.Phases, row => Assert.Null(row.Statistics.P50.Delta));
    }

    private static FrameTimingSummary Create(FrameTimingRoutes? routes, FrameTimingRecord[] records) =>
        FrameTimingCaptureSummary.Create(1, 100, 200, 1000, 128, 0, 0, true, records, routes: routes);

    private static FrameTimingCaptureProjection Project(FrameTimingSummary summary)
    {
        var options = new FrameTimingCaptureOptions(TimeSpan.Zero, null, new(60, Game.Source, false, false, "1", "test", null), new("", "", false));
        return FrameTimingCaptureComparison.Analyze(new FrameTimingFrozenCapture(options, FrameTimingCaptureStopReason.Manual, summary, 100, [], true));
    }

    private static FrameTimingCadenceView Series(FrameTimingRange range, FrameTimingSource source) =>
        Assert.Single(range.Cadence, row => row.Source == source);

    private static FrameTimingRecord Kernel(long tick, bool framework = false) =>
        new(tick, tick, tick, 1, framework ? FrameTimingSource.FrameworkUpdate : FrameTimingSource.KernelPresent,
            framework ? FrameTimingSpan.FrameworkUpdate : FrameTimingSpan.KernelPresent, FrameTimingRecordKind.Cadence);

    private static FrameTimingRecord Entry(long tick, ReShadeRoute route) =>
        new(tick, tick, tick, 1, route.Source, FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence, Role: FrameTimingRole.Draw);

    private static FrameTimingRecord Point(long tick, ReShadeRoute route, FrameTimingSpan span, long? operation = null) =>
        new(operation ?? tick, tick, tick, 1, route.Source, span, FrameTimingRecordKind.Point, Target: FrameTimingTarget.Display, Role: FrameTimingRole.Draw);

    private static FrameTimingRecord Exit(long tick, ReShadeRoute route) =>
        Entry(tick, route) with { EndTick = tick + 2, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };

    private static FrameTimingRecord[] Delivery(long tick, ReShadeRoute route) =>
    [
        Entry(tick, route), Point(tick, route, FrameTimingSpan.MainDelivery), Point(tick + 1, route, FrameTimingSpan.MainReadyAttempt, tick),
        Exit(tick, route),
    ];
}
