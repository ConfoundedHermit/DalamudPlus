using System;
using System.IO;
using System.Security.Cryptography;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingSanitizedComparisonTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("dalamud-timing-comparison-");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WarningsFollowEachValidatedFileAndNamedLoadsRemainIndependent(bool sanitizeBaseline, bool sanitizeCandidate)
    {
        var token = TestContext.Current.CancellationToken;
        var baseline = this.Save(Capture("First", 20, true), sanitizeBaseline);
        var candidate = this.Save(Capture("Second", 30, false), sanitizeCandidate);
        var pair = FrameTimingCaptureComparison.Compare(
            FrameTimingCaptureComparison.Read(baseline, token), FrameTimingCaptureComparison.Read(candidate, token));

        Assert.False(pair.CandidateIsLocalOriginal);
        Assert.Equal(sanitizeBaseline, pair.Baseline.IsSanitized);
        Assert.Equal(sanitizeCandidate, pair.Candidate.IsSanitized);
        Assert.Equal(sanitizeBaseline, pair.Limits.Contains(FrameTimingComparisonLimit.BaselineSanitized));
        Assert.Equal(sanitizeCandidate, pair.Limits.Contains(FrameTimingComparisonLimit.CandidateSanitized));
        Assert.Equal(!sanitizeBaseline && !sanitizeCandidate, pair.Limits.Contains(FrameTimingComparisonLimit.OperatorNotesDiffer));
        Assert.Contains(FrameTimingComparisonLimit.OperatorConfirmationMissing, pair.Limits);
        Assert.True(pair.Baseline.Notes.ConfirmClosedControls);
        Assert.False(pair.Candidate.Notes.ConfirmClosedControls);
        Assert.Equal(sanitizeBaseline ? "Withheld" : "Build First", pair.Baseline.Settings.BuildVersion);
        Assert.Equal(sanitizeCandidate ? "Withheld" : "Build Second", pair.Candidate.Settings.BuildVersion);
        Assert.Equal(new DetailOwner("First", sanitizeBaseline ? 1 : 23), Assert.Single(pair.Baseline.Details!.Owners));
        Assert.Equal(new DetailOwner("Second", sanitizeCandidate ? 1 : 23), Assert.Single(pair.Candidate.Details!.Owners));
        Assert.Equal(20, Assert.Single(pair.Baseline.Details.Distributions).Statistics.Max);
        Assert.Equal(30, Assert.Single(pair.Candidate.Details.Distributions).Statistics.Max);

        var update = Assert.Single(pair.Cadence, row => row.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal(new FrameTimingComparedMeasurement(20, 30), update.Statistics.P50);
        Assert.Equal(10, update.Statistics.P50.Delta);
        Assert.Equal(50, update.Statistics.P50.PercentChange);
        Assert.Equal(new FrameTimingComparedMeasurement(880, 870), update.TrailingGap);
    }

    [Fact]
    public void SanitizedInspectionPreservesNamesWithoutMergingSeparateLoads()
    {
        const string name = "Fixture \"星\"";
        var source = Capture(name, 20, true);
        var details = source.Details!;
        var early = Assert.Single(details.Records) with { Owner = 3 };
        var late = early with { Id = 98, RootId = 98, Owner = 1, StartTick = 1250, EndTick = 1280 };
        var capture = source with
        {
            Details = details with
            {
                Owners = [new(name, 71), new("Unused", 82), new(name, 96)],
                Records = [early, late],
            },
        };
        var preview = FrameTimingCaptureComparison.Inspect(this.Save(capture, sanitize: true), TestContext.Current.CancellationToken);
        var view = Assert.IsType<FrameTimingDetailProjection>(preview.Metadata.Details);
        Assert.Equal<DetailOwner>([new(name, 1), new(name, 2)], view.Owners);
        Assert.Equal(20, Assert.Single(view.Distributions, row => row.Longest.Owner == 1).Statistics.Max);
        Assert.Equal(30, Assert.Single(view.Distributions, row => row.Longest.Owner == 2).Statistics.Max);
    }

    [Fact]
    public void LocalOriginalKeepsItsEditedNotesAfterSanitizedExport()
    {
        var token = TestContext.Current.CancellationToken;
        var source = Capture("Private", 20, true);
        var local = source with { Options = source.Options with { Sanitize = true } };
        var notes = new FrameTimingCaptureNotes("Updated workload", "Updated host", true);
        var path = this.Save(local, sanitize: false);
        var inspected = FrameTimingCaptureComparison.Inspect(path, token);
        Assert.True(inspected.Metadata.IsSanitized);
        Assert.Equal(new FrameTimingCaptureNotes("", "", true), inspected.Metadata.Notes);
        Assert.Contains("already sanitized", inspected.ConversionUnavailableReason);
        Assert.Null(inspected.InspectedPath);
        Assert.Null(inspected.Digest);

        var result = FrameTimingCaptureComparison.Compare(inspected, FrameTimingCaptureComparison.Analyze(local, notes, token));
        Assert.True(result.CandidateIsLocalOriginal);
        Assert.False(result.Candidate.IsSanitized);
        Assert.Equal(notes, result.Candidate.Notes);
        Assert.Equal(new DetailOwner("Private", 1), Assert.Single(result.Baseline.Details!.Owners));
        Assert.Equal(new DetailOwner("Private", 23), Assert.Single(result.Candidate.Details!.Owners));
        Assert.Contains(FrameTimingComparisonLimit.BaselineSanitized, result.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.CandidateSanitized, result.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.OperatorNotesDiffer, result.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.OperatorConfirmationMissing, result.Limits);
        Assert.Equal(0, Assert.Single(result.Cadence, row => row.Source == FrameTimingSource.FrameworkUpdate).Statistics.P50.Delta);
    }

    [Fact]
    public void OnlyEligibleInspectionsRetainTheSourceIdentity()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(this.directory.FullName, "dalamud-frame-timing-sanitized-123.frametime");
        FrameTimingCaptureFile.Write(path, Capture("Plugin 01", 20, true));
        var inspected = FrameTimingCaptureComparison.Inspect(path, token);
        Assert.False(inspected.Metadata.IsSanitized);
        Assert.Null(inspected.ConversionUnavailableReason);
        Assert.Equal(path, inspected.InspectedPath);
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(path)), inspected.Digest);
        var compared = FrameTimingCaptureComparison.Read(path, token);
        Assert.Null(compared.InspectedPath);
        Assert.Null(compared.Digest);

        var fixture = Path.Combine(AppContext.BaseDirectory, "Utility", "Fixtures", "frame-timing-v1-smoke.frametime");
        var legacy = FrameTimingCaptureComparison.Inspect(fixture, token);
        Assert.Contains("collector 5, 6, 7 or 8", legacy.ConversionUnavailableReason);
        Assert.Null(legacy.Digest);
        Assert.Null(legacy.InspectedPath);
        File.WriteAllText(path, File.ReadAllText(fixture).Replace("\"collectorVersion\":1", "\"collectorVersion\":99", StringComparison.Ordinal));
        var unknown = FrameTimingCaptureComparison.Inspect(path, token);
        Assert.Contains("unrecognized", unknown.ConversionUnavailableReason);
        Assert.Null(unknown.Digest);
        Assert.Null(unknown.InspectedPath);
        Assert.Contains(FrameTimingComparisonLimit.CandidateCollectorValidationReduced, FrameTimingCaptureComparison.Compare(legacy, unknown).Limits);
    }

    public void Dispose() => this.directory.Delete(recursive: true);

    private static FrameTimingFrozenCapture Capture(string name, int interval, bool confirmed)
    {
        var first = new FrameTimingRecord(37, 1100, 1100, 6, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence);
        var second = first with { OperationId = 51, StartTick = 1100 + interval, EndTick = 1100 + interval };
        var summary = FrameTimingCaptureSummary.Create(
            23, 1000, 2000, 1000, 8, 0, 0, true,
            [first, first with { EndTick = 1105, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed },
             second, second with { EndTick = 1108 + interval, Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed }]);
        var options = new FrameTimingCaptureOptions(
            TimeSpan.Zero, null, new(60, FrameTimingSource.DxgiPresent, false, false, $"Build {name}", "test", null), new(name, "Host", confirmed))
        {
            Details = DetailGroup.Core,
        };
        var draw = new DetailRecord(81, 0, 81, 1200, 1200 + interval, 0, 0, 6, 6, 0, -1, -1, 1, 0, 0,
                                    DetailPhase.PluginDraw, FrameTimingSource.KernelPresent, DetailPass.Unknown, DetailResult.Completed);
        return new(options, FrameTimingCaptureStopReason.Manual, summary, 1000, [], true)
        {
            Details = new(options.Details, [draw], [new(name, 23)], 0, 0, 0, 1000, 0),
        };
    }

    private string Save(FrameTimingFrozenCapture capture, bool sanitize)
    {
        var path = Path.Combine(this.directory.FullName, $"{Guid.NewGuid():N}.frametime");
        FrameTimingCaptureFile.Write(path, capture, sanitize: sanitize);
        return path;
    }
}
