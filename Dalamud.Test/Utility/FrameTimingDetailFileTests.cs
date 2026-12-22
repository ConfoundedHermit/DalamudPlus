using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingDetailFileTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("dalamud-timing-detail-");

    [Fact]
    public void RecordCopiesAndStandardFilesOmitLocalCallbackEvidence()
    {
        var capture = Capture([Parent(), Child()]) with
        {
            SlowCallbacks = new(
                [new(30, 0, 30, 0, 1010, 1500, new("LocalOnly", 177), 2, CallbackPhase.OpenMain, DetailResult.Failed)],
                1, 0, 0),
        };
        var copy = capture with { };
        Assert.Null(copy.SlowCallbacks);
        Assert.Same(capture.Details, copy.Details);
        Assert.Same(capture.Summary, copy.Summary);
        var path = this.Write(capture);
        Assert.Equal(File.ReadAllBytes(this.Write(copy)), File.ReadAllBytes(path));
        Assert.Null(FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture.SlowCallbacks);
        Assert.NotNull(capture.SlowCallbacks);
    }

    [Fact]
    public void BlocksRetainCrossingParentsAndOwnerGenerationsWithinTheOriginalImportLimit()
    {
        // A partial block follows a full one. The open parent began in the lead-in and
        // follows its children in file order, as can happen after ring wraparound.
        var records = Enumerable.Range(2, 512).Select(i => Child() with { Id = i, Owner = 1 + (i % 2) }).Append(Parent()).ToImmutableArray();
        var label = new string('☃', DetailOwner.MaxLabelLength);
        var fixture = Capture(records);
        var capture = fixture with { Details = fixture.Details! with { Owners = [new(label, 1), new(label, long.MaxValue)] } };
        var path = this.Write(capture);
        var document = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken);
        var actual = Assert.IsType<FrameTimingDetails>(document.Capture.Details);
        var expected = capture.Details!;
        Assert.Equal(7, document.CollectorVersion);
        Assert.False(document.HasReducedCollectorValidation);
        Assert.Equal(capture.Options, document.Capture.Options);
        Assert.Equal<DetailOwner>(expected.Owners, actual.Owners);
        Assert.Equal<DetailRecord>(expected.Records, actual.Records);
        Assert.Equal(expected.Groups, actual.Groups);
        Assert.Equal(expected.Dropped, actual.Dropped);
        Assert.Equal(expected.Evicted, actual.Evicted);
        Assert.Equal(expected.Pending, actual.Pending);
        Assert.Equal(expected.RetainedFromTick, actual.RetainedFromTick);
        Assert.Equal(expected.Unmapped, actual.Unmapped);
        Assert.True(document.Capture.Summary.CoverageComplete);

        var lines = File.ReadAllLines(path);
        var fullBlockBytes = Encoding.UTF8.GetByteCount(lines[^2]) + 2;
        Assert.Equal(63492, fullBlockBytes);
        Assert.All(lines, line => Assert.InRange(line.Length, 1, 64 * 1024));
        var maximumBlocks = (DetailBuffer.Capacity + 511) / 512;
        // Check the contributor allowance used by AggregateLimitAllowsMaximumWriterOutput
        // with every UTF-16 code unit in the last owner label escaped by the JSON writer.
        var maximumOwnerBytes = Encoding.UTF8.GetByteCount(lines[^3]) + 2L;
        var maximumBytes = (maximumBlocks * fullBlockBytes) + (DetailBuffer.MaxOwners * maximumOwnerBytes);
        Assert.InRange(maximumBytes, 1, 79L * 1024 * 1024);
    }

    [Fact]
    public void CollectorFourKeepsRendererRecoveryWithoutDetail()
    {
        var fixture = Capture([]);
        var replay = new FrameTimingRecord(3, 1200, 1200, 2, FrameTimingSource.None,
                                           FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point);
        var summary = FrameTimingCaptureSummary.Create(2, 1000, 2000, 1000, 32, 0, 0, true, [replay]);
        var capture = new FrameTimingFrozenCapture(
            fixture.Options with { Details = default }, fixture.StopReason, summary, fixture.ArmedTick, [], true);
        var lines = File.ReadAllLines(this.Write(capture));
        lines[1] = lines[1].Replace("\"collectorVersion\":7", "\"collectorVersion\":4", StringComparison.Ordinal);
        var document = Read(lines);
        Assert.Equal(4, document.CollectorVersion);
        Assert.False(document.HasReducedCollectorValidation);
        Assert.Null(document.Capture.Details);
        Assert.Equal(default, document.Capture.Options.Details);
        Assert.True(document.Capture.Recovery.HasReplayEvidence);
        Assert.Equal(replay.OperationId, Assert.Single(document.Capture.Recovery.Operations).OperationId);
    }

    [Theory]
    [InlineData("groups", 0)]
    [InlineData("groups", int.MaxValue)]
    [InlineData("recordCount", -1)]
    [InlineData("recordCount", DetailBuffer.Capacity + 1)]
    [InlineData("ownerCount", DetailBuffer.MaxOwners + 1)]
    [InlineData("dropped", -1)]
    [InlineData("evicted", -1)]
    [InlineData("pending", -1)]
    [InlineData("retainedFromTick", 999)]
    [InlineData("retainedFromTick", 2001)]
    [InlineData("unmapped", -1)]
    public void MetadataRejectsUnknownSelectionsImpossibleCountsAndBounds(string field, int value)
    {
        var lines = File.ReadAllLines(this.Write(Capture([Parent()])));
        var header = JsonNode.Parse(lines[1])!;
        header["details"]![field] = value;
        lines[1] = header.ToJsonString();
        Assert.Contains("contributor metadata", Assert.Throws<InvalidDataException>(() => Read(lines)).Message);
    }

    [Fact]
    public void ReaderRejectsTruncatedOrExtraRowsAndMislabeledCollectors()
    {
        var lines = File.ReadAllLines(this.Write(Capture([Parent()])));
        Assert.Throws<InvalidDataException>(() => Read(lines[..^1]));
        Assert.Throws<InvalidDataException>(() => Read([.. lines, lines[^1]]));
        Assert.Throws<InvalidDataException>(() => Read([.. lines[..^1], lines[^1][..^4]]));
        Assert.Throws<InvalidDataException>(() => Read([.. lines[..^1], lines[^1].Insert(1, "?").Remove(2, 1)]));
        lines[1] = lines[1].Replace("\"collectorVersion\":7", "\"collectorVersion\":4", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => Read(lines));
    }

    [Fact]
    public void DeclaredSelectionAndBlockCountMustMatchThePayload()
    {
        var lines = File.ReadAllLines(this.Write(Capture([Parent(), Child()])));
        var header = JsonNode.Parse(lines[1])!;
        var details = header["details"]!;
        details["groups"] = (int)DetailGroup.Construction;
        lines[1] = header.ToJsonString();
        Assert.Contains("contributor entry", Assert.Throws<InvalidDataException>(() => Read(lines)).Message);
        details["groups"] = (int)DetailGroup.All;
        details["recordCount"] = DetailBuffer.Capacity;
        lines[1] = header.ToJsonString();
        Assert.Contains("file length", Assert.Throws<InvalidDataException>(() => Read(lines)).Message);
    }

    [Fact]
    public void ReaderRejectsInvalidOwnerLabelsAndGenerations()
    {
        var lines = File.ReadAllLines(this.Write(Capture([Parent()])));
        var owner = JsonNode.Parse(lines[2])!;
        owner["generation"] = 0;
        lines[2] = owner.ToJsonString();
        Assert.Throws<InvalidDataException>(() => Read(lines));
        owner["generation"] = 1;
        owner["label"] = new string('x', 97);
        lines[2] = owner.ToJsonString();
        Assert.Throws<InvalidDataException>(() => Read(lines));
    }

    [Fact]
    public void ImportProjectsUnorderedSecondaryAndQueueLinksOnceForComparison()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var finalize = Child() with { Phase = DetailPhase.UiFinalize, Result = DetailResult.Completed };
        var viewport = finalize with { Id = 3, Phase = DetailPhase.SecondaryViewport, StartTick = 1240, EndTick = 1280 };
        var submission = finalize with { Id = 4, Phase = DetailPhase.EnqueueAfter, StartTick = 1300, EndTick = 1310 };
        var work = finalize with
        {
            Id = 5, ParentId = 0, RootId = 5, Phase = DetailPhase.ExecuteAfter, Link = 4,
            ThreadId = 8, EndThreadId = 8, StartTick = 1350, EndTick = 1360,
        };
        var original = Capture([work, viewport, finalize, submission, Parent()]);
        var imported = FrameTimingCaptureFile.Read(this.Write(original), cancellationToken).Capture;
        var view = Assert.IsType<FrameTimingDetailProjection>(imported.DetailView);
        Assert.Same(view, FrameTimingCaptureComparison.Analyze(imported, null, cancellationToken).Metadata.Details);
        Assert.Equal(0, view.MissingLinks);
        Assert.Equal(40d, Assert.Single(view.Distributions, row => row.Measurement == DetailMeasurement.SecondaryAge).Statistics.Max);
        Assert.Equal(50d, Assert.Single(view.Distributions, row => row.Measurement == DetailMeasurement.QueueDelay).Statistics.Max);
    }

    [Fact]
    public void CrossThreadSubmissionCanBeMissingButCannotBelongToTheWrongQueue()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var submission = Parent() with { Phase = DetailPhase.EnqueueAfter, StartTick = 1050, EndTick = 1051, EndThreadId = 5,
                                          Result = DetailResult.Completed };
        var work = Child() with { Phase = DetailPhase.ExecuteAfter, ThreadId = 8, EndThreadId = 8, ParentId = 0, RootId = 2, Link = 1 };
        var path = this.Write(Capture([work, submission]));
        Assert.Equal(work, FrameTimingCaptureFile.Read(path, cancellationToken).Capture.Details!.Records[0]);
        path = this.Write(Capture([work]));
        Assert.Equal(work, Assert.Single(FrameTimingCaptureFile.Read(path, cancellationToken).Capture.Details!.Records));
        path = this.Write(Capture([work, submission with { Phase = DetailPhase.EnqueueBefore }]));
        Assert.Contains("linked submission", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path, cancellationToken)).Message);
    }

    [Fact]
    public void ReaderRejectsInvalidEntriesReturnsAndRelationships()
    {
        var child = Child();
        DetailRecord[] invalid =
        [
            child with { Id = 1, ParentId = 0 },
            child with { ParentId = child.Id },
            child with { RootId = 2 },
            child with { ThreadId = 9 },
            child with { StartTick = 850 },
            child with { StartTick = 2000 },
            child with { Owner = 3 },
            child with { Owner = -4 },
            child with { Phase = (DetailPhase)255 },
            child with { Source = (FrameTimingSource)255 },
            child with { Pass = (DetailPass)255 },
            child with { Result = (DetailResult)255 },
            child with { EndTick = 0 },
            child with { EndThreadId = 0 },
            child with { Result = DetailResult.Unknown },
            child with { EndTick = 1000 },
            child with { EndTick = 2000 },
            child with { StartTick = 920, EndTick = 935 },
        ];
        foreach (var row in invalid)
        {
            var path = this.Write(Capture([Parent(), row]));
            Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken));
        }
    }

    public void Dispose() => this.directory.Delete(recursive: true);

    private static DetailRecord Parent() =>
        new(1, 0, 1, 900, 0, 0, 0, 5, 0, 0, -1, -1, 0, 0, 0,
            DetailPhase.Step, FrameTimingSource.KernelPresent, DetailPass.Unknown, DetailResult.Unknown);

    private static DetailRecord Child() =>
        new(2, 1, 1, 1100, 1200, 0, 0, 5, 5, uint.MaxValue, 17, 3, 1, 4, 8,
            DetailPhase.CustomCallback, FrameTimingSource.KernelPresent, DetailPass.CaptureSegmented, DetailResult.Failed);

    private static FrameTimingFrozenCapture Capture(ImmutableArray<DetailRecord> records)
    {
        var options = new FrameTimingCaptureOptions(
            TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1),
            new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("test", string.Empty, false))
        {
            Details = DetailGroup.All,
        };
        var summary = FrameTimingCaptureSummary.Create(2, 1000, 2000, 1000, 32, 0, 0, true, []);
        return new(options, FrameTimingCaptureStopReason.Deadline, summary, 800, [], true)
        {
            Details = new(options.Details, records, [new("Sample ☃", 1), new("Sample ☃", 2)], 3, 4, 5, 1050, 6),
        };
    }

    private static FrameTimingCaptureDocument Read(string[] lines)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\r\n", lines)));
        return FrameTimingCaptureFile.ReadFromStream(stream, TestContext.Current.CancellationToken);
    }

    private string Write(FrameTimingFrozenCapture capture)
    {
        var path = Path.Combine(this.directory.FullName, $"{Guid.NewGuid():N}.frametime");
        FrameTimingCaptureFile.Write(path, capture);
        return path;
    }
}
