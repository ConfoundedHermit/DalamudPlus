using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingCaptureFileTests : IDisposable
{
    private const long Start = 1000;
    private const long Cutoff = Start + 60000;
    private const long LastEntry = Start + 58000;
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("dalamud-frametime-");

    [Fact]
    public void VersionOneSmokeCaptureComparesWithItsOriginalMeasurementsAndLimits()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Utility", "Fixtures", "frame-timing-v1-smoke.frametime");
        var cancellationToken = TestContext.Current.CancellationToken;
        var result = FrameTimingCaptureComparison.Compare(
            FrameTimingCaptureComparison.Read(path, cancellationToken),
            FrameTimingCaptureComparison.Read(path, cancellationToken));

        Assert.Equal(result.Baseline, result.Candidate);
        Assert.True(result.Baseline.CoverageComplete);
        Assert.Equal(4, result.Baseline.RecordCount);
        Assert.False(result.Baseline.HasReducedCollectorValidation);
        Assert.False(result.Candidate.HasReducedCollectorValidation);

        var cadence = Assert.Single(result.Cadence, row => row.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal(new FrameTimingComparedCount(1, 1), cadence.Statistics.Count);
        Assert.Equal(new FrameTimingComparedMeasurement(20, 20), cadence.Statistics.P50);
        Assert.Equal(0d, cadence.Statistics.P50.Delta);
        Assert.Equal(0d, cadence.Statistics.P50.PercentChange);
        Assert.Equal(new FrameTimingComparedCount(1, 1), cadence.Statistics.OverBudget);
        Assert.Equal(new FrameTimingComparedMeasurement(880, 880), cadence.TrailingGap);
        Assert.True(cadence.Baseline?.TrailingGapIsLowerBound);
        Assert.True(cadence.Candidate?.TrailingGapIsLowerBound);

        var elapsed = Assert.Single(result.Phases, row => row.Span == FrameTimingSpan.FrameworkUpdate);
        Assert.Equal(new FrameTimingComparedCount(2, 2), elapsed.Statistics.Count);
        Assert.Equal(new FrameTimingComparedMeasurement(5, 5), elapsed.Statistics.P50);
        Assert.Equal(new FrameTimingComparedMeasurement(8, 8), elapsed.Statistics.Max);
        Assert.Null(result.Replay.MainUiAge.P50.Baseline);
        Assert.Null(result.Replay.MainUiAge.P50.Candidate);

        Assert.Contains(FrameTimingComparisonLimit.LegacyTrackingNotRecordedDuringCapture, result.Limits);
        Assert.Contains(FrameTimingComparisonLimit.ClosedWindowNotQualified, result.Limits);
        Assert.Contains(FrameTimingComparisonLimit.OperatorConfirmationMissing, result.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.IncompleteCoverage, result.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.BaselineCollectorValidationReduced, result.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.CandidateCollectorValidationReduced, result.Limits);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SixtySecondCaptureRoundTripsTrailingGapAndLiveDistributions(bool possibleLossAfterLastEntry, bool dropOutsideRange)
    {
        var capture = MakeCapture(possibleLossAfterLastEntry, dropOutsideRange: dropOutsideRange);
        var original = Analyze(capture);
        var notes = new FrameTimingCaptureNotes("Fixed route\nWarmup 5 min", "GPU, driver and host", true);
        var output = this.PathFor("capture.frametime");
        FrameTimingCaptureFile.Write(output, capture, notes);
        var loaded = FrameTimingCaptureFile.Read(output);
        var offline = Analyze(loaded.Capture);
        var originalUpdate = original.Cadence.Single(item => item.Source == FrameTimingSource.FrameworkUpdate);
        var offlineUpdate = offline.Cadence.Single(item => item.Source == FrameTimingSource.FrameworkUpdate);

        Assert.Equal(1000, offline.Summary.ClockFrequency);
        Assert.Equal(capture.Options with { Notes = notes }, loaded.Capture.Options);
        Assert.Equal(capture.Qualification, loaded.Capture.Qualification);
        Assert.Equal(capture.StopReason, loaded.Capture.StopReason);
        Assert.Equal(possibleLossAfterLastEntry || dropOutsideRange ? 1 : 0, loaded.Capture.Summary.DroppedRecords);
        Assert.True(loaded.Capture.Summary.ReadValidated);
        Assert.Equal<FrameTimingRecord>(capture.Summary.Records, loaded.Capture.Summary.Records);
        Assert.Equal<FrameTimingRecord>(capture.LeadInEvidence, loaded.Capture.LeadInEvidence);
        Assert.Equal(60, offline.DurationSeconds);
        Assert.Equal(original.CoverageComplete, offline.CoverageComplete);
        Assert.Equal(originalUpdate.CoverageComplete, offlineUpdate.CoverageComplete);
        Assert.Equal(new FrameTimingStatistics(4, 10, 57950, 57950, 57950, 2), offlineUpdate.Samples.Statistics);
        Assert.Equal(originalUpdate.Samples.Statistics, offlineUpdate.Samples.Statistics);
        Assert.Equal(2000, offlineUpdate.TrailingGapMilliseconds);
        Assert.Equal(!possibleLossAfterLastEntry, offlineUpdate.TrailingGapIsLowerBound);
        Assert.Equal(originalUpdate.UnfinishedEntry, offlineUpdate.UnfinishedEntry);
        Assert.Equal(1, Assert.Single(offline.Phases).Samples.Statistics.Count);

        var frozen = FrameTimingCaptureComparison.Analyze(capture, notes);
        var exported = FrameTimingCaptureComparison.Read(output, TestContext.Current.CancellationToken);
        Assert.Equal(frozen.Metadata, exported.Metadata);
        Assert.Equal(notes, exported.Metadata.Notes);
        Assert.False(capture.Options.Notes.ConfirmClosedControls);
        Assert.Equal<FrameTimingComparisonCadence>(frozen.Cadence, exported.Cadence);
        Assert.Equal<FrameTimingComparisonPhase>(frozen.Phases, exported.Phases);
        Assert.Equal(frozen.Replay, exported.Replay);

        var comparison = FrameTimingCaptureComparison.Compare(frozen, exported);
        var update = Assert.Single(comparison.Cadence, item => item.Source == FrameTimingSource.FrameworkUpdate);
        var evidence = Assert.Single(exported.Cadence, item => item.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal(5, evidence.EntryCount);
        Assert.Equal(0, evidence.UnconfirmedIntervalCount);
        Assert.Equal(!possibleLossAfterLastEntry, evidence.TrailingGapIsLowerBound);
        Assert.Equal(originalUpdate.UnfinishedEntry?.Span, evidence.UnfinishedEntry?.Span);
        Assert.Equal(originalUpdate.UnfinishedEntry?.ThreadId, evidence.UnfinishedEntry?.ThreadId);
        Assert.Equal(2000, update.TrailingGap.Baseline);
        Assert.Equal(2000, update.TrailingGap.Candidate);
        Assert.Equal(0, update.TrailingGap.Delta);
        Assert.Equal(4, update.Statistics.Count.Baseline);
        Assert.Equal(4, update.Statistics.Count.Candidate);
        Assert.Equal(2, update.Statistics.OverBudget.Candidate);
    }

    [Fact]
    public void LegacyCadenceBoundStillAppliesToAllSources()
    {
        const long bound = 1120;
        var update1 = Entry(1, 1100);
        var update2 = Entry(2, bound);
        var present1 = update1 with { OperationId = 3, Source = FrameTimingSource.DxgiPresent, Span = FrameTimingSpan.OverlayCallback };
        var present2 = present1 with { OperationId = 4, StartTick = bound, EndTick = bound };
        var summary = FrameTimingCaptureSummary.Create(
            2, Start, Cutoff, 1000, 16, 0, 0, false, [update1, update2, present1, present2],
            cadenceReadValidated: true, cadenceUncertainFromTick: bound);
        var fixture = MakeCapture(false);
        var path = this.PathFor("legacy-cadence-bound.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));

        var header = File.ReadLines(path).Skip(1).First();
        Assert.Contains("\"cadenceUncertainFromTick\":1120", header);
        Assert.DoesNotContain("\"cadenceUncertainty\"", header);
        var loaded = FrameTimingCaptureFile.Read(path).Capture.Summary;
        Assert.False(loaded.ReadValidated);
        Assert.All(loaded.Recovery.Operations, operation => Assert.True(operation.CompletionUnknown));
        Assert.All(loaded.Cadence, series =>
        {
            Assert.Equal(bound, series.UncertainFromTick);
            Assert.False(series.CoverageComplete);
            Assert.Empty(series.Intervals);
        });
    }

    [Theory]
    [InlineData(true, true, 1099, "outside its retained MainRender parent")]
    [InlineData(true, true, 1100, null)]
    [InlineData(true, false, 1050, "outside its retained MainRender parent")]
    [InlineData(false, true, 1074, "outside its callback")]
    [InlineData(false, true, 1075, null)]
    [InlineData(false, false, 999, null)]
    public void ReaderChecksExplicitReplayEntryAgainstRetainedEnclosingBounds(bool keepRender, bool keepCallback, int entryTick, string? error)
    {
        const long finalized = 900;
        var callback = new FrameTimingRecord(1, 1075, 1075, 1, FrameTimingSource.DxgiPresent,
                                             FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence);
        var render = callback with { StartTick = 1100, EndTick = 1250, Span = FrameTimingSpan.MainRender,
                                     Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        var replay = render with { StartTick = 1200, EndTick = 1210, Span = FrameTimingSpan.MainReplay,
                                     SnapshotId = 7, SnapshotAgeTicks = 1150 - finalized, SnapshotAgeSampleTick = 1150 };
        FrameTimingRecord[] records = [replay];
        if (keepRender)
            records = [..records, render];
        if (keepCallback)
            records = [..records, callback];

        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, records);
        var path = this.PathFor("replay-entry-parent-bounds.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        Assert.Contains(replay, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);

        var lines = File.ReadAllLines(path);
        var index = Array.FindIndex(lines, line => line.Contains("\"snapshotAgeSampleTick\":1150", StringComparison.Ordinal));
        Assert.True(index >= 2);
        // Keep the same finalization tick so only the retained enclosing bounds can invalidate this entry.
        lines[index] = lines[index].Replace("\"snapshotAgeSampleTick\":1150", $"\"snapshotAgeSampleTick\":{entryTick}", StringComparison.Ordinal)
                                   .Replace("\"snapshotAgeTicks\":250", $"\"snapshotAgeTicks\":{entryTick - finalized}", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        if (error is null)
        {
            Assert.Contains(replay with { SnapshotAgeSampleTick = entryTick, SnapshotAgeTicks = entryTick - finalized },
                            FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        }
        else
        {
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
        }
    }

    [Fact]
    public void ReplayAgeSampleRoundTripsSeparatelyFromElapsedBoundaryAndLegacyAge()
    {
        var legacyReplay = new FrameTimingRecord(
            1, 1100, 1110, 1, FrameTimingSource.None, FrameTimingSpan.MainReplay, FrameTimingRecordKind.Elapsed,
            FrameTimingOutcome.Completed, SnapshotId: 7, SnapshotAgeTicks: 200);
        var entry = new FrameTimingRecord(
            2, 1150, 1150, 1, FrameTimingSource.None, FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
            SnapshotId: 7, SnapshotAgeTicks: 250);
        var elapsed = legacyReplay with { OperationId = 3, StartTick = 1200, EndTick = 1210, SnapshotAgeTicks = 250, SnapshotAgeSampleTick = 1150 };
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, [legacyReplay, entry, elapsed]);
        var fixture = MakeCapture(false);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true);
        var path = this.PathFor("replay-age-sample.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        var rows = File.ReadAllLines(path);
        Assert.DoesNotContain("snapshotAgeSampleTick", Assert.Single(rows, row => row.Contains("\"operationId\":1,", StringComparison.Ordinal)));
        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.Equal<FrameTimingRecord>([legacyReplay, entry, elapsed], loaded.Summary.Records);
        var analysis = Analyze(loaded);
        Assert.Equal(2, analysis.CompletedReplays);
        Assert.Equal(2, analysis.MainUiAge.Statistics.Count);
        Assert.Equal(250, analysis.MainUiAge.Statistics.Max);
        Assert.Equal(10, Assert.Single(analysis.Phases).Samples.Statistics.Max);

        var elapsedRow = Array.FindIndex(rows, row => row.Contains("\"snapshotAgeSampleTick\":1150", StringComparison.Ordinal));
        Assert.True(elapsedRow > 0);
        rows[elapsedRow] = rows[elapsedRow].Replace("\"snapshotAgeSampleTick\":1150", "\"snapshotAgeSampleTick\":1201", StringComparison.Ordinal);
        File.WriteAllLines(path, rows);
        Assert.Contains("replay age sample tick", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Fact]
    public void ComparisonFlagsMismatchedSettingsAndCoverageAndIncludesDeltas()
    {
        var baseline = FrameTimingCaptureComparison.Analyze(MakeCapture(false));
        var candidate = FrameTimingCaptureComparison.Analyze(MakeCapture(true, targetRate: 100));
        var comparison = FrameTimingCaptureComparison.Compare(baseline, candidate);
        var update = Assert.Single(comparison.Cadence, item => item.Source == FrameTimingSource.FrameworkUpdate);

        Assert.Contains(FrameTimingComparisonLimit.TargetRatesDiffer, comparison.Limits);
        Assert.Contains(FrameTimingComparisonLimit.IncompleteCoverage, comparison.Limits);
        Assert.True(comparison.Baseline.CoverageComplete);
        Assert.False(comparison.Candidate.CoverageComplete);
        Assert.Equal(2, update.Statistics.OverBudget.Baseline);
        Assert.Equal(2, update.Statistics.OverBudget.Candidate);
        Assert.Equal(10, update.Statistics.P50.Baseline);
        Assert.Equal(10, update.Statistics.P50.Candidate);
        Assert.Equal(0, update.Statistics.P50.Delta);
        Assert.Equal(0, update.Statistics.P50.PercentChange);
    }

    [Fact]
    public void ComparisonUsesEachExportedClockAndBudget()
    {
        var baselinePath = this.PathFor("baseline.frametime");
        var candidatePath = this.PathFor("candidate.frametime");
        FrameTimingCaptureFile.Write(baselinePath, MakeComparisonCapture(1000, 20, 5, 10, 100));
        FrameTimingCaptureFile.Write(candidatePath, MakeComparisonCapture(2000, 50, 14, 30, 40));

        var cancellationToken = TestContext.Current.CancellationToken;
        var comparison = FrameTimingCaptureComparison.Compare(
            FrameTimingCaptureComparison.Read(baselinePath, cancellationToken), FrameTimingCaptureComparison.Read(candidatePath, cancellationToken));
        Assert.Equal(1000, comparison.Baseline.ClockFrequency);
        Assert.Equal(2000, comparison.Candidate.ClockFrequency);
        Assert.Equal(1, comparison.Baseline.DurationSeconds);
        Assert.Equal(1, comparison.Candidate.DurationSeconds);
        Assert.Equal(10, comparison.Baseline.BudgetMilliseconds);
        Assert.Equal(25, comparison.Candidate.BudgetMilliseconds);
        Assert.DoesNotContain(FrameTimingComparisonLimit.ActualTimingDiffers, comparison.Limits);

        var cadence = Assert.Single(comparison.Cadence, item => item.Source == FrameTimingSource.FrameworkUpdate).Statistics;
        Assert.Equal(20, cadence.P50.Baseline);
        Assert.Equal(25, cadence.P50.Candidate);
        Assert.Equal(5, cadence.P50.Delta);
        Assert.Equal(25, cadence.P50.PercentChange);
        Assert.Equal(cadence.P50, cadence.P95);
        Assert.Equal(cadence.P50, cadence.P99);
        Assert.Equal(cadence.P50, cadence.Max);
        Assert.Equal(1, cadence.OverBudget.Baseline);
        Assert.Equal(0, cadence.OverBudget.Candidate);
        Assert.Equal(-1, cadence.OverBudget.Delta);

        var phase = Assert.Single(comparison.Phases, item => item.Span == FrameTimingSpan.FrameworkUpdate).Statistics;
        Assert.Equal(5, phase.P50.Baseline);
        Assert.Equal(7, phase.P50.Candidate);
        Assert.Equal(2, phase.P50.Delta);
        Assert.Null(phase.OverBudget.Baseline);
        Assert.Null(phase.OverBudget.Candidate);
        var age = comparison.Replay.MainUiAge;
        Assert.Equal(10, age.P50.Baseline);
        Assert.Equal(15, age.P50.Candidate);
        Assert.Equal(5, age.P50.Delta);
        Assert.Equal(50, age.P50.PercentChange);
        Assert.Null(age.OverBudget.Baseline);
        Assert.Null(age.OverBudget.Candidate);
    }

    [Fact]
    public void ComparisonDistinguishesMissingSamplesFromZeroMeasurementsAndCounts()
    {
        var baseline = FrameTimingCaptureComparison.Analyze(MakeComparisonCapture(1000, 0, null, 0, 60));
        var candidate = FrameTimingCaptureComparison.Analyze(MakeComparisonCapture(1000, 12, 4, 6, 60, FrameTimingSource.ReShadeOverlay));
        var comparison = FrameTimingCaptureComparison.Compare(baseline, candidate);
        Assert.Contains(FrameTimingComparisonLimit.PresentationSourcesDiffer, comparison.Limits);

        var update = Assert.Single(comparison.Cadence, item => item.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal(0, update.Statistics.P50.Baseline);
        Assert.Equal(12, update.Statistics.P50.Candidate);
        Assert.Equal(12, update.Statistics.P50.Delta);
        Assert.Null(update.Statistics.P50.PercentChange);
        var age = comparison.Replay.MainUiAge.P50;
        Assert.Equal(0, age.Baseline);
        Assert.Equal(6, age.Delta);
        Assert.Null(age.PercentChange);

        var phase = Assert.Single(comparison.Phases, item => item.Span == FrameTimingSpan.FrameworkUpdate).Statistics;
        Assert.Null(phase.Count.Baseline);
        Assert.Equal(1, phase.Count.Candidate);
        Assert.Null(phase.Count.Delta);
        Assert.Null(phase.P50.Baseline);
        Assert.Equal(4, phase.P50.Candidate);
        Assert.Null(phase.P50.Delta);
        Assert.Null(phase.P50.PercentChange);

        var dxgi = Assert.Single(comparison.Cadence, item => item.Source == FrameTimingSource.DxgiPresent);
        Assert.NotNull(dxgi.Baseline);
        Assert.Null(dxgi.Candidate);
        Assert.Equal(0, dxgi.Statistics.Count.Baseline);
        Assert.Null(dxgi.Statistics.Count.Candidate);
        Assert.Equal(0, dxgi.Statistics.OverBudget.Baseline);
        Assert.Null(dxgi.Statistics.OverBudget.Candidate);
        Assert.Null(dxgi.TrailingGap.Baseline);
    }

    [Fact]
    public void ComparisonReadsDifferentCollectorProvenanceButRejectsUnsupportedMetrics()
    {
        var path = this.PathFor("versioned.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var cancellationToken = TestContext.Current.CancellationToken;
        var baseline = FrameTimingCaptureComparison.Read(path, cancellationToken);
        var lines = File.ReadAllLines(path);
        lines[1] = lines[1].Replace($"\"collectorVersion\":{FrameTimingCaptureFile.CollectorVersion}", "\"collectorVersion\":99", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        var candidate = FrameTimingCaptureComparison.Read(path, cancellationToken);
        var comparison = FrameTimingCaptureComparison.Compare(baseline, candidate);
        Assert.Equal(FrameTimingCaptureFile.CollectorVersion, comparison.Baseline.CollectorVersion);
        Assert.Equal(99, comparison.Candidate.CollectorVersion);
        Assert.False(comparison.Baseline.HasReducedCollectorValidation);
        Assert.True(comparison.Candidate.HasReducedCollectorValidation);
        Assert.Contains(FrameTimingComparisonLimit.CollectorVersionsDiffer, comparison.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.BaselineCollectorValidationReduced, comparison.Limits);
        Assert.Contains(FrameTimingComparisonLimit.CandidateCollectorValidationReduced, comparison.Limits);
        var update = Assert.Single(comparison.Cadence, item => item.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal(new FrameTimingComparedMeasurement(10, 10), update.Statistics.P50);

        var reversed = FrameTimingCaptureComparison.Compare(candidate, baseline);
        Assert.True(reversed.Baseline.HasReducedCollectorValidation);
        Assert.False(reversed.Candidate.HasReducedCollectorValidation);
        Assert.Contains(FrameTimingComparisonLimit.CollectorVersionsDiffer, reversed.Limits);
        Assert.Contains(FrameTimingComparisonLimit.BaselineCollectorValidationReduced, reversed.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.CandidateCollectorValidationReduced, reversed.Limits);

        var matchingUnknownCollectors = FrameTimingCaptureComparison.Compare(candidate, candidate);
        Assert.True(matchingUnknownCollectors.Baseline.HasReducedCollectorValidation);
        Assert.True(matchingUnknownCollectors.Candidate.HasReducedCollectorValidation);
        Assert.DoesNotContain(FrameTimingComparisonLimit.CollectorVersionsDiffer, matchingUnknownCollectors.Limits);
        Assert.Contains(FrameTimingComparisonLimit.BaselineCollectorValidationReduced, matchingUnknownCollectors.Limits);
        Assert.Contains(FrameTimingComparisonLimit.CandidateCollectorValidationReduced, matchingUnknownCollectors.Limits);
        var matchingUpdate = Assert.Single(matchingUnknownCollectors.Cadence, item => item.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal(update.Statistics.P50, matchingUpdate.Statistics.P50);

        lines[1] = lines[1].Replace("\"metricVersion\":1", "\"metricVersion\":2", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);
        var error = Assert.Throws<InvalidDataException>(() => FrameTimingCaptureComparison.Read(path, cancellationToken));
        Assert.Contains("Incompatible metric definitions", error.Message);
    }

    [Fact]
    public void ComparisonProjectionPreservesStatisticsFromAllSamples()
    {
        const int sampleCount = 12;
        var records = Enumerable.Range(0, sampleCount).SelectMany(i =>
        {
            var tick = Start + (20 * i) + (i % 5);
            var update = Entry((2 * i) + 1, tick);
            var replay = new FrameTimingRecord((2 * i) + 2, tick + 1, tick + 3 + i, 1, FrameTimingSource.None,
                                               FrameTimingSpan.MainReplay, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                               SnapshotId: i + 1, SnapshotAgeTicks: i + 3);
            return new[]
            {
                update,
                update with { EndTick = tick + 1, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed },
                replay,
            };
        }).ToArray();
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 64, 0, 0, true, records);
        var fixture = MakeCapture(false);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true);
        var full = Analyze(capture);
        var projected = FrameTimingCaptureComparison.Analyze(capture);
        var fullUpdate = Assert.Single(full.Cadence, series => series.Source == FrameTimingSource.FrameworkUpdate);
        var projectedUpdate = Assert.Single(projected.Cadence, series => series.Source == FrameTimingSource.FrameworkUpdate);
        var fullReplay = Assert.Single(full.Phases, phase => phase.Span == FrameTimingSpan.MainReplay);
        var projectedReplay = Assert.Single(projected.Phases, phase => phase.Span == FrameTimingSpan.MainReplay);

        Assert.Equal(sampleCount - 1, fullUpdate.Samples.Seconds.Length);
        Assert.Equal(sampleCount, fullReplay.Samples.Seconds.Length);
        Assert.Equal(sampleCount, full.MainUiAge.Seconds.Length);
        Assert.Equal(fullUpdate.Samples.Statistics, projectedUpdate.Statistics);
        Assert.Equal(fullReplay.Samples.Statistics, projectedReplay.Statistics);
        Assert.Equal(full.MainUiAge.Statistics, projected.Replay.MainUiAge);

        var comparison = FrameTimingCaptureComparison.Compare(projected, projected);
        var replay = Assert.Single(comparison.Phases, phase => phase.Span == FrameTimingSpan.MainReplay);
        Assert.Equal(sampleCount, replay.Statistics.Count.Baseline);
        Assert.Equal(sampleCount, replay.Statistics.Count.Candidate);
        Assert.Equal(7, replay.Statistics.P50.Baseline);
        Assert.Equal(7, replay.Statistics.P50.Candidate);
        Assert.Equal(8, comparison.Replay.MainUiAge.P50.Baseline);
        Assert.Equal(8, comparison.Replay.MainUiAge.P50.Candidate);
        Assert.Equal(sampleCount, comparison.Replay.CompletedReplays.Baseline);
        Assert.Equal(0, comparison.Replay.CompletedReplays.Delta);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComparisonIdentifiesArmTimeLegacyTrackingAndLimits(bool differentArmTimeSamples)
    {
        var baseline = MakeCapture(false);
        var settings = baseline.Options.Settings with { FrameworkTrackingEnabled = differentArmTimeSamples };
        var candidate = baseline with { Options = baseline.Options with { Settings = settings } };
        var comparison = FrameTimingCaptureComparison.Compare(
            FrameTimingCaptureComparison.Analyze(baseline), FrameTimingCaptureComparison.Analyze(candidate));

        Assert.False(comparison.Baseline.Settings.DrawTrackingEnabled);
        Assert.False(comparison.Baseline.Settings.FrameworkTrackingEnabled);
        Assert.Equal(differentArmTimeSamples, comparison.Candidate.Settings.FrameworkTrackingEnabled);
        Assert.Contains(FrameTimingComparisonLimit.LegacyTrackingNotRecordedDuringCapture, comparison.Limits);
        const FrameTimingComparisonLimit mismatch = FrameTimingComparisonLimit.LegacyTrackingSamplesDiffer;
        if (differentArmTimeSamples)
            Assert.Contains(mismatch, comparison.Limits);
        else
            Assert.DoesNotContain(mismatch, comparison.Limits);
    }

    [Fact]
    public void ExportDoesNotReplaceExistingFilesAndCanBeRetriedWithNotes()
    {
        var capture = MakeCapture(false);
        var existing = this.PathFor("existing.frametime");
        File.WriteAllText(existing, "existing data");
        Assert.ThrowsAny<IOException>(() => FrameTimingCaptureFile.Write(existing, capture));
        Assert.Equal("existing data", File.ReadAllText(existing));
        Assert.Equal(existing, Assert.Single(this.directory.EnumerateFiles()).FullName);

        var notes = new FrameTimingCaptureNotes("Fixed route\nWarmup 5 min", "GPU, driver and host", true);
        var next = this.PathFor("new.frametime");
        FrameTimingCaptureFile.Write(next, capture, notes);
        var loaded = FrameTimingCaptureFile.Read(next).Capture;
        Assert.Equal(notes, loaded.Options.Notes);
        Assert.False(capture.Options.Notes.ConfirmClosedControls);
        Assert.Equal(capture.Qualification, loaded.Qualification);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharingViolationRetriesAfterTheHandleIsReleased(bool publish)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var source = this.PathFor("sharing-source.frametime");
        var destination = this.PathFor("sharing-destination.frametime");
        var capture = MakeCapture(false);
        FrameTimingCaptureFile.Write(source, capture);
        using var held = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None);
        var attempts = 0;
        var result = FrameTimingCaptureFile.RetrySharingViolation(() =>
        {
            try
            {
                if (publish)
                {
                    File.Move(source, destination, overwrite: false);
                    return destination;
                }

                using var opened = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                return source;
            }
            finally
            {
                // The first attempt is guaranteed to face a sharing violation, not a scheduling delay.
                if (++attempts == 1)
                    held.Dispose();
            }
        });

        Assert.Equal(2, attempts);
        Assert.Equal(capture.Qualification, FrameTimingCaptureFile.Read(result).Capture.Qualification);
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, 1)]
    public void SharingViolationRetryIsBoundedAndDoesNotRetryAnExistingDestination(bool sourceLocked, int expectedAttempts)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var source = this.PathFor("sharing-source.frametime");
        var destination = this.PathFor("sharing-destination.frametime");
        File.WriteAllText(source, "new capture");
        if (!sourceLocked)
            File.WriteAllText(destination, "existing capture");

        using var held = sourceLocked ? File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        var attempts = 0;
        Assert.ThrowsAny<IOException>(() => FrameTimingCaptureFile.RetrySharingViolation(() =>
        {
            attempts++;
            File.Move(source, destination, overwrite: false);
            return true;
        }));

        Assert.Equal(expectedAttempts, attempts);
        Assert.True(File.Exists(source));
        if (sourceLocked)
            Assert.False(File.Exists(destination));
        else
            Assert.Equal("existing capture", File.ReadAllText(destination));
    }

    [Theory]
    [InlineData("\"cutoffTick\":61000", "\"cutoffTick\":121000", "deadline")]
    [InlineData("\"startTick\":1000", "\"startTick\":1001", "start")]
    [InlineData("\"duration\":\"00:01:00\"", "\"duration\":null", "duration")]
    [InlineData("\"clockFrequency\":1000", "\"clockFrequency\":9223372036854775807", "clock's range")]
    public void ReaderRejectsInconsistentDeadlineMetadata(string valid, string invalid, string error)
    {
        var path = this.PathFor("deadline-metadata.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);
        Assert.Contains(valid, lines[1]);
        lines[1] = lines[1].Replace(valid, invalid, StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(1000L, 121000L, "Manual", true, "deadline")]
    [InlineData(1000L, 61000L, "Capacity", true, "deadline")]
    [InlineData(999L, 60999L, "Shutdown", true, "start")]
    [InlineData(1001L, 60999L, "Manual", false, "start")]
    [InlineData(1000L, 60999L, "Manual", true, null)]
    [InlineData(1000L, 121000L, "Manual", false, null)]
    public void ReaderChecksCaptureTimingForNonDeadlineStops(long start, long cutoff, string reason, bool timed, string? error)
    {
        var path = this.PathFor("non-deadline-metadata.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);
        Assert.Contains($"\"startTick\":{Start},\"cutoffTick\":{Cutoff}", lines[1]);
        Assert.Contains("\"stopReason\":\"Deadline\"", lines[1]);
        lines[1] = lines[1].Replace($"\"startTick\":{Start},\"cutoffTick\":{Cutoff}", $"\"startTick\":{start},\"cutoffTick\":{cutoff}", StringComparison.Ordinal)
                           .Replace("\"stopReason\":\"Deadline\"", $"\"stopReason\":\"{reason}\"", StringComparison.Ordinal);
        if (!timed)
            lines[1] = lines[1].Replace("\"duration\":\"00:01:00\"", "\"duration\":null", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        if (error is null)
        {
            var loaded = FrameTimingCaptureFile.Read(path).Capture;
            Assert.Equal(FrameTimingCaptureStopReason.Manual, loaded.StopReason);
            Assert.Equal(start, loaded.Summary.RetainedFromTick);
            Assert.Equal(cutoff, loaded.Summary.CutoffTick);
            Assert.Equal(timed, loaded.Options.Duration.HasValue);
        }
        else
        {
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(10L, 11L, 12L)]
    [InlineData(long.MaxValue - 1, long.MaxValue, long.MaxValue)]
    public void DeadlineRoundTripUsesIndependentRoundedTicksAndSaturatingAddition(long armedTick, long startTick, long cutoffTick)
    {
        var fixture = MakeCapture(false);
        var options = fixture.Options with { LeadIn = TimeSpan.FromMicroseconds(500), Duration = TimeSpan.FromMicroseconds(500) };
        var summary = FrameTimingCaptureSummary.Create(2, startTick, cutoffTick, 1000, 32, 0, 0, true, []);
        var path = this.PathFor("rounded-deadline.frametime");
        FrameTimingCaptureFile.Write(path, new(options, FrameTimingCaptureStopReason.Deadline, summary, armedTick, [], true));

        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.Equal(startTick, loaded.Summary.RetainedFromTick);
        Assert.Equal(cutoffTick, loaded.Summary.CutoffTick);
        Assert.Equal(FrameTimingCaptureStopReason.Deadline, loaded.StopReason);
    }

    [Fact]
    public void ManualStopDuringLeadInRoundTripsWithAnEmptyMeasuredRange()
    {
        var fixture = MakeCapture(false);
        const long cutoff = Start - 250;
        var summary = FrameTimingCaptureSummary.Create(2, cutoff, cutoff, 1000, 32, 0, 0, true, []);
        var path = this.PathFor("stopped-in-lead-in.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, FrameTimingCaptureStopReason.Manual, summary, fixture.ArmedTick, [], true));

        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.Equal(FrameTimingCaptureStopReason.Manual, loaded.StopReason);
        Assert.Equal(cutoff, loaded.Summary.RetainedFromTick);
        Assert.Equal(cutoff, loaded.Summary.CutoffTick);
        Assert.Empty(loaded.Summary.Records);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    public void ExportRetainsRawClosedWindowPublicationAndReplayEvidence(long generation)
    {
        var fixture = MakeCapture(false);
        var hidden = Evidence(1, 650, FrameTimingSpan.CaptureControlsHidden) with { ControlsGeneration = generation };
        var publication = Evidence(2, 800, FrameTimingSpan.CaptureHiddenPublication, FrameTimingSource.KernelPresent) with
        {
            SnapshotId = 7,
            ControlsClosedTick = 700,
            ControlsGeneration = generation,
        };
        var replay = Evidence(3, 1100, FrameTimingSpan.CaptureReplayEntry) with { SnapshotId = 7, SnapshotAgeTicks = 350 };
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [replay]);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, Start - 500, [hidden, publication], true);
        var path = this.PathFor("closed.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, loaded.Qualification.Status);
        Assert.Equal(650, loaded.Qualification.ObservedCloseTick);
        Assert.Equal(7, loaded.Qualification.VerifiedSnapshotId);
        Assert.Equal(800, loaded.Qualification.PublicationTick);
        Assert.Equal(1, loaded.Qualification.ReplayEntries);
        Assert.Equal<FrameTimingRecord>([hidden, publication], loaded.LeadInEvidence);
        Assert.Equal(replay, Assert.Single(loaded.Summary.Records));

        static FrameTimingRecord Evidence(long operationId, long tick, FrameTimingSpan span, FrameTimingSource source = FrameTimingSource.None) =>
            new(operationId, tick, tick, 1, source, span, FrameTimingRecordKind.Point);
    }

    [Fact]
    public void ReaderCannotQualifyAVisibilityGenerationAsBothVisibleAndHidden()
    {
        var fixture = MakeCapture(false);
        var visible = new FrameTimingRecord(1, 650, 650, 1, FrameTimingSource.None,
                                            FrameTimingSpan.CaptureControlsVisible, FrameTimingRecordKind.Point, ControlsGeneration: 16);
        var publication = new FrameTimingRecord(2, 800, 800, 1, FrameTimingSource.KernelPresent,
                                                FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                                SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 700, ControlsGeneration: 24);
        var replay = new FrameTimingRecord(3, 1100, 1100, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                           SnapshotId: 7, SnapshotAgeTicks: 350);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [replay]);
        var path = this.PathFor("conflicting-visibility-generation.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [visible, publication], true));

        var baseline = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(baseline.Summary.CoverageComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, baseline.Qualification.Status);

        var lines = File.ReadAllLines(path);
        Assert.Contains("\"span\":\"CaptureControlsVisible\"", lines[2]);
        Assert.Contains("\"controlsGeneration\":16", lines[2]);
        lines[2] = lines[2].Replace("\"controlsGeneration\":16", "\"controlsGeneration\":24", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("qualification does not match", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(40, 650, 690, false)]
    [InlineData(40, 650, 800, false)]
    [InlineData(40, 700, 800, true)]
    [InlineData(40, 720, 800, true)]
    [InlineData(16, 720, 800, false)]
    public void ReaderRequiresHiddenBuildToFollowClosureInBothTickAndGeneration(
        int hiddenGeneration, int hiddenBuildTick, int publicationTick, bool qualifies)
    {
        var fixture = MakeCapture(false);
        var close = new FrameTimingRecord(1, 700, 700, 1, FrameTimingSource.None,
                                          FrameTimingSpan.CaptureControlsHidden, FrameTimingRecordKind.Point, ControlsGeneration: 24);
        var publication = new FrameTimingRecord(2, publicationTick, publicationTick, 1, FrameTimingSource.KernelPresent,
                                                FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                                SnapshotId: 7, SnapshotAgeTicks: 10, ControlsClosedTick: hiddenBuildTick,
                                                ControlsGeneration: hiddenGeneration);
        var replay = new FrameTimingRecord(3, 1100, 1100, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                           SnapshotId: 8, SnapshotAgeTicks: 300);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [replay]);
        var path = this.PathFor("hidden-build-closure-order.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [publication, close], true));

        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(loaded.Summary.CoverageComplete);
        Assert.Equal(700, loaded.Qualification.ObservedCloseTick);
        Assert.Equal(qualifies ? FrameTimingCaptureQualificationStatus.Qualified : FrameTimingCaptureQualificationStatus.Unknown,
                     loaded.Qualification.Status);
        Assert.Equal(qualifies ? 7L : null, loaded.Qualification.VerifiedSnapshotId);

        if (!qualifies && hiddenGeneration > close.ControlsGeneration)
        {
            var lines = File.ReadAllLines(path);
            Assert.Contains("\"status\":\"Unknown\"", lines[1]);
            lines[1] = lines[1].Replace("\"status\":\"Unknown\"", "\"status\":\"Qualified\"", StringComparison.Ordinal)
                               .Replace("\"verifiedSnapshotId\":null", "\"verifiedSnapshotId\":7", StringComparison.Ordinal)
                               .Replace("\"publicationTick\":null", $"\"publicationTick\":{publicationTick}", StringComparison.Ordinal);
            File.WriteAllLines(path, lines);

            Assert.Contains("qualification does not match", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
        }
    }

    [Theory]
    [InlineData("\"hasCaptureControls\":false", "\"hasCaptureControls\":true", "Hidden publication cannot contain capture controls")]
    [InlineData("\"outcome\":\"Unknown\"", "\"outcome\":\"Failed\"", "Hidden publication must have an Unknown outcome")]
    [InlineData("\"outcome\":\"Unknown\"", "\"outcome\":\"Completed\"", "Hidden publication must have an Unknown outcome")]
    public void ReaderRejectsContradictoryHiddenPublication(string original, string replacement, string error)
    {
        var fixture = MakeCapture(false);
        var publication = new FrameTimingRecord(1, 800, 800, 1, FrameTimingSource.KernelPresent,
                                                FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                                SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 700);
        var replay = new FrameTimingRecord(2, 1100, 1100, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                           SnapshotId: 7, SnapshotAgeTicks: 350);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [replay]);
        var path = this.PathFor("contradictory-publication.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [publication], true));

        var baseline = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(baseline.Summary.CoverageComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, baseline.Qualification.Status);

        var lines = File.ReadAllLines(path);
        Assert.Contains("\"span\":\"CaptureHiddenPublication\"", lines[2]);
        Assert.Contains(original, lines[2]);
        lines[2] = lines[2].Replace(original, replacement, StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(false, 750, true)]
    [InlineData(true, 750, true)]
    [InlineData(false, 775, false)]
    [InlineData(true, 775, false)]
    public void ReaderChecksHiddenBuildObservationAgainstSnapshotFinalization(bool publicationHasAge, int hiddenBuildTick, bool canRead)
    {
        var fixture = MakeCapture(false);
        var close = new FrameTimingRecord(1, 650, 650, 1, FrameTimingSource.None,
                                          FrameTimingSpan.CaptureControlsHidden, FrameTimingRecordKind.Point);
        var publication = new FrameTimingRecord(2, 800, 800, 1, FrameTimingSource.KernelPresent,
                                                FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                                SnapshotId: 7, SnapshotAgeTicks: publicationHasAge ? 50 : null, ControlsClosedTick: 700);
        var replay = new FrameTimingRecord(3, 1100, 1100, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                           SnapshotId: 7, SnapshotAgeTicks: 350);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [replay]);
        var path = this.PathFor("hidden-build.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [close, publication], true));

        var baseline = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(baseline.Summary.CoverageComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, baseline.Qualification.Status);

        var lines = File.ReadAllLines(path);
        const string original = "\"controlsClosedTick\":700";
        Assert.Contains("\"span\":\"CaptureHiddenPublication\"", lines[3]);
        Assert.Contains(original, lines[3]);
        lines[3] = lines[3].Replace(original, $"\"controlsClosedTick\":{hiddenBuildTick}", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        if (canRead)
            Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, FrameTimingCaptureFile.Read(path).Capture.Qualification.Status);
        else
            Assert.Contains("hidden build observation follows snapshot finalization", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void RecoveryDistinguishesLostCompletionsFromLaterOpenOperations(bool validated, bool cadenceOnlyPending)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.CreateOwned(
            2, Start, Cutoff, 1000, 32, 1, 0, validated,
            [Entry(1, Start + 10), Entry(2, Start + 100) with { ThreadId = 2 }],
            nonCadenceLosses: [new(Start + 20, Start + 50)], cadenceReadValidated: cadenceOnlyPending,
            cancellationToken: cancellationToken, completionReadValidated: cadenceOnlyPending);
        var frozen = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true);
        var path = this.PathFor("open.frametime");
        FrameTimingCaptureFile.Write(path, frozen);
        var recovery = FrameTimingCaptureComparison.Read(path, cancellationToken).Metadata.Recovery;
        Assert.Equal(frozen.Recovery, recovery);
        Assert.False(recovery.CoverageComplete);
        Assert.True(Assert.Single(recovery.Operations, row => row.OperationId == 1).CompletionUnknown);
        Assert.Equal(!validated && !cadenceOnlyPending, Assert.Single(recovery.Operations, row => row.OperationId == 2).CompletionUnknown);

        if (cadenceOnlyPending)
        {
            RewriteCollectorVersion(path, 3);
            var error = Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path, cancellationToken));
            Assert.Contains("Invalid frame timing capture metadata", error.Message);
        }
    }

    [Fact]
    public void RecoveryBoundsOnlyTheProjectionAndPreservesEveryEntryOnDisk()
    {
        var fixture = MakeCapture(false);
        const int count = FrameTimingRecovery.MaximumOperations + 1;
        var records = Enumerable.Range(1, count).Select(i => Entry(i, Start + i)).ToArray();
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, count, 0, 0, true, records);
        var path = this.PathFor("bounded.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.Equal(count, loaded.Summary.Records.Count);
        Assert.True(loaded.Recovery.Truncated);
        Assert.Equal(FrameTimingRecovery.MaximumOperations, loaded.Recovery.Operations.Length);
        Assert.Equal(count, loaded.Recovery.Operations[0].OperationId);
    }

    [Fact]
    public void ReaderRejectsInvalidRendererParentAndTreatsLegacyReturnsAsUnavailable()
    {
        var fixture = MakeCapture(false);
        var replay = new FrameTimingRecord(3, Start + 10, Start + 10, 2, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point);
        var path = this.PathFor("renderer.frametime");
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true,
                                                        [Entry(1, Start), replay with { ReplayParentId = 1 }]);
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        Assert.Contains("parent operation", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);

        var legacy = this.PathFor("legacy.frametime");
        summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [replay]);
        FrameTimingCaptureFile.Write(legacy, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        RewriteCollectorVersion(legacy, 3);
        var loaded = FrameTimingCaptureFile.Read(legacy).Capture;
        Assert.False(loaded.Recovery.HasReplayEvidence);
        Assert.Empty(loaded.Recovery.Operations);
    }

    [Fact]
    public void ReaderRejectsIncompatibleDefinitionsAndTruncation()
    {
        var path = this.PathFor("capture.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);

        File.WriteAllLines(path, lines[..^1]);
        Assert.Contains("truncated", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);

        lines[1] = lines[1].Replace("\"metricVersion\":1", "\"metricVersion\":2", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);
        Assert.Contains("Incompatible metric definitions", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData("unreadRecords", "1")]
    [InlineData("droppedRecords", "2")]
    public void ReaderRejectsContradictoryRecordLossInValidatedHeader(string countProperty, string invalidCount)
    {
        var path = this.PathFor("capture.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);
        Assert.Contains("\"readValidated\":true", lines[1]);
        var original = $"\"{countProperty}\":0";
        Assert.Contains(original, lines[1]);
        lines[1] = lines[1].Replace(original, $"\"{countProperty}\":{invalidCount}", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("Invalid frame timing capture metadata", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData("\"KernelPresent, ReShadePresent\"")]
    [InlineData("\"FrameworkUpdate, KernelPresent\"")]
    [InlineData("\"KernelPresent\\u002C ReShadePresent\"")]
    [InlineData("\"7\"")]
    [InlineData("7")]
    [InlineData("\"UndeclaredSource\"")]
    public void ReaderRejectsCadenceSourcesThatAreNotSingleDeclaredNames(string invalidSource)
    {
        var path = this.PathFor("capture.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);
        var recordIndex = Array.FindIndex(lines, static line => line.Contains("\"kind\":\"Cadence\"", StringComparison.Ordinal));
        const string source = "\"source\":\"FrameworkUpdate\"";
        Assert.True(recordIndex >= 2);
        Assert.Contains(source, lines[recordIndex]);
        lines[recordIndex] = lines[recordIndex].Replace(source, $"\"source\":{invalidSource}", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("Malformed frame timing capture data", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData("kind", "Cadence", "Point")]
    [InlineData("span", "FrameworkUpdate", "OverlayCallback")]
    [InlineData("source", "FrameworkUpdate", "KernelPresent")]
    public void ReaderRejectsInvalidCallbackRecordBoundaries(string field, string originalValue, string invalidValue)
    {
        var path = this.PathFor("capture.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);
        var recordIndex = Array.FindLastIndex(lines, static line => line.Contains("\"kind\":\"Cadence\"", StringComparison.Ordinal));
        var original = $"\"{field}\":\"{originalValue}\"";
        Assert.True(recordIndex >= 2);
        Assert.Contains(original, lines[recordIndex]);
        lines[recordIndex] = lines[recordIndex].Replace(original, $"\"{field}\":\"{invalidValue}\"", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("Invalid timing record kind, span, or source", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData("Cadence")]
    [InlineData("Elapsed")]
    public void ReaderRejectsRepeatedCallbackRecordKind(string duplicateKind)
    {
        var path = this.PathFor("capture.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);
        Assert.Contains("\"kind\":\"Cadence\"", lines[^1]);
        lines[^1] = lines[^1][..^1] + $",\"kind\":\"{duplicateKind}\"}}";
        File.WriteAllLines(path, lines);

        Assert.Contains("Malformed frame timing capture data", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData("Cadence", "Completed")]
    [InlineData("Elapsed", "Unknown")]
    public void ReaderRejectsInvalidCallbackRecordKindAndOutcome(string kind, string outcome)
    {
        var path = this.PathFor("capture.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);
        const string original = "\"kind\":\"Cadence\",\"outcome\":\"Unknown\"";
        Assert.Contains(original, lines[^1]);
        lines[^1] = lines[^1].Replace(original, $"\"kind\":\"{kind}\",\"outcome\":\"{outcome}\"", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("Invalid timing record outcome for its kind", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Fact]
    public void ReaderRejectsCompletedCallbackWithoutCadenceInValidatedCoverage()
    {
        var path = this.PathFor("capture.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);
        const string original = "\"kind\":\"Cadence\",\"outcome\":\"Unknown\"";
        Assert.Contains(original, lines[^1]);
        lines[^1] = lines[^1].Replace(original, "\"kind\":\"Elapsed\",\"outcome\":\"Completed\"", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("missing its cadence entry", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData("Cadence")]
    [InlineData("Elapsed")]
    public void ReaderRejectsDuplicateCallbackRowsWithUnchangedCoverageMetadata(string kind)
    {
        var path = this.PathFor("duplicate.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(false));
        var lines = File.ReadAllLines(path);
        Assert.Contains("\"kind\":\"Cadence\"", lines[^1]);
        lines[^1] = Assert.Single(lines, line => line.Contains("\"operationId\":1,", StringComparison.Ordinal) &&
                                                line.Contains($"\"kind\":\"{kind}\"", StringComparison.Ordinal));
        File.WriteAllLines(path, lines);

        Assert.Contains("Duplicate callback", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Fact]
    public void ReaderRejectsDuplicateNativeUpdateWithUnchangedCoverageMetadata()
    {
        var first = Entry(1, Start + 10);
        var second = Entry(2, Start + 50);
        var firstCompletion = first with { EndTick = first.StartTick + 20, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        var secondCompletion = second with { EndTick = second.StartTick + 20, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        var firstNative = firstCompletion with { Span = FrameTimingSpan.FrameworkNativeUpdate, StartTick = first.StartTick + 1, EndTick = first.StartTick + 3 };
        var secondNative = secondCompletion with { Span = FrameTimingSpan.FrameworkNativeUpdate, StartTick = second.StartTick + 1, EndTick = second.StartTick + 17 };
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true,
            [first, firstCompletion, firstNative, second, secondCompletion, secondNative]);
        var fixture = MakeCapture(false);
        var path = this.PathFor("native-update-baseline.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));

        var baseline = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(baseline.Summary.CoverageComplete);
        var phase = Analyze(baseline).Phases.Single(item => item.Span == FrameTimingSpan.FrameworkNativeUpdate);
        Assert.Equal(16d, phase.Samples.Statistics.P95);

        var lines = File.ReadAllLines(path);
        var nativeRows = Enumerable.Range(2, lines.Length - 2)
                                   .Where(i => lines[i].Contains("\"span\":\"FrameworkNativeUpdate\"", StringComparison.Ordinal))
                                   .ToArray();
        Assert.Equal(2, nativeRows.Length);
        lines[nativeRows[1]] = lines[nativeRows[0]];
        var candidate = this.PathFor("native-update-candidate.frametime");
        File.WriteAllLines(candidate, lines);

        Assert.Contains("Duplicate elapsed span FrameworkNativeUpdate", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(candidate)).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReaderRejectsDuplicateMainRenderBoundaryWithUnchangedCoverageMetadata(bool isReplay)
    {
        const long tick = Start + 10;
        var entry = new FrameTimingRecord(1, tick, tick, 1, FrameTimingSource.DxgiPresent,
                                          FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence);
        var completion = entry with { EndTick = tick + 20, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        var boundary = isReplay
            ? completion with { StartTick = tick + 2, EndTick = tick + 3, Span = FrameTimingSpan.MainReplay, SnapshotId = 1, SnapshotAgeTicks = 2 }
            : entry with { StartTick = tick + 2, EndTick = tick + 2, Span = FrameTimingSpan.MainReadyAttempt, Kind = FrameTimingRecordKind.Point };
        var replacement = isReplay
            ? boundary with { OperationId = 2, StartTick = tick + 4, EndTick = tick + 17, SnapshotId = 2, SnapshotAgeTicks = 22 }
            : boundary with { OperationId = 2 };
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true,
            [entry, completion, boundary, entry with { OperationId = 2 }, completion with { OperationId = 2 }, replacement]);
        var fixture = MakeCapture(false);
        var path = this.PathFor("duplicate-main-render.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));

        var loaded = FrameTimingCaptureFile.Read(path).Capture.Summary;
        Assert.True(loaded.CoverageComplete);
        Assert.Equal<FrameTimingRecord>(summary.Records, loaded.Records);

        var lines = File.ReadAllLines(path);
        var boundarySpan = $"\"span\":\"{boundary.Span}\"";
        var firstBoundary = Array.FindIndex(lines, line => line.Contains("\"operationId\":1,", StringComparison.Ordinal) &&
                                                            line.Contains(boundarySpan, StringComparison.Ordinal));
        Assert.InRange(firstBoundary, 2, lines.Length - 2);
        lines[firstBoundary] = Assert.Single(lines, line => line.Contains("\"operationId\":2,", StringComparison.Ordinal) &&
                                                            line.Contains(boundarySpan, StringComparison.Ordinal));
        File.WriteAllLines(path, lines);

        var expected = isReplay ? "Duplicate main replay" : "Duplicate main ready attempt";
        Assert.Contains(expected, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReaderRejectsMismatchedOperationSourceWithOrWithoutCallbackRows(bool retainCallback)
    {
        const long tick = Start + 10;
        var entry = new FrameTimingRecord(1, tick, tick, 1, FrameTimingSource.DxgiPresent,
                                          FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence);
        var completion = entry with { EndTick = tick + 10, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        var readyAttempt = entry with { StartTick = tick + 1, EndTick = tick + 1, Span = FrameTimingSpan.MainReadyAttempt, Kind = FrameTimingRecordKind.Point };
        var replay = completion with { StartTick = tick + 2, EndTick = tick + 3, Span = FrameTimingSpan.MainReplay };
        FrameTimingRecord[] records = retainCallback ? [entry, completion, readyAttempt, replay] : [readyAttempt, replay];
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var fixture = MakeCapture(false);
        var path = this.PathFor("operation-source.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        Assert.True(FrameTimingCaptureFile.Read(path).Capture.Summary.CoverageComplete);

        var lines = File.ReadAllLines(path);
        var replayRow = Array.FindIndex(lines, line => line.Contains("\"span\":\"MainReplay\"", StringComparison.Ordinal));
        Assert.True(replayRow >= 2);
        lines[replayRow] = lines[replayRow].Replace("\"source\":\"DxgiPresent\"", "\"source\":\"ReShadeOverlay\"", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("disagree on their source", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(true, "endTick", 900, false)]
    [InlineData(true, "startTick", 9, false)]
    [InlineData(true, "startTick", 10, true)]
    [InlineData(true, "endTick", 20, true)]
    [InlineData(false, "startTick", 9, false)]
    [InlineData(false, "startTick", 10, true)]
    [InlineData(false, "endTick", 900, true)]
    public void ReaderChecksReplayBoundsAgainstRetainedCallbackRows(
        bool retainCompletion, string endpoint, int replacementOffset, bool canRead)
    {
        const long callbackTick = Start + 10;
        var entry = new FrameTimingRecord(1, callbackTick, callbackTick, 1, FrameTimingSource.DxgiPresent,
                                          FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence);
        var completion = entry with { EndTick = Start + 20, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        var render = completion with { Span = FrameTimingSpan.MainRender };
        var replay = render with { StartTick = Start + 12, EndTick = Start + 13, Span = FrameTimingSpan.MainReplay };
        FrameTimingRecord[] records = retainCompletion ? [entry, completion, render, replay] : [entry, replay];
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var fixture = MakeCapture(false);
        var path = this.PathFor("replay-callback-bounds.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        Assert.True(FrameTimingCaptureFile.Read(path).Capture.Summary.CoverageComplete);

        var lines = File.ReadAllLines(path);
        var replayRow = Array.FindIndex(lines, line => line.Contains("\"span\":\"MainReplay\"", StringComparison.Ordinal));
        Assert.True(replayRow >= 2);
        var changeStart = endpoint == "startTick";
        var originalTick = changeStart ? replay.StartTick : replay.EndTick;
        var replacementTick = Start + replacementOffset;
        var original = $"\"{endpoint}\":{originalTick},";
        Assert.Contains(original, lines[replayRow]);
        lines[replayRow] = lines[replayRow].Replace(original, $"\"{endpoint}\":{replacementTick},", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        if (canRead)
        {
            var loaded = FrameTimingCaptureFile.Read(path).Capture.Summary;
            Assert.True(loaded.CoverageComplete);
            Assert.Contains(changeStart ? replay with { StartTick = replacementTick } : replay with { EndTick = replacementTick }, loaded.Records);
        }
        else
        {
            Assert.Contains("outside its callback", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
        }
    }

    [Theory]
    [InlineData(true, "endTick", 1190, false)]
    [InlineData(true, "startTick", 1119, false)]
    [InlineData(true, "endTick", 1130, true)]
    [InlineData(true, "startTick", 1120, true)]
    [InlineData(false, "endTick", 1190, true)]
    public void ReaderChecksReplayBoundsAgainstRetainedMainRender(bool retainRender, string endpoint, int replacement, bool canRead)
    {
        var entry = new FrameTimingRecord(1, 1100, 1100, 1, FrameTimingSource.DxgiPresent,
                                          FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence);
        var completion = entry with { EndTick = 1200, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        var render = completion with { StartTick = 1120, EndTick = 1130, Span = FrameTimingSpan.MainRender };
        var replay = render with { StartTick = 1125, EndTick = 1129, Span = FrameTimingSpan.MainReplay };
        FrameTimingRecord[] records = retainRender ? [entry, completion, render, replay] : [entry, completion, replay];
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var fixture = MakeCapture(false);
        var path = this.PathFor("nested-replay-bounds.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        Assert.True(FrameTimingCaptureFile.Read(path).Capture.Summary.CoverageComplete);

        var lines = File.ReadAllLines(path);
        var row = Array.FindIndex(lines, line => line.Contains("\"span\":\"MainReplay\"", StringComparison.Ordinal));
        Assert.True(row >= 2);
        var changeStart = endpoint == "startTick";
        var original = $"\"{endpoint}\":{(changeStart ? replay.StartTick : replay.EndTick)},";
        Assert.Contains(original, lines[row]);
        lines[row] = lines[row].Replace(original, $"\"{endpoint}\":{replacement},", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        if (canRead)
            Assert.Contains(changeStart ? replay with { StartTick = replacement } : replay with { EndTick = replacement },
                            FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("outside its retained MainRender parent", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(nameof(FrameTimingSpan.MainAdmission), nameof(FrameTimingSpan.MainFrameworkGuard), nameof(FrameTimingSource.DxgiPresent))]
    [InlineData(nameof(FrameTimingSpan.SecondaryWork), nameof(FrameTimingSpan.SecondaryPresent), nameof(FrameTimingSource.KernelPresent))]
    [InlineData(nameof(FrameTimingSpan.Step), nameof(FrameTimingSpan.SecondaryDraw), nameof(FrameTimingSource.KernelPresent))]
    public void ReaderChecksRetainedAncestorsWithoutNeedingOtherParents(string parent, string child, string source)
    {
        var outer = new FrameTimingRecord(1, 1100, 1110, 1, Enum.Parse<FrameTimingSource>(source),
                                          Enum.Parse<FrameTimingSpan>(parent), FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed);
        var inner = outer with { Span = Enum.Parse<FrameTimingSpan>(child), StartTick = 1105, EndTick = 1111 };
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [outer, inner]);
        var fixture = MakeCapture(false);
        var path = this.PathFor("retained-ancestor.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));

        Assert.Contains($"outside its retained {parent} parent", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(nameof(FrameTimingSpan.MainReplay), 190, 240)]
    [InlineData(nameof(FrameTimingSpan.CaptureHiddenPublication), 50, 60)]
    public void ReaderRejectsContradictorySnapshotAgesBeforeComparison(string span, long age, long inconsistentAge)
    {
        const long finalizedTick = Start - 150;
        const long publicationTick = Start - 100;
        const long entryTick = Start + 40;
        var hidden = new FrameTimingRecord(1, publicationTick, publicationTick, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                           SnapshotId: 1, SnapshotAgeTicks: publicationTick - finalizedTick, ControlsClosedTick: Start - 200);
        var entry = new FrameTimingRecord(2, entryTick, entryTick, 1, FrameTimingSource.None,
                                          FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                          SnapshotId: 1, SnapshotAgeTicks: entryTick - finalizedTick);
        var replay = new FrameTimingRecord(3, entryTick + 1, entryTick + 2, 1, FrameTimingSource.None,
                                           FrameTimingSpan.MainReplay, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                           SnapshotId: 1, SnapshotAgeTicks: entryTick - finalizedTick, SnapshotAgeSampleTick: entryTick);
        var publication = new FrameTimingRecord(4, Start + 80, Start + 80, 1, FrameTimingSource.None,
                                                 FrameTimingSpan.Step, FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 2);
        // The second publication omits age and takes place after its snapshot's finalization.
        var nextEntry = entry with { OperationId = 5, StartTick = Start + 100, EndTick = Start + 100, SnapshotId = 2, SnapshotAgeTicks = 30 };
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [entry, replay, publication, nextEntry]);
        var fixture = MakeCapture(false);
        var path = this.PathFor("snapshot-age.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [hidden], true));

        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(loaded.Summary.CoverageComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, loaded.Qualification.Status);
        Assert.Contains(publication, loaded.Summary.Records);

        var lines = File.ReadAllLines(path);
        var original = $"\"snapshotAgeTicks\":{age},";
        var row = Array.FindIndex(lines, line => line.Contains($"\"span\":\"{span}\"", StringComparison.Ordinal) &&
                                                 line.Contains(original, StringComparison.Ordinal));
        Assert.True(row >= 2);
        lines[row] = lines[row].Replace(original, $"\"snapshotAgeTicks\":{inconsistentAge},", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("disagree on the finalization tick", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(1240L, true, false, "after it was published")]
    [InlineData(1223L, true, true, "after it was published")]
    [InlineData(1220L, true, true, null)]
    [InlineData(0L, false, false, "positive finalization tick")]
    [InlineData(-999751L, false, false, "positive finalization tick")]
    [InlineData(1L, false, false, null)]
    public void ReaderChecksSnapshotFinalizationBounds(long finalizedTick, bool retainStep, bool retainHidden, string? error)
    {
        const long replayTick = Start + 250;
        var leadIn = new FrameTimingRecord(1, Start - 100, Start - 100, 1, FrameTimingSource.None,
                                            FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                            SnapshotId: 1, SnapshotAgeTicks: 50, ControlsClosedTick: Start - 200);
        var entry = new FrameTimingRecord(2, replayTick, replayTick, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                           SnapshotId: 2, SnapshotAgeTicks: replayTick - finalizedTick);
        var replay = new FrameTimingRecord(3, replayTick + 1, replayTick + 2, 1, FrameTimingSource.None,
                                            FrameTimingSpan.MainReplay, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                            SnapshotId: 2, SnapshotAgeTicks: replayTick + 1 - finalizedTick);
        FrameTimingRecord[] records = [entry, replay];
        if (retainStep)
        {
            records = [..records, new(4, Start + 220, Start + 220, 1, FrameTimingSource.None, FrameTimingSpan.Step,
                                     FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 2)];
        }

        if (retainHidden)
        {
            records = [..records, leadIn with { OperationId = 4, StartTick = Start + 225, EndTick = Start + 225,
                                               SnapshotId = 2, SnapshotAgeTicks = Start + 225 - finalizedTick }];
        }

        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var fixture = MakeCapture(false);
        // If this case isolates the lower clock bound, omit the older publication so it does not establish an unrelated bound.
        ImmutableArray<FrameTimingRecord> evidence = finalizedTick >= leadIn.StartTick ? [leadIn] : [];
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, evidence, true);
        Assert.True(summary.CoverageComplete);
        Assert.Equal(evidence.IsEmpty ? FrameTimingCaptureQualificationStatus.Unknown : FrameTimingCaptureQualificationStatus.Qualified,
                     capture.Qualification.Status);
        var path = this.PathFor("snapshot-finalization.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        if (error is null)
            Assert.Contains(replay, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(nameof(FrameTimingSpan.Step), true, 1150, true)]
    [InlineData(nameof(FrameTimingSpan.Step), true, 1050, false)]
    [InlineData(nameof(FrameTimingSpan.Step), true, 1151, false)]
    [InlineData(nameof(FrameTimingSpan.CaptureHiddenPublication), true, 1050, false)]
    [InlineData(nameof(FrameTimingSpan.CaptureHiddenPublication), true, 1150, true)]
    [InlineData(nameof(FrameTimingSpan.Step), false, 1050, true)]
    [InlineData(null, true, 1050, true)]
    public void ReaderChecksSnapshotAgesAgainstPublishingStepsUiFinalize(
        string? marker, bool retainFinalize, int finalizationFromAges, bool canRead)
    {
        var hidden = new FrameTimingRecord(1, 800, 800, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                           SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 700);
        var finalize = new FrameTimingRecord(2, 1140, 1150, 1, FrameTimingSource.None,
                                             FrameTimingSpan.UiFinalize, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed);
        var replayEntry = new FrameTimingRecord(3, 1300, 1300, 1, FrameTimingSource.None,
                                                FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                                SnapshotId: 8, SnapshotAgeTicks: 1300 - finalizationFromAges);
        var replay = replayEntry with { OperationId = 4, StartTick = 1301, EndTick = 1302, Span = FrameTimingSpan.MainReplay,
                                        Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed,
                                        SnapshotAgeTicks = 1301 - finalizationFromAges };
        FrameTimingRecord[] records = retainFinalize ? [finalize, replayEntry, replay] : [replayEntry, replay];
        if (marker == nameof(FrameTimingSpan.Step))
        {
            records = [..records, new(2, 1200, 1200, 1, FrameTimingSource.None, FrameTimingSpan.Step,
                                     FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 8)];
        }
        else if (marker == nameof(FrameTimingSpan.CaptureHiddenPublication))
        {
            records = [..records, hidden with { OperationId = 2, StartTick = 1200, EndTick = 1200, SnapshotId = 8,
                                               SnapshotAgeTicks = 1200 - finalizationFromAges, ControlsClosedTick = 1040 }];
        }

        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var fixture = MakeCapture(false);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [hidden], true);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, capture.Qualification.Status);
        var path = this.PathFor("retained-ui-finalize.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        if (canRead)
            Assert.Contains(replay, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("retained UiFinalize end tick", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(nameof(FrameTimingSpan.Step), false, 25, false)]
    [InlineData(nameof(FrameTimingSpan.Step), true, 25, false)]
    [InlineData(nameof(FrameTimingSpan.CaptureHiddenPublication), false, 25, false)]
    [InlineData(nameof(FrameTimingSpan.CaptureHiddenPublication), true, 25, false)]
    [InlineData(nameof(FrameTimingSpan.Step), false, 20, true)]
    [InlineData(nameof(FrameTimingSpan.CaptureHiddenPublication), true, 20, true)]
    [InlineData(null, false, 0, true)]
    public void ReaderChecksReplayAgainstRetainedSnapshotPublication(string? publicationSpan, bool isEntry, int publicationOffset, bool canRead)
    {
        const long replayTick = Start + 20;
        var finalizedTick = publicationSpan is null ? Start - 10 : Start + 10;
        var replay = new FrameTimingRecord(3, replayTick, isEntry ? replayTick : replayTick + 1, 1, FrameTimingSource.None,
                                           isEntry ? FrameTimingSpan.CaptureReplayEntry : FrameTimingSpan.MainReplay,
                                           isEntry ? FrameTimingRecordKind.Point : FrameTimingRecordKind.Elapsed,
                                           isEntry ? FrameTimingOutcome.Unknown : FrameTimingOutcome.Completed,
                                           SnapshotId: 2, SnapshotAgeTicks: replayTick - finalizedTick);
        var hidden = new FrameTimingRecord(1, Start - 100, Start - 100, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                           SnapshotId: 1, SnapshotAgeTicks: 50, ControlsClosedTick: Start - 200);
        var earlierEntry = new FrameTimingRecord(2, Start + 5, Start + 5, 1, FrameTimingSource.None,
                                                  FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                                  SnapshotId: 1, SnapshotAgeTicks: 155);
        FrameTimingRecord[] records = [earlierEntry, replay];
        var publicationTick = Start + publicationOffset;
        if (publicationSpan == nameof(FrameTimingSpan.Step))
        {
            records = [..records, new(4, publicationTick, publicationTick, 1, FrameTimingSource.None, FrameTimingSpan.Step,
                                     FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 2)];
        }
        else if (publicationSpan == nameof(FrameTimingSpan.CaptureHiddenPublication))
        {
            records = [..records, hidden with { OperationId = 4, StartTick = publicationTick, EndTick = publicationTick,
                                               SnapshotId = 2, SnapshotAgeTicks = publicationTick - finalizedTick }];
        }

        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var fixture = MakeCapture(false);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [hidden], true);
        Assert.True(summary.CoverageComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, capture.Qualification.Status);
        var path = this.PathFor("replay-publication.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        if (canRead)
            Assert.Contains(replay, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("before its snapshot was published", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(nameof(FrameTimingSpan.Step), false, true, 110, false)]
    [InlineData(nameof(FrameTimingSpan.CaptureHiddenPublication), true, false, 110, false)]
    [InlineData(nameof(FrameTimingSpan.Step), false, true, 151, true)]
    [InlineData(nameof(FrameTimingSpan.CaptureHiddenPublication), true, true, 160, true)]
    [InlineData(null, false, false, 0, true)]
    public void ReaderRejectsReplayAfterSnapshotReplacement(
        string? newerPublication, bool isEntry, bool retainOlderPublication, int newerOffset, bool canRead)
    {
        const long finalized = Start - 10;
        const long lateReplay = Start + 150;
        var hidden = new FrameTimingRecord(1, Start - 100, Start - 100, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                           SnapshotId: 1, SnapshotAgeTicks: 50, ControlsClosedTick: Start - 200);
        var first = new FrameTimingRecord(2, Start + 90, Start + 90, 1, FrameTimingSource.None,
                                          FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                          SnapshotId: 2, SnapshotAgeTicks: Start + 90 - finalized);
        var last = new FrameTimingRecord(3, lateReplay, isEntry ? lateReplay : lateReplay + 1, 1, FrameTimingSource.None,
                                          isEntry ? FrameTimingSpan.CaptureReplayEntry : FrameTimingSpan.MainReplay,
                                          isEntry ? FrameTimingRecordKind.Point : FrameTimingRecordKind.Elapsed,
                                          isEntry ? FrameTimingOutcome.Unknown : FrameTimingOutcome.Completed,
                                          SnapshotId: 2, SnapshotAgeTicks: lateReplay - finalized);
        var older = new FrameTimingRecord(4, Start + 10, Start + 10, 1, FrameTimingSource.None, FrameTimingSpan.Step,
                                          FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 2);
        FrameTimingRecord[] records = retainOlderPublication ? [first, last, older] : [first, last];
        var publicationTick = Start + newerOffset;
        if (newerPublication == nameof(FrameTimingSpan.Step))
            records = [..records, older with { OperationId = 5, StartTick = publicationTick, EndTick = publicationTick, SnapshotId = 3 }];
        else if (newerPublication == nameof(FrameTimingSpan.CaptureHiddenPublication))
            records = [..records, hidden with { OperationId = 5, StartTick = publicationTick, EndTick = publicationTick, SnapshotId = 3, SnapshotAgeTicks = 1 }];

        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var fixture = MakeCapture(false);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [hidden], true);
        Assert.True(summary.CoverageComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, capture.Qualification.Status);
        var path = this.PathFor("snapshot-replacement.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        if (canRead)
            Assert.Contains(last, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("newer snapshot", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(false, 250, 8, false)]
    [InlineData(true, 250, 8, false)]
    [InlineData(false, 200, 8, true)]
    [InlineData(true, 200, 8, true)]
    [InlineData(false, 100, 12, true)]
    public void ReaderChecksSnapshotPublicationTicksFollowIdOrder(bool includeOlderHiddenMarker, int olderOffset, int newerId, bool canRead)
    {
        const long newerTick = Start + 200;
        const long finalized = newerTick;
        const long replayTick = Start + 300;
        var olderTick = Start + (includeOlderHiddenMarker ? 100 : olderOffset);
        var leadIn = new FrameTimingRecord(1, 800, 800, 1, FrameTimingSource.None,
                                            FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                            SnapshotId: 6, SnapshotAgeTicks: 50, ControlsClosedTick: 700);
        var older = new FrameTimingRecord(2, olderTick, olderTick, 1, FrameTimingSource.None, FrameTimingSpan.Step,
                                          FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 7);
        var newer = older with { OperationId = 3, StartTick = newerTick, EndTick = newerTick, SnapshotId = newerId };
        var newerHidden = leadIn with { OperationId = 3, StartTick = Start + 275, EndTick = Start + 275,
                                       SnapshotId = newerId, SnapshotAgeTicks = Start + 275 - finalized, ControlsClosedTick = Start + 130 };
        var entry = new FrameTimingRecord(4, replayTick, replayTick, 1, FrameTimingSource.None,
                                          FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                          SnapshotId: newerId, SnapshotAgeTicks: replayTick - finalized);
        var replay = entry with { OperationId = 5, EndTick = replayTick + 1, Span = FrameTimingSpan.MainReplay,
                                  Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        FrameTimingRecord[] records = [older, newer, newerHidden, entry, replay];
        if (includeOlderHiddenMarker)
        {
            var hiddenTick = Start + olderOffset;
            records = [..records, leadIn with { OperationId = 2, StartTick = hiddenTick, EndTick = hiddenTick,
                                               SnapshotId = 7, SnapshotAgeTicks = olderOffset - 50, ControlsClosedTick = Start + 50 }];
        }

        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [leadIn], true);
        Assert.True(summary.CoverageComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, capture.Qualification.Status);
        var path = this.PathFor("publication-id-order.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        if (canRead)
            Assert.Equal<FrameTimingRecord>(summary.Records, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("publication order", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(true, 620, false)]
    [InlineData(true, 800, true)]
    [InlineData(true, 801, true)]
    [InlineData(false, 620, true)]
    public void ReaderChecksOlderPublicationAgainstNewerReplayAgeEvenWithoutNewerMarker(bool retainOlderMarker, int finalized, bool canRead)
    {
        var hidden = new FrameTimingRecord(1, 800, 800, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                           SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 700);
        var olderReplay = new FrameTimingRecord(2, 1100, 1100, 1, FrameTimingSource.None,
                                                FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                                SnapshotId: 7, SnapshotAgeTicks: 350);
        var newerReplay = olderReplay with { OperationId = 3, StartTick = 1300, EndTick = 1300, SnapshotId = 9,
                                             SnapshotAgeTicks = 1300 - finalized };
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [olderReplay, newerReplay]);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick,
                                                   retainOlderMarker ? [hidden] : [], true);
        var path = this.PathFor("publication-before-newer-finalize.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        if (canRead)
            Assert.Equal<FrameTimingRecord>(summary.Records, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("published after a newer snapshot was finalized", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Fact]
    public void ReaderUsesRetainedUiFinalizeAsAnOrderingBoundEvenWithoutAges()
    {
        var older = new FrameTimingRecord(1, 1120, 1120, 1, FrameTimingSource.None,
                                          FrameTimingSpan.Step, FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 1);
        var finalize = new FrameTimingRecord(2, 1080, 1100, 1, FrameTimingSource.None,
                                             FrameTimingSpan.UiFinalize, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed);
        var newer = older with { OperationId = 2, StartTick = 1200, EndTick = 1200, SnapshotId = 2 };
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [older, newer, finalize]);
        var path = this.PathFor("publication-before-retained-finalize.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));

        Assert.Contains("published after a newer snapshot was finalized", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(nameof(FrameTimingSpan.Step), 1200L, null)]
    [InlineData(nameof(FrameTimingSpan.Step), 1250L, "newer snapshot was published")]
    [InlineData(nameof(FrameTimingSpan.CaptureReplayEntry), 1300L, null)]
    [InlineData(nameof(FrameTimingSpan.CaptureReplayEntry), 1320L, "newer snapshot entered replay")]
    [InlineData(nameof(FrameTimingSpan.MainReplay), 1320L, "newer snapshot entered replay")]
    [InlineData(nameof(FrameTimingSpan.None), 1320L, null)]
    public void ReaderChecksReplayEndAgainstRetainedReplacementEvidence(string replacementSpan, long endTick, string? error)
    {
        var hidden = new FrameTimingRecord(1, 800, 800, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                           SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 700);
        var replayEntry = new FrameTimingRecord(2, 1109, 1109, 1, FrameTimingSource.None,
                                                FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                                SnapshotId: 7, SnapshotAgeTicks: 359);
        var callback = new FrameTimingRecord(3, 1100, 1100, 1, FrameTimingSource.DxgiPresent,
                                             FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence);
        var completion = callback with { EndTick = 1400, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        var replay = completion with
        {
            StartTick = 1110, EndTick = 1115, Span = FrameTimingSpan.MainReplay, SnapshotId = 7,
            SnapshotAgeTicks = replayEntry.SnapshotAgeTicks, SnapshotAgeSampleTick = replayEntry.StartTick,
        };
        var newerEntry = replayEntry with { OperationId = 4, StartTick = 1300, EndTick = 1300, SnapshotId = 8, SnapshotAgeTicks = 100 };
        FrameTimingRecord? replacement = Enum.Parse<FrameTimingSpan>(replacementSpan) switch
        {
            FrameTimingSpan.Step => new(4, 1200, 1200, 1, FrameTimingSource.None, FrameTimingSpan.Step,
                                        FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 8),
            FrameTimingSpan.CaptureReplayEntry => newerEntry,
            FrameTimingSpan.MainReplay => newerEntry with
            {
                EndTick = 1310,
                Span = FrameTimingSpan.MainReplay,
                Kind = FrameTimingRecordKind.Elapsed,
                Outcome = FrameTimingOutcome.Completed,
            },
            _ => null,
        };
        FrameTimingRecord[] records = replacement is { } row ? [replayEntry, callback, completion, replay, row] : [replayEntry, callback, completion, replay];
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var path = this.PathFor("replay-replacement-cutoff.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [hidden], true));

        var baseline = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(baseline.Summary.CoverageComplete);
        // A replacement elapsed replay independently limits the older replay, but is missing its own entry point.
        Assert.Equal(replacementSpan == nameof(FrameTimingSpan.MainReplay)
                         ? FrameTimingCaptureQualificationStatus.Unknown
                         : FrameTimingCaptureQualificationStatus.Qualified,
                     baseline.Qualification.Status);
        var lines = File.ReadAllLines(path);
        var replayRow = Array.FindIndex(lines, line => line.Contains("\"span\":\"MainReplay\"", StringComparison.Ordinal) &&
                                                       line.Contains("\"endTick\":1115", StringComparison.Ordinal));
        Assert.True(replayRow >= 2);
        lines[replayRow] = lines[replayRow].Replace("\"endTick\":1115", $"\"endTick\":{endTick}", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        if (error is null)
            Assert.Contains(replay with { EndTick = endTick }, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(1320, false, false)]
    [InlineData(1300, false, true)]
    [InlineData(1290, true, false)]
    [InlineData(1280, true, true)]
    public void ReaderChecksSerializationOfSameSnapshotReplays(int endTick, bool includeAgeSample, bool canRead)
    {
        const long finalizedTick = 750;
        var hidden = new FrameTimingRecord(1, 800, 800, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                           SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 700);
        var firstEntry = new FrameTimingRecord(2, 1100, 1100, 1, FrameTimingSource.None,
                                               FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                               SnapshotId: 7, SnapshotAgeTicks: 1100 - finalizedTick);
        var first = firstEntry with { OperationId = 3, EndTick = 1110, Span = FrameTimingSpan.MainReplay,
                                      Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };
        var nextEntryTick = includeAgeSample ? 1280 : 1300;
        var nextEntry = firstEntry with { OperationId = 4, StartTick = nextEntryTick, EndTick = nextEntryTick,
                                          SnapshotAgeTicks = nextEntryTick - finalizedTick };
        var next = first with { OperationId = 5, StartTick = 1300, EndTick = 1310,
                                SnapshotAgeTicks = nextEntry.SnapshotAgeTicks,
                                SnapshotAgeSampleTick = includeAgeSample ? nextEntryTick : 0 };
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [firstEntry, first, nextEntry, next]);
        var path = this.PathFor("same-snapshot-replays.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [hidden], true));

        var baseline = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(baseline.Summary.CoverageComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, baseline.Qualification.Status);

        var lines = File.ReadAllLines(path);
        var replayRow = Array.FindIndex(lines, line => line.Contains("\"endTick\":1110,", StringComparison.Ordinal));
        Assert.True(replayRow >= 3);
        lines[replayRow] = lines[replayRow].Replace("\"endTick\":1110,", $"\"endTick\":{endTick},", StringComparison.Ordinal);
        // The header and lead-in stay in place, but measured rows need not be chronological.
        Array.Reverse(lines, 3, lines.Length - 3);
        File.WriteAllLines(path, lines);

        if (canRead)
            Assert.Contains(first with { EndTick = endTick }, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("replays of the same snapshot overlap", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(false, 1120, 1130, false)]
    [InlineData(true, 1120, 1130, false)]
    [InlineData(false, 1120, 1120, false)]
    [InlineData(false, 1150, 1160, true)]
    [InlineData(false, 1150, 1150, true)]
    [InlineData(false, 1100, 1100, true)]
    public void ReaderChecksSerializationWhenASnapshotIsUnidentified(bool firstKnown, int nextStart, int nextEnd, bool canRead)
    {
        var first = new FrameTimingRecord(1, 1100, 1150, 1, FrameTimingSource.None, FrameTimingSpan.MainReplay,
                                          FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                          SnapshotId: firstKnown ? 7 : null, SnapshotAgeTicks: firstKnown ? 200 : null);
        var second = first with { OperationId = 2, StartTick = 1160, EndTick = 1220, SnapshotId = null, SnapshotAgeTicks = null };
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, [first, second]);
        var path = this.PathFor("unidentified-replay-serialization.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        Assert.True(FrameTimingCaptureFile.Read(path).Capture.Summary.CoverageComplete);

        var lines = File.ReadAllLines(path);
        var row = Array.FindIndex(lines, static line => line.Contains("\"operationId\":2,", StringComparison.Ordinal));
        Assert.True(row >= 2);
        lines[row] = lines[row].Replace("\"startTick\":1160,", $"\"startTick\":{nextStart},", StringComparison.Ordinal)
                               .Replace("\"endTick\":1220,", $"\"endTick\":{nextEnd},", StringComparison.Ordinal);
        Array.Reverse(lines, 2, lines.Length - 2);
        File.WriteAllLines(path, lines);

        if (canRead)
            Assert.Contains(second with { StartTick = nextStart, EndTick = nextEnd }, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("Elapsed main replays overlap", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(true, true, 1230, 1240, false)]
    [InlineData(true, true, 1230, 1230, true)]
    [InlineData(true, true, 1180, 1210, false)]
    [InlineData(false, true, 1180, 1210, true)]
    [InlineData(false, true, 1200, 1210, true)]
    [InlineData(false, false, 1230, 1240, false)]
    public void ReaderChecksReplayEntryPointsAgainstRetainedElapsedReplay(
        bool hasExplicitEntry, bool knownSnapshot, int laterEntryTick, int replayEndTick, bool canRead)
    {
        const long finalized = 950;
        var firstEntry = new FrameTimingRecord(1, 1150, 1150, 1, FrameTimingSource.None,
                                               FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                               SnapshotId: knownSnapshot ? 7 : null, SnapshotAgeTicks: knownSnapshot ? 1150 - finalized : null);
        var firstReplay = firstEntry with
        {
            OperationId = 2,
            StartTick = 1200,
            EndTick = 1210,
            Span = FrameTimingSpan.MainReplay,
            Kind = FrameTimingRecordKind.Elapsed,
            Outcome = FrameTimingOutcome.Completed,
            SnapshotAgeSampleTick = hasExplicitEntry ? 1150 : 0,
            SnapshotAgeTicks = !knownSnapshot ? null : (hasExplicitEntry ? 1150 : 1200) - finalized,
        };
        var laterEntry = firstEntry with { OperationId = 3, StartTick = 1230, EndTick = 1230,
                                          SnapshotAgeTicks = knownSnapshot ? 1230 - finalized : null };
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, [firstEntry, firstReplay, laterEntry]);
        var path = this.PathFor("entry-between-replay-bounds.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        Assert.True(FrameTimingCaptureFile.Read(path).Capture.Summary.CoverageComplete);

        var lines = File.ReadAllLines(path);
        var replayRow = Array.FindIndex(lines, line => line.Contains("\"span\":\"MainReplay\"", StringComparison.Ordinal));
        var pointRow = Array.FindIndex(lines, line => line.Contains("\"operationId\":3,", StringComparison.Ordinal));
        Assert.True(replayRow >= 2);
        Assert.True(pointRow >= 2);
        lines[replayRow] = lines[replayRow].Replace("\"endTick\":1210,", $"\"endTick\":{replayEndTick},", StringComparison.Ordinal);
        lines[pointRow] = lines[pointRow].Replace("\"startTick\":1230,", $"\"startTick\":{laterEntryTick},", StringComparison.Ordinal)
                                        .Replace("\"endTick\":1230,", $"\"endTick\":{laterEntryTick},", StringComparison.Ordinal)
                                        .Replace("\"snapshotAgeTicks\":280,", $"\"snapshotAgeTicks\":{laterEntryTick - finalized},", StringComparison.Ordinal);
        Array.Reverse(lines, 2, lines.Length - 2);
        File.WriteAllLines(path, lines);

        if (canRead)
            Assert.Contains(firstReplay with { EndTick = replayEndTick }, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("A renderer entry falls inside an elapsed main replay", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(1, 1, false, true, true)]
    [InlineData(1, 1, false, false, true)]
    [InlineData(1, 2, false, false, false)]
    [InlineData(1, 2, false, true, false)]
    [InlineData(1, 1, true, true, false)]
    [InlineData(2, 1, false, true, false)]
    public void ReaderAcceptsOnlyACompatibleInteriorEntryForHistoricalV1Replays(
        int collectorVersion, int entryThread, bool addSecondEntry, bool knownSnapshot, bool canRead)
    {
        const long finalized = 900;
        var replay = new FrameTimingRecord(1, 1010, 1020, 1, FrameTimingSource.None, FrameTimingSpan.MainReplay,
                                           FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                           SnapshotId: knownSnapshot ? 7 : null, SnapshotAgeTicks: knownSnapshot ? 1010 - finalized : null);
        var entry = new FrameTimingRecord(2, 1011, 1011, entryThread, FrameTimingSource.None, FrameTimingSpan.CaptureReplayEntry,
                                           FrameTimingRecordKind.Point, SnapshotId: knownSnapshot ? 7 : null,
                                           SnapshotAgeTicks: knownSnapshot ? 1011 - finalized : null);
        FrameTimingRecord[] records = addSecondEntry
            ? [replay, entry, entry with { OperationId = 3, StartTick = 1012, EndTick = 1012,
                                          SnapshotAgeTicks = knownSnapshot ? 1012 - finalized : null }]
            : [replay, entry];
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, records);
        var path = this.PathFor("historical-replay-entry.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        RewriteCollectorVersion(path, collectorVersion);

        if (!canRead)
        {
            Assert.Contains("A renderer entry falls inside an elapsed main replay", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
            return;
        }

        var loaded = FrameTimingCaptureFile.Read(path);
        Assert.Equal(1, loaded.CollectorVersion);
        Assert.False(loaded.HasReducedCollectorValidation);
        Assert.Equal<FrameTimingRecord>(records, loaded.Capture.Summary.Records);
        Assert.Equal(10, Assert.Single(Analyze(loaded.Capture).Phases).Samples.Statistics.P50);
        if (!knownSnapshot)
            Assert.NotEqual(FrameTimingCaptureQualificationStatus.Qualified, loaded.Capture.Qualification.Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ReaderRequiresEvidenceAtTheExplicitInRangeReplayTick(bool includeMatchingEntry, bool qualifies)
    {
        const long finalized = 900;
        var publication = new FrameTimingRecord(1, 950, 950, 1, FrameTimingSource.None, FrameTimingSpan.CaptureHiddenPublication,
                                                FrameTimingRecordKind.Point, SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 850);
        var replay = new FrameTimingRecord(2, 1011, 1020, 1, FrameTimingSource.None, FrameTimingSpan.MainReplay,
                                           FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                           SnapshotId: 7, SnapshotAgeTicks: 1010 - finalized, SnapshotAgeSampleTick: 1010);
        var laterPoint = new FrameTimingRecord(3, 1100, 1100, 1, FrameTimingSource.None, FrameTimingSpan.CaptureReplayEntry,
                                              FrameTimingRecordKind.Point, SnapshotId: 7, SnapshotAgeTicks: 1100 - finalized);
        FrameTimingRecord[] records = includeMatchingEntry
            ? [replay, laterPoint, laterPoint with { OperationId = 4, StartTick = 1010, EndTick = 1010, SnapshotAgeTicks = 1010 - finalized }]
            : [replay, laterPoint];
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, records);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [publication], true);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, capture.Qualification.Status);
        var path = this.PathFor("known-replay-entry-evidence.frametime");
        FrameTimingCaptureFile.Write(path, capture);
        RewriteCollectorVersion(path, 1);

        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(loaded.Summary.CoverageComplete);
        Assert.Equal(capture.Qualification.ReplayEntries, loaded.Qualification.ReplayEntries);
        Assert.Equal(qualifies ? FrameTimingCaptureQualificationStatus.Qualified : FrameTimingCaptureQualificationStatus.Unknown,
                     loaded.Qualification.Status);
    }

    [Theory]
    [InlineData(1, false, 0, true)]
    [InlineData(2, false, 0, false)]
    [InlineData(3, false, 0, false)]
    [InlineData(2, false, 1, true)]
    [InlineData(2, true, 1, false)]
    [InlineData(2, true, 2, true)]
    public void ReaderRequiresDistinctEvidenceForKnownReplaysWithImplicitEntryTicks(
        int collectorVersion, bool twoReplaysAtSameTick, int matchingEntries, bool qualifies)
    {
        const long finalized = 900;
        var publication = new FrameTimingRecord(1, 950, 950, 1, FrameTimingSource.None, FrameTimingSpan.CaptureHiddenPublication,
                                                FrameTimingRecordKind.Point, SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 850);
        var replay = new FrameTimingRecord(2, 1010, 1020, 1, FrameTimingSource.None, FrameTimingSpan.MainReplay,
                                           FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                           SnapshotId: 7, SnapshotAgeTicks: 1010 - finalized);
        var laterPoint = new FrameTimingRecord(3, 1100, 1100, 1, FrameTimingSource.None, FrameTimingSpan.CaptureReplayEntry,
                                              FrameTimingRecordKind.Point, SnapshotId: 7, SnapshotAgeTicks: 1100 - finalized);
        var records = new List<FrameTimingRecord> { replay, laterPoint };
        if (twoReplaysAtSameTick)
            records.Add(replay with { OperationId = 4, EndTick = replay.StartTick });

        for (var i = 0; i < matchingEntries; i++)
            records.Add(laterPoint with { OperationId = 5 + i, StartTick = 1010, EndTick = 1010, SnapshotAgeTicks = 1010 - finalized });

        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, [..records]);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [publication], true);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, capture.Qualification.Status);
        var path = this.PathFor("implicit-replay-entry-evidence.frametime");
        FrameTimingCaptureFile.Write(path, capture);
        RewriteCollectorVersion(path, collectorVersion);

        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(loaded.Summary.CoverageComplete);
        Assert.Equal(capture.Qualification.ReplayEntries, loaded.Qualification.ReplayEntries);
        Assert.Equal(qualifies ? FrameTimingCaptureQualificationStatus.Qualified : FrameTimingCaptureQualificationStatus.Unknown,
                     loaded.Qualification.Status);
    }

    [Theory]
    [InlineData(1, 1012, 1013, "disagree on their start tick")]
    [InlineData(2, 1009, 1013, "elapsed start precedes its cadence")]
    [InlineData(2, 1012, 1011, "outside its callback")]
    [InlineData(2, 1012, 1013, null)]
    public void ReaderChecksSeparatedCallbackBoundariesByOperation(int collectorVersion, int measuredStart, int childStart, string? error)
    {
        var cadence = Entry(1, 1010);
        var completion = cadence with
        {
            StartTick = measuredStart, EndTick = 1020, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed,
        };
        var child = completion with { Span = FrameTimingSpan.FrameworkManagedTick, StartTick = childStart, EndTick = 1019 };
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, [cadence, completion, child]);
        var path = this.PathFor("separate-callback-boundaries.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));
        RewriteCollectorVersion(path, collectorVersion);

        if (error is not null)
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
        else
            Assert.Contains(completion, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
    }

    [Theory]
    [InlineData(3, 999L, false, false, null)]
    [InlineData(3, 999L, true, false, null)]
    [InlineData(3, 1000L, true, false, null)]
    [InlineData(3, 1000L, false, false, "Invalid pre-capture cadence evidence")]
    [InlineData(3, 1001L, true, false, "Invalid pre-capture cadence evidence")]
    [InlineData(3, -1L, true, false, "Invalid pre-capture cadence evidence")]
    [InlineData(3, 999L, true, true, "cannot also have a retained cadence entry")]
    [InlineData(2, 999L, false, false, "Invalid pre-capture cadence evidence")]
    [InlineData(3, null, false, false, "missing its cadence entry")]
    public void ReaderChecksV3EvidenceForCadenceOutsideCapture(
        int collectorVersion, long? cadenceBeforeCapture, bool zeroLeadIn, bool retainCadence, string? error)
    {
        var cadence = Entry(1, Start);
        var completion = cadence with
        {
            EndTick = Start + 5, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed,
            CadenceBeforeCaptureTick = cadenceBeforeCapture,
        };
        var fixture = MakeCapture(false);
        var options = zeroLeadIn ? fixture.Options with { LeadIn = TimeSpan.Zero } : fixture.Options;
        var armedTick = zeroLeadIn ? Start : fixture.ArmedTick;
        FrameTimingRecord[] records = retainCadence ? [cadence, completion] : [completion];
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, records);
        var path = this.PathFor("pre-capture-cadence.frametime");
        FrameTimingCaptureFile.Write(path, new(options, fixture.StopReason, summary, armedTick, [], true));
        RewriteCollectorVersion(path, collectorVersion);

        if (error is not null)
        {
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
            return;
        }

        var loaded = FrameTimingCaptureFile.Read(path);
        Assert.Equal(3, loaded.CollectorVersion);
        Assert.False(loaded.HasReducedCollectorValidation);
        Assert.True(loaded.Capture.Summary.CoverageComplete);
        Assert.Equal(completion, Assert.Single(loaded.Capture.Summary.Records));
    }

    [Theory]
    [InlineData(999, 1010, 1020, 1030, true)]
    [InlineData(999, 1000, 1000, 1000, true)]
    [InlineData(1000, 1000, 1000, 1000, false)]
    public void ReaderUsesAnEarlierElapsedReplayToPlaceAnUnidentifiedEntryInRange(
        int earlierEntry, int earlierEnd, int nextStart, int nextEnd, bool unknown)
    {
        const long finalized = 900;
        var publication = new FrameTimingRecord(1, 950, 950, 1, FrameTimingSource.None,
                                                 FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                                 SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 850);
        var earlier = new FrameTimingRecord(2, Start, earlierEnd, 1, FrameTimingSource.DxgiPresent, FrameTimingSpan.MainReplay,
                                            FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                            SnapshotId: 7, SnapshotAgeTicks: earlierEntry - finalized,
                                            SnapshotAgeSampleTick: earlierEntry < Start ? earlierEntry : 0);
        var next = earlier with
        {
            OperationId = 3, StartTick = nextStart, EndTick = nextEnd,
            SnapshotId = null, SnapshotAgeTicks = null, SnapshotAgeSampleTick = 0,
        };
        // An entry before the measured range has no retained point. Otherwise pair the point with that replay.
        var pointTick = earlierEntry < Start ? 1150 : earlierEntry;
        var knownPoint = publication with
        {
            OperationId = 4, StartTick = pointTick, EndTick = pointTick, Span = FrameTimingSpan.CaptureReplayEntry,
            SnapshotAgeTicks = pointTick - finalized, ControlsClosedTick = null,
        };
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, [earlier, next, knownPoint]);
        var old = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [publication], true);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, old.Qualification.Status);
        var path = this.PathFor("earlier-elapsed-replay.frametime");
        FrameTimingCaptureFile.Write(path, old);

        var lines = File.ReadAllLines(path);
        Array.Reverse(lines, 3, lines.Length - 3);
        File.WriteAllLines(path, lines);

        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(loaded.Summary.CoverageComplete);
        Assert.Equal(1, loaded.Qualification.ReplayEntries);
        Assert.Equal(1, Analyze(loaded).UnknownReplayAges);
        Assert.Equal(unknown ? FrameTimingCaptureQualificationStatus.Unknown : FrameTimingCaptureQualificationStatus.Qualified,
                     loaded.Qualification.Status);
    }

    [Theory]
    [InlineData(1210, 1220, null, true)]
    [InlineData(1100, 1110, null, true)]
    [InlineData(1080, 1100, null, false)]
    [InlineData(1100, 1100, null, false)]
    [InlineData(1080, 1090, nameof(FrameTimingSpan.MainRender), true)]
    [InlineData(1080, 1090, nameof(FrameTimingSpan.OverlayCallback), true)]
    [InlineData(1080, 1090, nameof(FrameTimingSpan.ReplayReaderGuard), true)]
    public void ReaderDoesNotQualifyAnUnidentifiedReplayProvenInRange(int drawStart, int drawEnd, string? enclosingSpan, bool unknown)
    {
        var fixture = MakeCapture(false);
        var publication = new FrameTimingRecord(1, 950, 950, 1, FrameTimingSource.None,
                                                 FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                                 SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 850);
        var knownEntry = new FrameTimingRecord(2, 1100, 1100, 1, FrameTimingSource.None,
                                               FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                               SnapshotId: 7, SnapshotAgeTicks: 200);
        var unknownReplay = new FrameTimingRecord(3, drawStart, drawEnd, 1, FrameTimingSource.DxgiPresent,
                                                  FrameTimingSpan.MainReplay, FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed);
        FrameTimingRecord[] records = [knownEntry, unknownReplay];
        if (enclosingSpan is { } name)
        {
            records = name != nameof(FrameTimingSpan.OverlayCallback)
                          ? [..records, unknownReplay with
                              {
                                  StartTick = 1040,
                                  EndTick = name == nameof(FrameTimingSpan.ReplayReaderGuard) ? 1050 : unknownReplay.EndTick,
                                  Span = name == nameof(FrameTimingSpan.MainRender) ? FrameTimingSpan.MainRender : FrameTimingSpan.ReplayReaderGuard,
                              }]
                          : [..records, unknownReplay with { StartTick = 1050, EndTick = 1050, Span = FrameTimingSpan.OverlayCallback,
                                                             Kind = FrameTimingRecordKind.Cadence, Outcome = FrameTimingOutcome.Unknown }];
        }

        if (drawStart == 1210)
        {
            var unknownEntry = knownEntry with { OperationId = 4, StartTick = 1200, EndTick = 1200, SnapshotId = null, SnapshotAgeTicks = null };
            var withEntryPath = this.PathFor("unknown-replay-with-entry.frametime");
            FrameTimingCaptureFile.Write(withEntryPath, MakeDocument([..records, unknownEntry]));
            var withEntry = FrameTimingCaptureFile.Read(withEntryPath).Capture;
            Assert.Equal(FrameTimingCaptureQualificationStatus.Unknown, withEntry.Qualification.Status);
            Assert.Equal(2, withEntry.Qualification.ReplayEntries);
        }

        // The former qualification is internally consistent if only points are counted.
        var old = MakeDocument(records);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, old.Qualification.Status);
        var path = this.PathFor("unknown-replay-without-entry.frametime");
        FrameTimingCaptureFile.Write(path, old);

        var loaded = FrameTimingCaptureFile.Read(path).Capture;
        Assert.Equal(unknown ? FrameTimingCaptureQualificationStatus.Unknown : FrameTimingCaptureQualificationStatus.Qualified,
                     loaded.Qualification.Status);
        Assert.True(loaded.Summary.CoverageComplete);
        Assert.Equal(1, loaded.Qualification.ReplayEntries);
        Assert.Equal(1, Analyze(loaded).UnknownReplayAges);

        if (unknown)
        {
            var correctedPath = this.PathFor("corrected-replay-qualification.frametime");
            FrameTimingCaptureFile.Write(correctedPath, loaded);
            Assert.Equal(loaded.Qualification, FrameTimingCaptureFile.Read(correctedPath).Capture.Qualification);

            var lines = File.ReadAllLines(path);
            lines[1] = lines[1].Replace("\"replayEntries\":1", "\"replayEntries\":2", StringComparison.Ordinal);
            File.WriteAllLines(path, lines);
            Assert.Contains("qualification does not match", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
        }

        FrameTimingFrozenCapture MakeDocument(FrameTimingRecord[] retained)
        {
            var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, retained);
            return new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [publication], true);
        }
    }

    [Fact]
    public void ReaderRecomputesStartTickIdleForLegacyQualificationWithoutTrustingOtherFields()
    {
        var active = new FrameTimingRecord(1, 900, 900, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureLiveAnalysisActive, FrameTimingRecordKind.Point);
        var hidden = active with
        {
            OperationId = 2,
            StartTick = 950,
            EndTick = 950,
            Span = FrameTimingSpan.CaptureHiddenPublication,
            SnapshotId = 7,
            SnapshotAgeTicks = 25,
            ControlsClosedTick = 850,
        };
        var idle = active with { OperationId = 3, StartTick = Start, EndTick = Start, Span = FrameTimingSpan.CaptureLiveAnalysisIdle };
        var replay = idle with
        {
            OperationId = 4,
            StartTick = 1100,
            EndTick = 1100,
            Span = FrameTimingSpan.CaptureReplayEntry,
            SnapshotId = 7,
            SnapshotAgeTicks = 175,
        };
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, [idle, replay]);
        var fixture = MakeCapture(false);
        var path = this.PathFor("legacy-idle-qualification.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [active, hidden], true));
        RewriteCollectorVersion(path, 1);

        var current = FrameTimingCaptureFile.Read(path).Capture.Qualification;
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, current.Status);
        var lines = File.ReadAllLines(path);
        lines[1] = lines[1].Replace("\"status\":\"Qualified\"", "\"status\":\"Affected\"", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);
        Assert.Equal(current, FrameTimingCaptureFile.Read(path).Capture.Qualification);

        lines[1] = lines[1].Replace("\"replayEntries\":1", "\"replayEntries\":2", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);
        Assert.Contains("qualification does not match", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReaderRejectsDuplicateRendererEntryOperationIdsRegardlessOfTick(bool sameTick)
    {
        const long finalizedTick = 900;
        var hidden = new FrameTimingRecord(1, 950, 950, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                           SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 850);
        var first = new FrameTimingRecord(2, 1100, 1100, 1, FrameTimingSource.None,
                                          FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                          SnapshotId: 7, SnapshotAgeTicks: 200);
        var nextTick = sameTick ? first.StartTick : first.StartTick + 10;
        var second = first with { OperationId = 3, StartTick = nextTick, EndTick = nextTick, SnapshotAgeTicks = nextTick - finalizedTick };
        var fixture = MakeCapture(false);

        var mixedPath = this.PathFor("renderer-entry-with-unknown.frametime");
        WriteCapture(mixedPath, second with { SnapshotId = null, SnapshotAgeTicks = null });
        Assert.Equal(FrameTimingCaptureQualificationStatus.Unknown, FrameTimingCaptureFile.Read(mixedPath).Capture.Qualification.Status);

        var path = this.PathFor("renderer-entry-duplicate-id.frametime");
        WriteCapture(path, second);
        var valid = FrameTimingCaptureFile.Read(path).Capture;
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, valid.Qualification.Status);
        Assert.Equal(2, valid.Qualification.ReplayEntries);

        // The complete, qualified header remains consistent with the row count after this edit.
        // If the ticks tie, the second entry becomes an exact copy of the first.
        var lines = File.ReadAllLines(path);
        var index = Array.FindIndex(lines, static line => line.Contains("\"operationId\":3,", StringComparison.Ordinal));
        Assert.True(index >= 2);
        lines[index] = lines[index].Replace("\"operationId\":3,", "\"operationId\":2,", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);
        Assert.Contains("Duplicate renderer entry", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);

        void WriteCapture(string destination, FrameTimingRecord laterEntry)
        {
            var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 16, 0, 0, true, [first, laterEntry]);
            FrameTimingCaptureFile.Write(destination, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [hidden], true));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReaderRejectsDuplicateOrdinaryPublicationForOneSnapshot(bool duplicate)
    {
        const long publicationTick = Start + 10;
        var publication = new FrameTimingRecord(1, publicationTick, publicationTick, 1, FrameTimingSource.None,
                                                FrameTimingSpan.Step, FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 1);
        var hidden = publication with { StartTick = publicationTick + 1, EndTick = publicationTick + 1, Span = FrameTimingSpan.CaptureHiddenPublication,
                                        Kind = FrameTimingRecordKind.Point, Outcome = FrameTimingOutcome.Unknown, SnapshotAgeTicks = 2 };
        FrameTimingRecord[] records = duplicate ? [publication, hidden, publication with { OperationId = 2 }] : [publication, hidden];
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var fixture = MakeCapture(false);
        var path = this.PathFor("duplicate-publication.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));

        if (!duplicate)
            Assert.Equal<FrameTimingRecord>(records, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains("Duplicate Step publication", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(true, 8L)]
    [InlineData(false, null)]
    [InlineData(false, 0L)]
    [InlineData(false, -1L)]
    public void ReaderRequiresOneOrdinaryPublicationWithAPositiveIdPerStep(bool addPublication, long? snapshotId)
    {
        const long tick = Start + 10;
        var publication = new FrameTimingRecord(2, tick, tick, 1, FrameTimingSource.None, FrameTimingSpan.Step,
                                                FrameTimingRecordKind.Publication, FrameTimingOutcome.Completed, SnapshotId: 7);
        var hidden = publication with { StartTick = tick + 1, EndTick = tick + 1, Span = FrameTimingSpan.CaptureHiddenPublication,
                                        Kind = FrameTimingRecordKind.Point, Outcome = FrameTimingOutcome.Unknown,
                                        SnapshotAgeTicks = 2, ControlsClosedTick = tick - 1 };
        var fixture = MakeCapture(false);
        var baseline = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [publication, hidden]);
        var baselinePath = this.PathFor("one-publication.frametime");
        FrameTimingCaptureFile.Write(baselinePath, new(fixture.Options, fixture.StopReason, baseline, fixture.ArmedTick, [], true));
        var loaded = FrameTimingCaptureFile.Read(baselinePath).Capture;
        Assert.Equal<FrameTimingRecord>(baseline.Records, loaded.Summary.Records);
        Assert.Equal(1, Analyze(loaded).Publications);

        FrameTimingRecord[] records = addPublication
                                         ? [publication, hidden, publication with { StartTick = tick + 2, EndTick = tick + 2, SnapshotId = snapshotId }]
                                         : [publication with { SnapshotId = snapshotId }, hidden];
        var candidate = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var candidatePath = this.PathFor("invalid-step-publication.frametime");
        FrameTimingCaptureFile.Write(candidatePath, new(fixture.Options, fixture.StopReason, candidate, fixture.ArmedTick, [], true));

        var error = addPublication ? "Duplicate Step publication for one operation" : "Step publication requires a positive snapshot ID";
        Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(candidatePath)).Message);
    }

    [Theory]
    [InlineData(1100L, 900L, 7L, false, "disagree on the snapshot ID")]
    [InlineData(1100L, 900L, 8L, false, "hidden publication precedes the ordinary Step publication")]
    [InlineData(1100L, 1100L, 8L, false, null)]
    [InlineData(1100L, 1110L, 8L, false, null)]
    [InlineData(null, 900L, 8L, false, null)]
    [InlineData(1100L, null, 8L, false, null)]
    [InlineData(1100L, 1110L, 8L, true, "Step publication must have a Completed outcome")]
    public void ReaderChecksStepPublicationMarkersWhenRetainedTogether(
        long? ordinaryTick, long? hiddenTick, long hiddenSnapshotId, bool failed, string? error)
    {
        const long finalizedTick = 850;
        const long replayTick = 1300;
        var replay = new FrameTimingRecord(3, replayTick, replayTick, 1, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                           SnapshotId: 8, SnapshotAgeTicks: replayTick - finalizedTick);
        FrameTimingRecord[] records = [replay];
        ImmutableArray<FrameTimingRecord> leadIn = [];
        if (ordinaryTick is { } publishAt)
        {
            records = [..records, new(2, publishAt, publishAt, 1, FrameTimingSource.None, FrameTimingSpan.Step,
                                     FrameTimingRecordKind.Publication, failed ? FrameTimingOutcome.Failed : FrameTimingOutcome.Completed, SnapshotId: 8)];
        }

        if (hiddenTick is { } hiddenAt)
        {
            var hidden = new FrameTimingRecord(2, hiddenAt, hiddenAt, 1, FrameTimingSource.None,
                                               FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                               SnapshotId: hiddenSnapshotId, SnapshotAgeTicks: hiddenAt - finalizedTick, ControlsClosedTick: 800);
            if (hiddenAt < Start)
                leadIn = [hidden];
            else
                records = [..records, hidden];
        }

        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, records);
        var fixture = MakeCapture(false);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, leadIn, true);
        var path = this.PathFor("step-publication-markers.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        if (error is null)
            Assert.Equal<FrameTimingRecord>(summary.Records, FrameTimingCaptureFile.Read(path).Capture.Summary.Records);
        else
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Fact]
    public void ReaderRejectsDuplicateHiddenPublicationWithoutOrdinaryMarker()
    {
        var first = new FrameTimingRecord(1, 800, 800, 1, FrameTimingSource.None,
                                          FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                                          SnapshotId: 7, SnapshotAgeTicks: 50, ControlsClosedTick: 700);
        var next = first with { OperationId = 2, StartTick = 900, EndTick = 900, SnapshotId = 8, SnapshotAgeTicks = 25, ControlsClosedTick = 850 };
        var entry = new FrameTimingRecord(3, 1100, 1100, 1, FrameTimingSource.None,
                                          FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                                          SnapshotId: 8, SnapshotAgeTicks: 225);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [entry]);
        var fixture = MakeCapture(false);
        var path = this.PathFor("duplicate-hidden-publication.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [first, next], true));
        var baseline = FrameTimingCaptureFile.Read(path).Capture;
        Assert.True(baseline.Summary.CoverageComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, baseline.Qualification.Status);

        var lines = File.ReadAllLines(path);
        Assert.Contains("\"operationId\":2,", lines[3]);
        lines[3] = lines[3].Replace("\"operationId\":2,", "\"operationId\":1,", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("Duplicate hidden publication", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(false, 1L, -1L, false)]
    [InlineData(true, 1L, -1L, false)]
    [InlineData(false, 1L, null, false)]
    [InlineData(true, null, 0L, false)]
    [InlineData(false, 0L, 0L, false)]
    [InlineData(true, -1L, 0L, false)]
    [InlineData(false, null, null, true)]
    [InlineData(true, null, null, true)]
    [InlineData(false, 1L, 0L, true)]
    [InlineData(true, 1L, 0L, true)]
    public void ReaderRequiresReplaySnapshotIdAndAgeTogether(bool isEntry, long? snapshotId, long? age, bool canRead)
    {
        const long tick = Start + 10;
        var replay = new FrameTimingRecord(1, tick, isEntry ? tick : tick + 1, 1, FrameTimingSource.None,
                                           isEntry ? FrameTimingSpan.CaptureReplayEntry : FrameTimingSpan.MainReplay,
                                           isEntry ? FrameTimingRecordKind.Point : FrameTimingRecordKind.Elapsed,
                                           isEntry ? FrameTimingOutcome.Unknown : FrameTimingOutcome.Completed,
                                           SnapshotId: snapshotId, SnapshotAgeTicks: age);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [replay]);
        var fixture = MakeCapture(false);
        var path = this.PathFor("replay-snapshot-pair.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));

        if (canRead)
            Assert.Equal(replay, Assert.Single(FrameTimingCaptureFile.Read(path).Capture.Summary.Records));
        else
            Assert.Contains("snapshot ID and age", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Fact]
    public void ReaderChecksOperationSourceAcrossLeadInAndMeasurement()
    {
        var publication = new FrameTimingRecord(1, Start - 1, Start - 1, 1, FrameTimingSource.KernelPresent,
                                                FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point);
        var measuredChild = publication with
        {
            StartTick = Start,
            EndTick = Start + 1,
            Span = FrameTimingSpan.Retirement,
            Kind = FrameTimingRecordKind.Elapsed,
            Outcome = FrameTimingOutcome.Completed,
        };
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [measuredChild]);
        var fixture = MakeCapture(false);
        var path = this.PathFor("operation-source-lead-in.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [publication], true));
        Assert.True(FrameTimingCaptureFile.Read(path).Capture.Summary.CoverageComplete);

        var lines = File.ReadAllLines(path);
        Assert.Contains("\"span\":\"Retirement\"", lines[^1]);
        lines[^1] = lines[^1].Replace("\"source\":\"KernelPresent\"", "\"source\":\"None\"", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("disagree on their source", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReaderRejectsRepeatedCallbackOperationAtAnotherTickAndSource(bool completion)
    {
        var first = Entry(1, Start + 10);
        if (completion)
            first = first with { Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed };

        var repeated = first with
        {
            StartTick = Start + 20,
            EndTick = Start + 20,
            Source = FrameTimingSource.KernelPresent,
            Span = FrameTimingSpan.KernelPresent,
        };
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, false, [first, repeated]);
        var fixture = MakeCapture(false);
        var path = this.PathFor("repeated-operation.frametime");
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));

        Assert.Contains("Duplicate callback", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData(false, "none", 1, true)]
    [InlineData(true, "matching", 1, true)]
    [InlineData(true, "different tick", 1, false)]
    [InlineData(true, "different source", 1, false)]
    [InlineData(true, "matching", 2, false)]
    [InlineData(false, "matching", 2, true)]
    public void ReaderChecksCadenceCoverageAtTheMissingEntry(bool validated, string loss, int missingEntryCount, bool canRead)
    {
        const long tick = Start + 20;
        ImmutableArray<FrameTimingCaptureCadenceLoss> losses = loss switch
        {
            "matching" => [new(FrameTimingSource.FrameworkUpdate, tick, tick)],
            "different tick" => [new(FrameTimingSource.FrameworkUpdate, tick + 1, tick + 1)],
            "different source" => [new(FrameTimingSource.KernelPresent, tick, tick)],
            _ => [],
        };
        var completions = Enumerable.Range(2, missingEntryCount).Select(operationId =>
            new FrameTimingRecord(operationId, tick, tick + 1, 1, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate,
                                  FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed));
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, losses.Length, 0, validated,
            [Entry(1, Start + 10), ..completions], cadenceLosses: losses);
        var path = this.PathFor("coverage.frametime");
        var fixture = MakeCapture(false);
        FrameTimingCaptureFile.Write(path, new(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true));

        if (canRead)
        {
            var loaded = FrameTimingCaptureFile.Read(path).Capture.Summary;
            Assert.False(loaded.CoverageComplete);
            Assert.Equal(validated, loaded.ReadValidated);
            Assert.Equal<FrameTimingRecord>(summary.Records, loaded.Records);
        }
        else
        {
            Assert.Contains("missing its cadence entry", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void ReaderRejectsLocalizedLossCountsV1CouldNotProduce(int dropped, int lossCount)
    {
        var path = this.PathFor("losses.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(true));
        var lines = File.ReadAllLines(path);
        lines[1] = lines[1].Replace("\"droppedRecords\":1", $"\"droppedRecords\":{dropped}", StringComparison.Ordinal)
                           .Replace("\"cadenceLossCount\":1", $"\"cadenceLossCount\":{lossCount}", StringComparison.Ordinal)
                           .Replace("\"readValidated\":true", "\"readValidated\":false", StringComparison.Ordinal);
        File.WriteAllLines(path, lines.Take(2).Concat(Enumerable.Repeat(lines[2], lossCount)).Concat(lines.Skip(3)));

        Assert.Contains("Invalid frame timing capture metadata", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Fact]
    public void ReaderRejectsCadenceLossThatIsNotOneV1Entry()
    {
        var path = this.PathFor("loss-range.frametime");
        FrameTimingCaptureFile.Write(path, MakeCapture(true));
        var lines = File.ReadAllLines(path);
        var original = $"\"endTick\":{LastEntry + 1000}";
        Assert.Contains(original, lines[2]);
        lines[2] = lines[2].Replace(original, $"\"endTick\":{LastEntry + 1001}", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);

        Assert.Contains("single entry tick", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path)).Message);
    }

    [Theory]
    [InlineData("routes")]
    [InlineData("route")]
    [InlineData("settings")]
    [InlineData("role")]
    [InlineData("loss")]
    [InlineData("bound")]
    [InlineData("leadIn")]
    [InlineData("measured")]
    [InlineData("replay")]
    public void LegacyFilesRejectNewFieldsAndSourcesEvenWhenExplicitlyEmpty(string change)
    {
        var path = this.PathFor("legacy.frametime");
        var original = MakeCapture(true) with
        {
            CollectorVersion = 5,
            LeadInEvidence = [new(20, Start - 2, Start - 2, 1, FrameTimingSource.DxgiPresent,
                                  FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence)],
        };
        FrameTimingCaptureFile.Write(path, original);
        var token = TestContext.Current.CancellationToken;
        var (document, digest) = FrameTimingCaptureFile.ReadForInspection(path, token);
        Assert.True(document.CanSanitize);
        var rows = File.ReadAllLines(path);
        var header = JsonNode.Parse(rows[1])!;
        var settings = header["options"]!["settings"]!;
        var loss = JsonNode.Parse(rows[2])!;
        var first = JsonNode.Parse(rows[3])!;
        var last = JsonNode.Parse(rows[^1])!;
        switch (change)
        {
            case "routes": header["routes"] = null; break;
            case "route": settings["route"] = null; break;
            case "settings": settings["effectivePresentationSource"] = "GameOverlay"; break;
            case "role": first["role"] = "Unknown"; break;
            case "loss": loss["source"] = "ReShadeLatePresent"; break;
            case "bound":
                header["readValidated"] = false;
                header["cadenceReadValidated"] = true;
                header["cadenceUncertainty"] = new JsonArray(new JsonObject { ["source"] = "GameOverlay", ["fromTick"] = Start });
                break;
            case "leadIn": first["source"] = "ReShadeLatePresent"; break;
            case "measured":
                last["source"] = "GameOverlay";
                last["span"] = "OverlayCallback";
                break;
            case "replay":
                first["source"] = "DxgiPresent";
                first["span"] = "CaptureReplayEntry";
                first["kind"] = "Point";
                break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }

        rows[1] = header.ToJsonString();
        rows[2] = loss.ToJsonString();
        rows[3] = first.ToJsonString();
        rows[^1] = last.ToJsonString();
        File.WriteAllLines(path, rows);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.ReadForInspection(path, token));
        var output = this.PathFor("converted.frametime");
        Assert.Throws<FrameTimingSourceChangedException>(() => FrameTimingCaptureFile.ConvertToSanitized(path, digest, output, token));
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData(nameof(FrameTimingRole.Correlation), nameof(FrameTimingSpan.MainReadyAttempt))]
    [InlineData(nameof(FrameTimingRole.Observation), nameof(FrameTimingSpan.MainContention))]
    [InlineData(nameof(FrameTimingRole.Observation), nameof(FrameTimingSpan.MainRender))]
    public void AListenerWithoutDrawAdmissionCannotSupplyDrawWork(string listener, string work)
    {
        var role = Enum.Parse<FrameTimingRole>(listener);
        var span = Enum.Parse<FrameTimingSpan>(work);
        var entry = new FrameTimingRecord(1, Start, Start, 1, FrameTimingSource.ReShadePresent,
                                         FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence, Role: role);
        var invalid = entry with
        {
            Span = span, Target = FrameTimingTarget.Display,
            Kind = span == FrameTimingSpan.MainRender ? FrameTimingRecordKind.Elapsed : FrameTimingRecordKind.Point,
            Outcome = span == FrameTimingSpan.MainRender ? FrameTimingOutcome.Completed : FrameTimingOutcome.Unknown,
        };
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, [entry, invalid]);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true);
        var path = this.PathFor("non-drawing.frametime");
        FrameTimingCaptureFile.Write(path, capture);
        var token = TestContext.Current.CancellationToken;
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.ReadForInspection(path, token));
        Assert.Throws<FrameTimingSourceChangedException>(() =>
            FrameTimingCaptureFile.ConvertToSanitized(path, [], this.PathFor("copy.frametime"), token));
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(this.PathFor("shared.frametime"), capture, sanitize: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARendererEntryMustAgreeWithRetainedParentEvidenceIncludingLeadIn(bool parentInLeadIn)
    {
        var fixture = MakeCapture(false);
        var tick = parentInLeadIn ? Start - 1 : Start;
        var parent = new FrameTimingRecord(1, tick, tick, 2, FrameTimingSource.ReShadeLatePresent,
                                           FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence, Role: FrameTimingRole.Draw);
        var replay = new FrameTimingRecord(2, Start + 10, Start + 10, 2, FrameTimingSource.GameOverlay,
                                           FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point, ReplayParentId: 1);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, 32, 0, 0, true, parentInLeadIn ? [replay] : [parent, replay]);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, parentInLeadIn ? [parent] : [], true);
        var path = this.PathFor("wrong-source.frametime");
        FrameTimingCaptureFile.Write(path, capture);
        Assert.Contains("parent operation", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken)).Message);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(this.PathFor("shared.frametime"), capture, sanitize: true));
    }

    [Fact]
    public void CallbackAndStandaloneRecordBoundariesRoundTrip()
    {
        (FrameTimingSource Source, FrameTimingSpan Span)[] callbacks =
        [
            (FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate),
            (FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent),
            (FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback),
            (FrameTimingSource.LegacyReShadePresent, FrameTimingSpan.OverlayCallback),
            (FrameTimingSource.ReShadePresent, FrameTimingSpan.OverlayCallback),
            (FrameTimingSource.ReShadeOverlay, FrameTimingSpan.OverlayCallback),
        ];
        var callbackRecords = callbacks.SelectMany((callback, index) => new[]
        {
            new FrameTimingRecord(index + 1, Start + index, Start + index, 1, callback.Source, callback.Span, FrameTimingRecordKind.Cadence),
            new FrameTimingRecord(index + 1, Start + index, Start + index, 1, callback.Source, callback.Span,
                                  FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed),
        });

        FrameTimingRecord[] records =
        [
            ..callbackRecords,
            Entry(9, Start), // A different update legitimately shares the tick and need not have completed.
            new(7, Start + 20, Start + 25, 1, FrameTimingSource.None, FrameTimingSpan.Step, FrameTimingRecordKind.Elapsed,
                FrameTimingOutcome.Completed),
            new(7, Start + 21, Start + 22, 1, FrameTimingSource.None, FrameTimingSpan.SecondaryDraw, FrameTimingRecordKind.Elapsed,
                FrameTimingOutcome.Completed),
            new(7, Start + 22, Start + 23, 1, FrameTimingSource.None, FrameTimingSpan.SecondaryDraw, FrameTimingRecordKind.Elapsed,
                FrameTimingOutcome.Completed),
            new(7, Start + 22, Start + 23, 1, FrameTimingSource.None, FrameTimingSpan.SecondaryPresent, FrameTimingRecordKind.Elapsed,
                FrameTimingOutcome.Completed),
            new(7, Start + 23, Start + 24, 1, FrameTimingSource.None, FrameTimingSpan.SecondaryPresent, FrameTimingRecordKind.Elapsed,
                FrameTimingOutcome.Completed),
            new(7, Start + 24, Start + 24, 1, FrameTimingSource.None, FrameTimingSpan.Step, FrameTimingRecordKind.Publication,
                FrameTimingOutcome.Completed, SnapshotId: 1),
            new(8, Start + 25, Start + 30, 1, FrameTimingSource.None, FrameTimingSpan.MainRender, FrameTimingRecordKind.Elapsed,
                FrameTimingOutcome.Completed),
        ];
        var fixture = MakeCapture(false);
        var summary = FrameTimingCaptureSummary.Create(2, Start, Cutoff, 1000, FrameTimingCaptureLimits.MaximumRecords, 0, 0, true, records);
        var capture = new FrameTimingFrozenCapture(fixture.Options, fixture.StopReason, summary, fixture.ArmedTick, [], true);
        var path = this.PathFor("boundaries.frametime");
        FrameTimingCaptureFile.Write(path, capture);

        var loaded = FrameTimingCaptureFile.Read(path).Capture.Summary;
        Assert.Equal(summary.Capacity, loaded.Capacity);
        Assert.Equal<FrameTimingRecord>(summary.Records, loaded.Records);
        var update = loaded.Cadence.Single(item => item.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal(2, update.Entries.Length);
        Assert.Equal(new FrameTimingInterval(Start, Start), Assert.Single(update.Intervals));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var file in this.directory.EnumerateFiles())
            file.Delete();
        this.directory.Delete();
    }

    private static FrameTimingRange Analyze(FrameTimingFrozenCapture capture) =>
        FrameTimingRange.Create(capture.Summary, Start, Cutoff, capture.Options.Settings.TargetRate);

    private static FrameTimingFrozenCapture MakeComparisonCapture(
        long clockFrequency, int cadenceTicks, int? elapsedTicks, int ageTicks, double targetRate,
        FrameTimingSource presentationSource = FrameTimingSource.DxgiPresent)
    {
        var fixture = MakeCapture(false, targetRate);
        var options = fixture.Options with
        {
            LeadIn = TimeSpan.Zero,
            Duration = null,
            Settings = fixture.Options.Settings with { EffectivePresentationSource = presentationSource },
        };
        var first = Entry(1, Start + 1);
        var second = Entry(2, first.StartTick + cadenceTicks);
        var replay = new FrameTimingRecord(3, Start + 200, Start + 201, 1, FrameTimingSource.None, FrameTimingSpan.MainReplay,
                                           FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed, SnapshotId: 1, SnapshotAgeTicks: ageTicks);
        FrameTimingRecord[] records = elapsedTicks is { } ticks
            ? [first, second, replay, first with { EndTick = first.StartTick + ticks, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed }]
            : [first, second, replay];
        var summary = FrameTimingCaptureSummary.Create(2, Start, Start + clockFrequency, clockFrequency, 16, 0, 0, true, records);
        return new(options, FrameTimingCaptureStopReason.Manual, summary, Start, [], true);
    }

    private static FrameTimingFrozenCapture MakeCapture(bool lostEntry, double targetRate = 60, bool dropOutsideRange = false)
    {
        var settings = new FrameTimingCaptureSettings(targetRate, FrameTimingSource.DxgiPresent, false, false,
                                                      "15.0.4.1", "abcdef-dirty", "Local build");
        var options = new FrameTimingCaptureOptions(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(60), settings,
                                                   new("Fixed route", "Test machine", false));
        var potentiallyLostTick = LastEntry + 1000;
        ImmutableArray<FrameTimingCaptureCadenceLoss> losses = lostEntry
            ? [new(FrameTimingSource.FrameworkUpdate, potentiallyLostTick, potentiallyLostTick)]
            : [];
        var summary = FrameTimingCaptureSummary.Create(
            2, Start, Cutoff, 1000, 32, lostEntry || dropOutsideRange ? 1 : 0, 0, true,
            [Entry(1, Start + 10), Entry(2, Start + 20), Entry(3, Start + 40), Entry(4, Start + 50), Entry(5, LastEntry),
             new(1, Start + 10, Start + 11, 1, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate,
                 FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed, NativeStatus: 0)],
            cadenceLosses: losses);
        return new(options, FrameTimingCaptureStopReason.Deadline, summary, Start - 500, [], true);
    }

    private static FrameTimingRecord Entry(long id, long tick) =>
        new(id, tick, tick, 1, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence);

    private static void RewriteCollectorVersion(string path, int collectorVersion)
    {
        if (collectorVersion == FrameTimingCaptureFile.CollectorVersion)
            return;

        var lines = File.ReadAllLines(path);
        lines[1] = lines[1].Replace($"\"collectorVersion\":{FrameTimingCaptureFile.CollectorVersion}",
                                    $"\"collectorVersion\":{collectorVersion}", StringComparison.Ordinal);
        File.WriteAllLines(path, lines);
    }

    private string PathFor(string name) => Path.Combine(this.directory.FullName, name);
}
