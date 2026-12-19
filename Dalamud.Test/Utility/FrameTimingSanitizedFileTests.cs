using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Dalamud.Test.Interface;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingSanitizedFileTests : IDisposable
{
    private const string Marker = "\"sanitizationVersion\":1";
    private static readonly FrameTimingCaptureOptions Options = new(
        TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(3),
        new(75, FrameTimingSource.ReShadeOverlay, true, false, "14.0.2.37", "private-revision-Ω", "private-scm-\\"),
        new("private-route-「A」", "private-host-\"B\"", false));

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("private-destination-雪-");

    [Fact]
    public void FrozenAndConvertedCopiesHaveTheSameSanitizedBytesAndDiagnosticEvidence()
    {
        var capture = QualifiedCapture();
        var notes = new FrameTimingCaptureNotes("private-edits-λ\n\"", "private-host-δ\\", true);
        var standard = this.PathFor("standard");
        var direct = this.PathFor("direct");
        var copy = this.PathFor("copy");
        var token = TestContext.Current.CancellationToken;
        FrameTimingCaptureFile.Write(standard, capture, notes);
        var original = File.ReadAllBytes(standard);
        var inspection = FrameTimingCaptureFile.ReadForInspection(standard, token);
        Assert.False(inspection.Document.IsSanitized);
        Assert.Equal(Options with { Notes = notes }, inspection.Document.Capture.Options);
        Assert.Equal(SHA256.HashData(original), inspection.Digest);
        Assert.DoesNotContain("sanitizationVersion", File.ReadAllText(standard));

        FrameTimingCaptureFile.Write(direct, capture, notes, sanitize: true);
        FrameTimingCaptureFile.ConvertToSanitized(standard, inspection.Digest, copy, token);
        Assert.Equal(original, File.ReadAllBytes(standard));
        Assert.Equal(File.ReadAllBytes(direct), File.ReadAllBytes(copy));
        Assert.Empty(this.directory.GetFiles("*.tmp"));
        Assert.DoesNotContain("private-", File.ReadAllText(copy));
        Assert.Equal(Options, capture.Options);
        Assert.Equal(800, capture.Qualification.VerifiedSnapshotId);
        Assert.Equal(400, capture.LeadInEvidence[0].ThreadId);

        // Check the serialized explanation independently of the reader's own assessment.
        var lines = File.ReadAllLines(copy);
        Assert.Equal("Dalamud Frame Timing Capture 1", lines[0]);
        var header = JsonSerializer.Deserialize<JsonElement>(lines[1]);
        Assert.Equal(1, header.GetProperty("sanitizationVersion").GetInt32());
        Assert.Equal(7, header.GetProperty("collectorVersion").GetInt32());
        Assert.Equal(1, header.GetProperty("sessionId").GetInt64());
        Assert.Equal(1, header.GetProperty("armedTick").GetInt64());
        Assert.Equal(501, header.GetProperty("startTick").GetInt64());
        Assert.Equal(3501, header.GetProperty("cutoffTick").GetInt64());
        Assert.Equal(capture.Qualification.Reason, header.GetProperty("qualification").GetProperty("reason").GetString());
        var settings = header.GetProperty("options").GetProperty("settings");
        Assert.Equal(Options.Settings.BuildVersion, settings.GetProperty("buildVersion").GetString());
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("revision").ValueKind);
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("scmVersion").ValueKind);
        var storedNotes = header.GetProperty("options").GetProperty("notes");
        Assert.Equal(string.Empty, storedNotes.GetProperty("workload").GetString());
        Assert.Equal(string.Empty, storedNotes.GetProperty("machine").GetString());
        Assert.True(storedNotes.GetProperty("confirmClosedControls").GetBoolean());
        var rows = lines.Skip(2).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal(new[] { 3, 1, 2, 5, 4, 6, 6, 7, 9 }, rows.Select(row => row.GetProperty("operationId").GetInt32()));
        Assert.Equal(new[] { 2, 2, 2, 1, 1, 2, 2, 2, 1 }, rows.Select(row => row.GetProperty("threadId").GetInt32()));
        Assert.Equal(new[] { 2, 1, 2 }, rows.Take(3).Select(row => row.GetProperty("controlsGeneration").GetInt32()));
        Assert.Equal(71, rows[0].GetProperty("controlsClosedTick").GetInt64());
        Assert.Equal(4, rows[3].GetProperty("replayParentId").GetInt64());
        Assert.Equal(691, rows[4].GetProperty("snapshotAgeSampleTick").GetInt64());
        Assert.Equal(8, rows[^1].GetProperty("replayParentId").GetInt64());

        var document = FrameTimingCaptureFile.Read(copy, TestContext.Current.CancellationToken);
        Assert.True(document.IsSanitized);
        Assert.False(document.HasReducedCollectorValidation);
        var shared = document.Capture;
        Assert.Equal(Options.Settings with { Revision = null, ScmVersion = null }, shared.Options.Settings);
        Assert.Equal(capture.Qualification with { ObservedCloseTick = 51, VerifiedSnapshotId = 1, PublicationTick = 101 }, shared.Qualification);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, shared.Qualification.Status);
        var before = FrameTimingCaptureComparison.Analyze(capture, null, TestContext.Current.CancellationToken);
        var after = FrameTimingCaptureComparison.Read(copy, token);
        Assert.Equal(before.Replay, after.Replay);
        Assert.Equal<FrameTimingComparisonPhase>(before.Phases, after.Phases);
        var update = Assert.Single(after.Cadence, c => c.Source == FrameTimingSource.FrameworkUpdate);
        Assert.Equal(100, update.Statistics.P50);
        Assert.Equal(2000, update.TrailingGapMilliseconds);
        Assert.True(update.TrailingGapIsLowerBound);
        var open = Assert.Single(shared.Recovery.Operations, op => op.Span == FrameTimingSpan.CaptureReplayEntry);
        Assert.Equal(new FrameTimingOutstandingOperation(
            9, 8, FrameTimingSource.None, FrameTimingSpan.CaptureReplayEntry, 1, 1, 1501, 2000, false), open);
    }

    [Fact]
    public async Task QualificationUsesEvidenceAndAcceptsOlderCopiesWithAnEmptyReason()
    {
        var token = TestContext.Current.CancellationToken;
        var capture = QualifiedCapture();
        var original = this.PathFor("standard");
        var copy = this.PathFor("copy");
        FrameTimingCaptureFile.Write(original, capture);
        var lines = File.ReadAllLines(original);
        var header = JsonNode.Parse(lines[1])!;
        header["qualification"]!["reason"] = "private-host-雪";
        lines[1] = header.ToJsonString();
        File.WriteAllLines(original, lines);
        var digest = FrameTimingCaptureFile.ReadForInspection(original, token).Digest;
        FrameTimingCaptureFile.ConvertToSanitized(original, digest, copy, token);
        lines = File.ReadAllLines(copy);
        header = JsonNode.Parse(lines[1])!;
        Assert.Equal(capture.Qualification.Reason, header["qualification"]!["reason"]!.GetValue<string>());

        // Even a real explanation for another outcome must not be presented as verified.
        foreach (var reason in new[] { "private", "Lead-in or capture evidence may be incomplete." })
        {
            header["qualification"]!["reason"] = reason;
            lines[1] = header.ToJsonString();
            File.WriteAllLines(copy, lines);
            await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(copy);
        }

        header["qualification"]!["reason"] = string.Empty;
        lines[1] = header.ToJsonString();
        File.WriteAllLines(copy, lines);
        var legacy = FrameTimingCaptureComparison.Inspect(copy, token);
        Assert.True(legacy.Metadata.IsSanitized);
        Assert.Equal(capture.Qualification.Reason, legacy.Metadata.Qualification.Reason);
    }

    [Theory]
    [InlineData("dalamud-plus/v20261116-2", true)]
    [InlineData("dalamud-plus/v20261213-6-g012345678-dirty", true)]
    [InlineData("v20261114", true)]
    [InlineData("14.0.2.37", true)]
    [InlineData("v14.0.2.37-1-g0123456", true)]
    [InlineData("012345678-dirty", true)]
    [InlineData("012345678", false)]
    [InlineData("112345678-dirty", false)]
    [InlineData("Local build at 2026-12-15 11:22:33", false)]
    [InlineData("dalamud-plus/v20261116-private", false)]
    [InlineData("14.0.2.37\n", false)]
    public void StructuredBuildIdentifiersSurviveExportAndConversion(string scm, bool keepScm)
    {
        const string revision = "0123456789abcdef0123456789abcdef01234567-dirty";
        var settings = Options.Settings with { Revision = revision, ScmVersion = scm };
        var capture = QualifiedCapture() with { Options = Options with { Settings = settings } };
        var token = TestContext.Current.CancellationToken;
        var source = this.PathFor("original");
        var direct = this.PathFor("direct");
        var copy = this.PathFor("converted");
        FrameTimingCaptureFile.Write(source, capture);
        FrameTimingCaptureFile.Write(direct, capture, sanitize: true);
        FrameTimingCaptureFile.ConvertToSanitized(source, FrameTimingCaptureFile.ReadForInspection(source, token).Digest, copy, token);
        Assert.Equal(File.ReadAllBytes(direct), File.ReadAllBytes(copy));
        var inspected = FrameTimingCaptureComparison.Inspect(copy, token);
        Assert.Equal(settings with { ScmVersion = keepScm ? scm : null }, inspected.Metadata.Settings);
        var pair = FrameTimingCaptureComparison.Compare(inspected, FrameTimingCaptureComparison.Read(source, token));
        Assert.DoesNotContain(FrameTimingComparisonLimit.RevisionUnavailable, pair.Limits);
    }

    [Fact]
    public void ConversionWithholdsFreeTextInPlaceOfAnAssemblyVersion()
    {
        var capture = QualifiedCapture();
        var options = Options with { Settings = Options.Settings with { BuildVersion = "private-build-雪" } };
        var source = this.PathFor("standard");
        var copy = this.PathFor("copy");
        var token = TestContext.Current.CancellationToken;
        FrameTimingCaptureFile.Write(source, capture with { Options = options });
        FrameTimingCaptureFile.ConvertToSanitized(source, FrameTimingCaptureFile.ReadForInspection(source, token).Digest, copy, token);
        Assert.DoesNotContain("private-", File.ReadAllText(copy));
        Assert.Equal("Withheld", FrameTimingCaptureFile.Read(copy, token).Capture.Options.Settings.BuildVersion);
    }

    [Fact]
    public async Task ConversionStoresTheCorrectedQualificationAndRejectsReinstatingTheUnverifiedStatus()
    {
        var standard = this.PathFor("unverified");
        var copy = this.PathFor("copy");
        var token = TestContext.Current.CancellationToken;
        var capture = QualifiedCapture(missingEntry: true);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, capture.Qualification.Status);
        FrameTimingCaptureFile.Write(standard, capture);
        var (document, digest) = FrameTimingCaptureFile.ReadForInspection(standard, token);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Unknown, document.Capture.Qualification.Status);
        FrameTimingCaptureFile.ConvertToSanitized(standard, digest, copy, token);
        var direct = this.PathFor("direct");
        FrameTimingCaptureFile.Write(direct, capture, sanitize: true);
        Assert.Equal(File.ReadAllBytes(copy), File.ReadAllBytes(direct));
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, capture.Qualification.Status);
        var qualification = FrameTimingCaptureFile.Read(copy, TestContext.Current.CancellationToken).Capture.Qualification;
        Assert.Equal(document.Capture.Qualification.Reason, qualification.Reason);
        var lines = File.ReadAllLines(copy);
        Assert.Contains("\"status\":\"Unknown\"", lines[1]);
        Assert.Equal(qualification.Reason, JsonNode.Parse(lines[1])!["qualification"]!["reason"]!.GetValue<string>());
        lines[1] = lines[1].Replace("\"status\":\"Unknown\"", "\"status\":\"Qualified\"", StringComparison.Ordinal);
        File.WriteAllLines(copy, lines);
        await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(copy);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(999, false)]
    [InlineData(5, true)]
    public void AValidDigestCannotAuthorizeAnIneligibleConversion(int collector, bool sanitized)
    {
        var path = this.PathFor("ineligible");
        var copy = this.PathFor("copy");
        var token = TestContext.Current.CancellationToken;
        FrameTimingCaptureFile.Write(path, QualifiedCapture(), sanitize: sanitized);
        var lines = File.ReadAllLines(path);
        var header = JsonNode.Parse(lines[1])!;
        header["collectorVersion"] = collector;
        lines[1] = header.ToJsonString();
        File.WriteAllLines(path, lines);
        var original = File.ReadAllBytes(path);
        var (document, digest) = FrameTimingCaptureFile.ReadForInspection(path, token);
        Assert.Equal(collector, document.CollectorVersion);
        Assert.Equal(sanitized, document.IsSanitized);
        Assert.Equal(collector == 999, document.HasReducedCollectorValidation);
        Assert.Equal(SHA256.HashData(original), digest);
        Assert.Throws<FrameTimingSourceChangedException>(() => FrameTimingCaptureFile.ConvertToSanitized(path, digest, copy, token));
        Assert.False(File.Exists(copy));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void ConversionRejectsAnOccupiedDestinationBeforeReadingTheSource()
    {
        var token = TestContext.Current.CancellationToken;
        var path = this.PathFor("source");
        FrameTimingCaptureFile.Write(path, QualifiedCapture());
        var original = File.ReadAllBytes(path);
        var stale = SHA256.HashData(original);
        stale[0] ^= 1;
        var collision = Assert.Throws<IOException>(() => FrameTimingCaptureFile.ConvertToSanitized(path, stale, path, token));
        Assert.Equal(FrameTimingCaptureFailure.FileExists, collision.HResult);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Throws<FrameTimingSourceChangedException>(() => FrameTimingCaptureFile.ConvertToSanitized(path, stale, this.PathFor("new"), token));
    }

    [Fact]
    public void FailedRowValidationRemovesTheTemporaryFileAndAllowsRetry()
    {
        var capture = QualifiedCapture();
        var standard = this.PathFor("original");
        var copy = this.PathFor("retry");
        FrameTimingCaptureFile.Write(standard, capture);
        var original = File.ReadAllBytes(standard);
        // The clocks and individual rows are valid, but the replay and publication disagree on finalization.
        var rows = capture.Summary.Records.Select(row => row.Span == FrameTimingSpan.MainReplay
                                                            ? row with { SnapshotAgeTicks = 601 }
                                                            : row).ToArray();
        var summary = FrameTimingCaptureSummary.Create(1234, 1000, 4000, 1000, 32, 0, 0, true, rows);
        // An occupied name must fail before the expensive validation and transformation of these invalid rows.
        var collision = Assert.Throws<IOException>(() => FrameTimingCaptureFile.Write(standard, capture with { Summary = summary }, sanitize: true));
        Assert.Equal(FrameTimingCaptureFailure.FileExists, collision.HResult);
        foreach (var name in new[] { "report?", "COM1", new string('a', 256) })
            Assert.Throws<ArgumentException>(() => FrameTimingCaptureFile.Write(this.PathFor(name), capture with { Summary = summary }, sanitize: true));
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(copy, capture with { Summary = summary }, sanitize: true));
        Assert.Equal(standard, Assert.Single(this.directory.GetFiles()).FullName);
        FrameTimingCaptureFile.Write(copy, capture, sanitize: true);
        Assert.True(FrameTimingCaptureFile.Read(copy, TestContext.Current.CancellationToken).IsSanitized);
        Assert.Equal(original, File.ReadAllBytes(standard));
        Assert.Empty(this.directory.GetFiles("*.tmp"));
    }

    [Theory]
    [InlineData(true, 0, 1)]
    [InlineData(false, 300, -99)]
    public void PreArmClockOriginsPreserveAgeLossAndIndependentUncertainty(bool shared, long beforeCapture, long offset)
    {
        var path = this.PathFor("loss");
        var summary = FrameTimingCaptureSummary.CreateOwned(
            77, 1000, 4000, 1000, 32, 1, 2, false,
            [
                new(60, 1000, 1010, 50, FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent,
                    FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed, CadenceBeforeCaptureTick: beforeCapture),
                new(90, 1100, 1100, 50, FrameTimingSource.None, FrameTimingSpan.MainReplay, FrameTimingRecordKind.Elapsed,
                    FrameTimingOutcome.Completed, SnapshotId: 850, SnapshotAgeTicks: 1000),
                new(100, 2000, 2000, 70, FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence),
            ],
            nonCadenceLosses: shared ? [new(1200, 1250)] : [],
            cadenceLosses: shared ? [] : [new(FrameTimingSource.KernelPresent, 1300, 1300)],
            cadenceReadValidated: true, cadenceUncertainFromTick: shared ? 2100 : null,
            cadenceUncertainty: shared ? [] : [new(FrameTimingSource.KernelPresent, 2200), new(FrameTimingSource.FrameworkUpdate, 1000)],
            cancellationToken: TestContext.Current.CancellationToken, completionReadValidated: !shared);
        var capture = new FrameTimingFrozenCapture(Options, FrameTimingCaptureStopReason.Deadline, summary, 500, [], false);
        FrameTimingCaptureFile.Write(path, capture, sanitize: true);
        var loss = JsonSerializer.Deserialize<JsonElement>(File.ReadAllLines(path)[2]);
        Assert.Equal((shared ? 1200 : 1300) + offset, loss.GetProperty(shared ? "latestStartTick" : "startTick").GetInt64());
        Assert.Equal((shared ? 1250 : 1300) + offset, loss.GetProperty(shared ? "earliestEndTick" : "endTick").GetInt64());
        var actual = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
        Assert.Equal(500 + offset, actual.ArmedTick);
        Assert.False(actual.LeadInCoverageComplete);
        Assert.False(actual.Summary.CoverageComplete);
        Assert.Equal(1, actual.Summary.DroppedRecords);
        Assert.Equal(2, actual.Summary.UnreadRecords);
        Assert.Equal(!shared, actual.Summary.CompletionReadValidated);
        Assert.Equal(shared, Assert.Single(actual.Recovery.Operations).CompletionUnknown);
        Assert.Equal(beforeCapture + offset, actual.Summary.Records.First().CadenceBeforeCaptureTick);
        var replay = Assert.Single(actual.Summary.Records, r => r.Span == FrameTimingSpan.MainReplay);
        Assert.Equal(0, replay.SnapshotAgeSampleTick);
        Assert.Equal(1000, replay.SnapshotAgeTicks);
        Assert.Equal(100 + offset, replay.EffectiveSnapshotAgeSampleTick - replay.SnapshotAgeTicks);
        foreach (var series in summary.Cadence)
        {
            var mapped = Assert.Single(actual.Summary.Cadence, c => c.Source == series.Source);
            Assert.Equal(series.UncertainFromTick + offset, mapped.UncertainFromTick);
            Assert.Equal(series.ReadValidated, mapped.ReadValidated);
            Assert.Equal(series.CoverageComplete, mapped.CoverageComplete);
        }
    }

    [Fact]
    public async Task EarlyStopDuringLeadInKeepsAnEmptyRangeAndRejectsAShiftedOrigin()
    {
        var path = this.PathFor("early");
        var summary = FrameTimingCaptureSummary.Create(55, 800, 800, 1000, 4, 0, 0, true, []);
        FrameTimingCaptureFile.Write(path, new(Options, FrameTimingCaptureStopReason.Manual, summary, 500, [], true), sanitize: true);
        var actual = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
        Assert.Equal(FrameTimingCaptureStopReason.Manual, actual.StopReason);
        Assert.Equal(1, actual.ArmedTick);
        Assert.Equal(301, actual.Summary.RetainedFromTick);
        Assert.Equal(301, actual.Summary.CutoffTick);
        var lines = File.ReadAllLines(path);
        var header = JsonNode.Parse(lines[1])!;
        header["armedTick"] = 2;
        header["startTick"] = 302;
        header["cutoffTick"] = 302;
        lines[1] = header.ToJsonString();
        File.WriteAllLines(path, lines);
        await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(path);
    }

    [Theory]
    [InlineData(long.MaxValue - 100, long.MaxValue - 20, false)] // Saturated nominal start.
    [InlineData(long.MaxValue - 1000, long.MaxValue - 20, false)] // Saturated deadline, even though Stop won.
    [InlineData(long.MaxValue - 1000, long.MaxValue, true)] // Moving the deadline would change the winning stop reason.
    [InlineData(0, long.MaxValue, false)] // Shifting a zero origin forward overflows cutoff.
    public void InvalidClockTranslationNeverPublishes(long armed, long cutoff, bool deadline)
    {
        var path = this.PathFor("overflow");
        var start = Math.Min(FrameTimingCaptureTicks.Add(armed, 500), cutoff);
        var summary = FrameTimingCaptureSummary.Create(90, start, cutoff, 1000, 4, 0, 0, true, []);
        var options = armed == 0 ? Options with { Duration = null } : Options;
        var reason = deadline ? FrameTimingCaptureStopReason.Deadline : FrameTimingCaptureStopReason.Manual;
        var capture = new FrameTimingFrozenCapture(options, reason, summary, armed, [], true);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(path, capture, sanitize: true));
        Assert.Empty(this.directory.GetFiles());
    }

    [Theory]
    [InlineData(Marker, "\"sanitizationVersion\":null")]
    [InlineData(Marker, "\"sanitizationVersion\":0")]
    [InlineData(Marker, "\"sanitizationVersion\":\"1\"")]
    [InlineData(Marker, "\"sanitizationVersion\":1.0")]
    [InlineData(Marker, "\"sanitizationVersion\":2")]
    [InlineData(Marker, Marker + "," + Marker)]
    [InlineData(Marker, "\"sanitizationVersion\":")]
    [InlineData(Marker, Marker + ",\"other\":\"private\"")]
    [InlineData("\"metricVersion\":1", "\"metricVersion\":2")]
    [InlineData("\"collectorVersion\":7", "\"collectorVersion\":4")]
    [InlineData("\"collectorVersion\":7", "\"collectorVersion\":8")]
    [InlineData("\"collectorVersion\":7", "\"collectorVersion\":999")]
    [InlineData("\"sessionId\":1", "\"sessionId\":77")]
    [InlineData("\"workload\":\"\"", "\"workload\":\"private\"")]
    [InlineData("\"machine\":\"\"", "\"machine\":\"private\"")]
    [InlineData("\"14.0.2.37\"", "\"withheld\"")]
    [InlineData("\"14.0.2.37\"", "\"14.0.2.37-private\"")]
    [InlineData("\"14.0.2.37\"", "\"14.0.2\"")]
    [InlineData("\"14.0.2.37\"", "\"14.0.2.037\"")]
    [InlineData("\"14.0.2.37\"", "\"14.0.2.65536\"")]
    [InlineData("\"14.0.2.37\"", "null")]
    [InlineData("\"revision\":null", "\"revision\":\"private\"")]
    [InlineData("\"revision\":null", "\"revision\":\"0123456789abcdef0123456789abcdef01234567-private\"")]
    [InlineData("\"scmVersion\":null", "\"scmVersion\":\"private\"")]
    [InlineData("\"scmVersion\":null", "\"scmVersion\":\"dalamud-plus/v20261116-private\"")]
    [InlineData("\"scmVersion\":null", "\"scmVersion\":\"12345678\"")]
    [InlineData(",\"revision\":null", "")]
    [InlineData(",\"scmVersion\":null", "")]
    [InlineData("\"replayEntries\":2", "\"replayEntries\":1")]
    [InlineData("\"operationId\":9", "\"operationId\":99")]
    [InlineData("\"threadId\":2", "\"threadId\":33")]
    [InlineData("\"controlsGeneration\":2", "\"controlsGeneration\":66")]
    [InlineData("\"replayParentId\":8", "\"replayParentId\":9")]
    [InlineData("\"span\":\"MainReplay\"", "\"span\":\"private\"")]
    public async Task MalformedOrUnredactedEvidenceFailsBeforeDisplay(string original, string replacement)
    {
        var path = this.PathFor("invalid");
        FrameTimingCaptureFile.Write(path, QualifiedCapture(), sanitize: true);
        var text = File.ReadAllText(path);
        Assert.Contains(original, text);
        File.WriteAllText(path, text.Replace(original, replacement, StringComparison.Ordinal));
        await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(path);
    }

    [Fact]
    public async Task OnlyTheValidatedMarkerIdentifiesASanitizedFile()
    {
        var path = this.PathFor("dalamud-frame-timing-sanitized-secret");
        var standard = this.PathFor("standard");
        FrameTimingCaptureFile.Write(path, QualifiedCapture(), sanitize: true);
        var lines = File.ReadAllLines(path);
        var header = JsonNode.Parse(lines[1])!.AsObject();
        Assert.True(header.Remove("sanitizationVersion"));
        File.WriteAllLines(path, [lines[0], header.ToJsonString(), .. lines[2..]]);
        Assert.False(FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).IsSanitized);
        File.WriteAllLines(path, lines[..^1]);
        await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(path);
        File.WriteAllLines(path, [.. lines, lines[^1]]);
        await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(path);
        FrameTimingCaptureFile.Write(standard, QualifiedCapture());
        var privateLines = File.ReadAllLines(standard);
        privateLines[1] = privateLines[1].Insert(1, Marker + ",");
        File.WriteAllLines(path, privateLines);
        await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(path);
    }

    public void Dispose() => this.directory.Delete(recursive: true);

    private static FrameTimingFrozenCapture QualifiedCapture(bool missingEntry = false)
    {
        // Stored order differs from ID order. Both visibility transitions sampled the same tick.
        var update = new FrameTimingRecord(60, 1900, 1900, 400, FrameTimingSource.FrameworkUpdate,
                                           FrameTimingSpan.FrameworkUpdate, FrameTimingRecordKind.Cadence);
        var replay = new FrameTimingRecord(40, 1200, 1210, 100, FrameTimingSource.None, FrameTimingSpan.MainReplay,
                                           FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed,
                                           SnapshotId: 800, SnapshotAgeTicks: 600, SnapshotAgeSampleTick: 1190);
        FrameTimingRecord[] records =
        [
            new(50, 1190, 1190, 100, FrameTimingSource.None, FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                FrameTimingOutcome.Completed, SnapshotId: 800, SnapshotAgeTicks: 600, ReplayParentId: 40),
            replay,
            update,
            update with { Kind = FrameTimingRecordKind.Elapsed, Outcome = FrameTimingOutcome.Completed, NativeStatus = 0 },
            update with { OperationId = 70, StartTick = 2000, EndTick = 2000 },
            // The missing parent still has to reserve a distinct ID.
            new(90, 2000, 2000, 100, FrameTimingSource.None, FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                SnapshotId: 800, SnapshotAgeTicks: 1410, ReplayParentId: 80),
        ];
        if (missingEntry)
            records = [.. records, replay with { OperationId = 100, StartTick = 1300, EndTick = 1310, SnapshotAgeTicks = 710, SnapshotAgeSampleTick = 0 }];
        var summary = FrameTimingCaptureSummary.Create(1234, 1000, 4000, 1000, 32, 0, 0, true, records);
        return new(
            Options, FrameTimingCaptureStopReason.Deadline, summary, 500,
            [
                new(30, 600, 600, 400, FrameTimingSource.None, FrameTimingSpan.CaptureHiddenPublication, FrameTimingRecordKind.Point,
                    SnapshotId: 800, SnapshotAgeTicks: 10, ControlsClosedTick: 570, ControlsGeneration: 200),
                new(10, 550, 550, 400, FrameTimingSource.None, FrameTimingSpan.CaptureControlsVisible, FrameTimingRecordKind.Point,
                    ControlsGeneration: 100),
                new(20, 550, 550, 400, FrameTimingSource.None, FrameTimingSpan.CaptureControlsHidden, FrameTimingRecordKind.Point,
                    ControlsWereVisible: true, ControlsGeneration: 200),
            ],
            true);
    }

    private string PathFor(string name) => Path.Combine(this.directory.FullName, name + ".frametime");
}
