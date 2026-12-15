using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingDetailProjectionTests
{
    [Fact]
    public void UnorderedRowsPreserveOpenNestedWorkAndLatestReturnPerThread()
    {
        var child = Row(5, DetailPhase.PluginDrawHandler, 150, parent: 2, root: 1) with { Owner = 1, Ordinal = 2 };
        var latest = Row(6, DetailPhase.MainReplay, 150, 190, thread: 2) with { SnapshotId = 15 };
        var view = Analyze(
        [
            child,
            latest,
            Row(1, DetailPhase.Step, 90),
            Row(4, DetailPhase.MainReplay, 140, 149, thread: 2) with { SnapshotId = 15 },
            Row(3, DetailPhase.PluginDrawHandler, 115, 145, parent: 2, root: 1) with { Owner = 1 },
            Row(2, DetailPhase.UiBuild, 105, parent: 1),
        ]);
        Assert.True(view.Complete);
        Assert.Equal([1L, 2L, 3L, 5L, 6L], view.Progress.Select(static row => row.Id));
        Assert.Equal(child, view.Progress[3]);
        Assert.Equal(latest, view.Progress[4]);
        Assert.Equal(new DetailOwner("Fixture", 1), view.Owners[child.Owner - 1]);
        var handlers = Assert.Single(view.Distributions, sample => sample.Longest.Phase == DetailPhase.PluginDrawHandler);
        Assert.Equal(new FrameTimingStatistics(1, 30, 30, 30, 30, 0), handlers.Statistics);
        var replays = Assert.Single(view.Distributions, sample => sample.Longest.Phase == DetailPhase.MainReplay);
        Assert.Equal(new FrameTimingStatistics(2, 9, 40, 40, 40, 0), replays.Statistics);
        Assert.Equal(latest, replays.Longest);
    }

    [Fact]
    public void HandlerLoadsAndPassesRemainSeparateAndLeadInDoesNotProduceSamples()
    {
        var view = Analyze(
        [
            Row(1, DetailPhase.PluginDraw, 95, 110) with { Owner = 1 },
            Row(2, DetailPhase.PluginDraw, 111, 112) with { Owner = 1 },
            Row(3, DetailPhase.PluginDraw, 113, 118) with { Owner = 2 },
            Row(4, DetailPhase.PluginDraw, 121, 125) with { Owner = -3 },
            Row(5, DetailPhase.CustomCallback, 126, 128) with { Pass = DetailPass.CaptureWhole },
            Row(6, DetailPhase.CustomCallback, 131, 141) with { Pass = DetailPass.Secondary },
        ]);
        Assert.Equal(5, view.Distributions.Length);
        Assert.All(view.Distributions, sample => Assert.Equal(1, sample.Statistics.Count));
        Assert.Equal(1d, Assert.Single(view.Distributions, sample => sample.Longest.Owner == 1).Statistics.Max);
        Assert.Equal(5d, Assert.Single(view.Distributions, sample => sample.Longest.Owner == 2).Statistics.Max);
        Assert.Contains(view.Distributions, sample => sample.Longest.Owner == -3);
    }

    [Fact]
    public void QueueDelayUsesMatchingSubmissionEvenWhenConsumerEntersBeforeEnqueueReturns()
    {
        var view = Analyze(
        [
            Row(6, DetailPhase.ExecuteBefore, 150, thread: 2) with { Link = 1 },
            Row(1, DetailPhase.EnqueueBefore, 110, 151),
            Row(2, DetailPhase.EnqueueBefore, 140, 141),
            Row(3, DetailPhase.RetireRequest, 142, 143),
            Row(4, DetailPhase.RetirePromotion, 144, 145, thread: 2) with { Link = 3 },
            Row(5, DetailPhase.RetireAction, 146, 147, thread: 2) with { Link = 3 },
            Row(7, DetailPhase.ExecuteAfter, 148, 149, thread: 3),
        ]);
        Assert.False(view.Complete);
        Assert.Equal(1, view.MissingLinks);
        var delays = view.Distributions.Where(sample => sample.Measurement == DetailMeasurement.QueueDelay).ToArray();
        Assert.Equal(3, delays.Length);
        Assert.Equal(40d, Assert.Single(delays, sample => sample.Longest.Phase == DetailPhase.ExecuteBefore).Statistics.Max);
        Assert.Equal(2d, Assert.Single(delays, sample => sample.Longest.Phase == DetailPhase.RetirePromotion).Statistics.Max);
        Assert.Equal(4d, Assert.Single(delays, sample => sample.Longest.Phase == DetailPhase.RetireAction).Statistics.Max);
        Assert.DoesNotContain(view.Distributions, sample => sample.Measurement == DetailMeasurement.Elapsed && sample.Longest.Id == 6);
    }

    [Fact]
    public void SecondaryAgeRequiresMatchingStepAndNoTimingProximityFallback()
    {
        var view = Analyze(
        [
            Row(1, DetailPhase.Step, 100, 175),
            Row(2, DetailPhase.UiFinalize, 105, 110, parent: 1),
            Row(3, DetailPhase.Step, 120, 172, thread: 2),
            Row(4, DetailPhase.UiFinalize, 125, 130, thread: 2, parent: 3),
            Row(5, DetailPhase.SecondaryWork, 134, 171, parent: 1),
            Row(6, DetailPhase.SecondaryViewport, 136, 162, parent: 5, root: 1),
            Row(7, DetailPhase.SecondaryPresent, 145, 160, parent: 6, root: 1),
            Row(8, DetailPhase.SecondaryPresent, 146, 165, thread: 3),
            Row(9, DetailPhase.SecondaryViewport, 168, 169, parent: 5, root: 1) with { Result = DetailResult.Skipped },
        ]);
        var ages = view.Distributions.Where(sample => sample.Measurement == DetailMeasurement.SecondaryAge).ToArray();
        Assert.Equal(2, ages.Length);
        Assert.Equal(1, view.MissingLinks);
        Assert.Equal(26d, Assert.Single(ages, sample => sample.Longest.Id == 6).Statistics.Max);
        Assert.Equal(35d, Assert.Single(ages, sample => sample.Longest.Id == 7).Statistics.Max);
    }

    [Fact]
    public void LockWaitOnlyNamesOverlappingConflictingHoldsOnAnotherThreadWithVerifiedCompletionCoverage()
    {
        var wait = Row(1, DetailPhase.SnapshotReadWait, 145) with { Target = 1 };
        var holder = Row(2, DetailPhase.SnapshotWriteHold, 125, thread: 2) with { Target = 1 };
        var negatives = ImmutableArray.Create(
            wait,
            holder with { Id = 3, ThreadId = 1 },
            holder with { Id = 4, Target = 2 },
            holder with { Id = 5, EndTick = 140, EndThreadId = 2, Result = DetailResult.Completed },
            holder with { Id = 6, Phase = DetailPhase.SnapshotReadHold });
        Assert.Null(Analyze(negatives).PossibleHolder(wait));
        var view = Analyze(negatives.Add(holder));
        Assert.Equal(2, view.PossibleHolder(wait));
        Assert.Null((view with { Pending = 1 }).PossibleHolder(wait));
        Assert.Null(view.PossibleHolder(wait with { EndTick = 155 }));
    }

    [Fact]
    public void SavedProgressDistinguishesRepeatedFromAdvancingReplayIdentities()
    {
        var replay = new FrameTimingRecord(1, 121, 121, 1, FrameTimingSource.DxgiPresent, FrameTimingSpan.CaptureReplayEntry,
                                           FrameTimingRecordKind.Point, FrameTimingOutcome.Completed, SnapshotId: 5, SnapshotAgeTicks: 9);
        var publication = replay with
        {
            OperationId = 2, StartTick = 120, EndTick = 120, Kind = FrameTimingRecordKind.Publication, Span = FrameTimingSpan.Step,
            SnapshotAgeTicks = null,
        };
        var observations = Enumerable.Range(0, 20).Select(i => replay with
        {
            OperationId = i + 3, StartTick = 125 + i, EndTick = 125 + i, SnapshotAgeTicks = 13 + i,
        }).Append(publication).ToArray();
        var summary = FrameTimingCaptureSummary.Create(1, 100, 200, 1000, 100, 0, 0, true, observations);
        var view = FrameTimingDetailProjection.Create(Details([]), summary, TestContext.Current.CancellationToken);
        Assert.Equal(publication, view.Snapshots[^1]);
        Assert.Equal(32L, view.Snapshots[0].SnapshotAgeTicks);
        Assert.All(view.Snapshots, row => Assert.Equal(5L, row.SnapshotId));

        observations[19] = observations[19] with { SnapshotId = 6, SnapshotAgeTicks = 1 };
        summary = FrameTimingCaptureSummary.Create(1, 100, 200, 1000, 100, 0, 0, true, observations);
        var advanced = FrameTimingDetailProjection.Create(Details([]), summary, TestContext.Current.CancellationToken);
        Assert.Equal(6L, advanced.Snapshots[0].SnapshotId);
        Assert.Equal(5L, advanced.Snapshots[1].SnapshotId);
    }

    [Fact]
    public void CompareKeepsSummaryCoverageSeparateFromMissingContributorEvidence()
    {
        var summary = FrameTimingCaptureSummary.Create(1, 100, 200, 1000, 100, 0, 0, true, []);
        var options = new FrameTimingCaptureOptions(
            TimeSpan.Zero, null, new(60, FrameTimingSource.DxgiPresent, false, false, "fixture", "test", null), new("", "", false));
        var capture = new FrameTimingFrozenCapture(options, FrameTimingCaptureStopReason.Manual, summary, 100, [], true);
        var details = Details([Row(1, DetailPhase.PluginUpdateHandler, 170)]) with { Pending = 1, Dropped = 2, Evicted = 3, Unmapped = 4 };
        var cancellation = TestContext.Current.CancellationToken;
        var a = FrameTimingCaptureComparison.Analyze(capture, null, cancellation);
        var b = FrameTimingCaptureComparison.Analyze(
            capture with { Details = details, Options = options with { Details = details.Groups } }, null, cancellation);
        var comparison = FrameTimingCaptureComparison.Compare(a, b);
        Assert.Contains(FrameTimingComparisonLimit.ContributorGroupsDiffer, comparison.Limits);
        Assert.Contains(FrameTimingComparisonLimit.IncompleteContributorCoverage, comparison.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.IncompleteCoverage, comparison.Limits);
        Assert.Null(comparison.Baseline.Details);
        var evidence = Assert.IsType<FrameTimingDetailProjection>(comparison.Candidate.Details);
        Assert.False(evidence.Complete);
        Assert.Equal(1, evidence.Pending);
        Assert.Equal(2, evidence.Dropped);
        Assert.Equal(3, evidence.Evicted);
        Assert.Equal(4, evidence.Unmapped);
        Assert.Empty(evidence.Distributions);
        Assert.Equal(170, Assert.Single(evidence.Progress).StartTick);
    }

    [Fact]
    public void ProjectionIsBoundedAndCancelable()
    {
        var rows = Enumerable.Range(1, 1024).Select(id => Row(id, DetailPhase.Step, 125)).ToImmutableArray();
        var projection = Analyze(rows);
        Assert.True(projection.Truncated);
        Assert.Equal(256, projection.Progress.Length);
        var summary = FrameTimingCaptureSummary.Create(1, 100, 200, 1000, 100, 0, 0, true, []);
        Assert.Throws<OperationCanceledException>(() =>
            FrameTimingDetailProjection.Create(Details(rows), summary, new CancellationToken(canceled: true)));
    }

    private static FrameTimingDetailProjection Analyze(ImmutableArray<DetailRecord> rows) =>
        FrameTimingDetailProjection.Create(Details(rows), FrameTimingCaptureSummary.Create(1, 100, 200, 1000, 100, 0, 0, true, []),
                                           TestContext.Current.CancellationToken);

    private static FrameTimingDetails Details(ImmutableArray<DetailRecord> rows) =>
        new(DetailGroup.All, rows, [new("Fixture", 1), new("Fixture", 2)], 0, 0, 0, 100, 0);

    private static DetailRecord Row(long id, DetailPhase phase, long start, long end = 0, int thread = 1, long parent = 0, long root = 0) =>
        new(id, parent, root != 0 ? root : parent != 0 ? parent : id, start, end, 0, 0, thread, end == 0 ? 0 : thread,
            0, -1, -1, 0, 0, 0, phase, FrameTimingSource.None, DetailPass.Unknown, end == 0 ? DetailResult.Unknown : DetailResult.Completed);
}
