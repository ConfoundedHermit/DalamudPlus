using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Test.Interface;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingSanitizedDetailTests : IDisposable
{
    private const int RowBytes = 93;
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("capture-雪-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalCallbackOwnersNeverEnterSanitizedFilesOrRemapping(bool gpu)
    {
        var original = WithOptionalGpu(gpu);
        var local = original with
        {
            SlowCallbacks = new(
                [new(7, 0, 7, 0, 1000, 1900, new("LocalOnly", 777), 0, CallbackPhase.OpenConfig, DetailResult.Completed)],
                1, 2, 3),
        };
        var path = this.WriteBothWays(local);
        var reference = this.PathFor("without-callbacks");
        FrameTimingCaptureFile.Write(reference, original, sanitize: true);
        Assert.Equal(File.ReadAllBytes(reference), File.ReadAllBytes(path));
        var imported = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
        Assert.Null(imported.SlowCallbacks);
        Assert.Equal(gpu ? 8 : 7, imported.CollectorVersion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EarlierCollectorsKeepOriginalVersionAndContributorLayoutThroughConversion(bool gpu)
    {
        var version = gpu ? 6 : 5;
        var original = WithOptionalGpu(gpu) with { CollectorVersion = version };
        var path = this.WriteBothWays(original);
        var token = TestContext.Current.CancellationToken;
        var document = FrameTimingCaptureFile.Read(path, token);
        Assert.Equal(version, document.CollectorVersion);
        Assert.Equal(version, FrameTimingCaptureFile.VersionFor(document.Capture));
        Assert.Null(document.Capture.Summary.Routes);
        Assert.True(document.IsSanitized);
        Assert.False(document.CanSanitize);

        var lines = File.ReadAllLines(path);
        Assert.DoesNotContain("\"routes\"", lines[1]);
        Assert.DoesNotContain("\"route\"", lines[1]);
        Assert.DoesNotContain(lines, line => line.Contains("\"role\"", StringComparison.Ordinal));
        var block = Convert.FromBase64String(lines[4][1..^1]);
        Assert.Equal(92 * document.Capture.Details!.Records.Length, block.Length);
        Assert.Equal(30, block[88]); // CustomCallback
        Assert.Equal(3, block[90]); // CaptureWhole
        Assert.Equal(18, block[(3 * 92) + 88]); // MainReplay

        block[89] = (byte)FrameTimingSource.GameOverlay;
        lines[4] = JsonSerializer.Serialize(block);
        File.WriteAllLines(path, lines);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path, token));
    }

    [Theory]
    [InlineData(nameof(DetailPhase.MainReplay), nameof(FrameTimingRole.Correlation))]
    [InlineData(nameof(DetailPhase.MainRender), nameof(FrameTimingRole.Observation))]
    public void RendererContributorsCannotBelongToNonDrawingListeners(string phase, string role)
    {
        var renderer = Row(340, Enum.Parse<DetailPhase>(phase)) with
        {
            Source = FrameTimingSource.ReShadePresent, Role = FrameTimingRole.Draw,
            Link = phase == nameof(DetailPhase.MainReplay) ? 991 : 0,
        };
        var capture = Capture(DetailGroup.Core, [renderer], [], records:
        [
            new(991, 1100, 1100, renderer.ThreadId, renderer.Source, FrameTimingSpan.CaptureReplayEntry,
                FrameTimingRecordKind.Point, ReplayParentId: 700),
        ]);
        var path = this.PathFor("renderer");
        var token = TestContext.Current.CancellationToken;
        FrameTimingCaptureFile.Write(path, capture);
        var (_, digest) = FrameTimingCaptureFile.ReadForInspection(path, token);
        var lines = File.ReadAllLines(path);
        var block = Convert.FromBase64String(lines[^1][1..^1]);
        Assert.Equal(RowBytes, block.Length);
        block[^1] = (byte)Enum.Parse<FrameTimingRole>(role);
        lines[^1] = JsonSerializer.Serialize(block);
        File.WriteAllLines(path, lines);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.ReadForInspection(path, token));
        Assert.Throws<FrameTimingSourceChangedException>(() =>
            FrameTimingCaptureFile.ConvertToSanitized(path, digest, this.PathFor("converted"), token));
        var invalid = capture with { Details = capture.Details! with { Records = [renderer with { Role = Enum.Parse<FrameTimingRole>(role) }] } };
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(this.PathFor("shared"), invalid, sanitize: true));
    }

    [Theory]
    [InlineData("role", false)]
    [InlineData("thread", false)]
    [InlineData("start", false)]
    [InlineData("end", false)]
    [InlineData("framework", false)]
    [InlineData("framework", true)]
    [InlineData("kernel", false)]
    [InlineData("kernel", true)]
    [InlineData("replay", false)]
    [InlineData("replay", true)]
    [InlineData("frameworkSource", false)]
    [InlineData("frameworkSource", true)]
    [InlineData("kernelSource", false)]
    [InlineData("kernelSource", true)]
    public void ContributorOnlyParentMustBeAbleToEncloseTheRendererEntry(string conflict, bool gpu)
    {
        var parent = Row(310, DetailPhase.OverlayCallback) with
        {
            StartTick = 900, EndTick = 0, EndThreadId = 0, Result = DetailResult.Unknown, Link = 700,
            Source = FrameTimingSource.ReShadePresent, Role = FrameTimingRole.Draw,
        };
        parent = conflict switch
        {
            "role" => parent with { Role = FrameTimingRole.Correlation },
            "thread" => parent with { ThreadId = parent.ThreadId + 1 },
            "start" => parent with { StartTick = 1500 },
            "end" => parent with { EndTick = 1400, EndThreadId = parent.ThreadId, Result = DetailResult.Completed },
            "framework" => parent with { Phase = DetailPhase.FrameworkUpdate, Source = FrameTimingSource.FrameworkUpdate, Role = default },
            "kernel" => parent with { Phase = DetailPhase.KernelPresent, Source = FrameTimingSource.KernelPresent, Role = default },
            "replay" => parent with { Phase = DetailPhase.MainReplay },
            "frameworkSource" => parent with { Source = FrameTimingSource.FrameworkUpdate, Role = default },
            "kernelSource" => parent with { Source = FrameTimingSource.KernelPresent, Role = default },
            _ => throw new ArgumentOutOfRangeException(nameof(conflict)),
        };
        var source = conflict is "frameworkSource" or "kernelSource" ? FrameTimingSource.None : FrameTimingSource.ReShadePresent;
        var capture = Capture(gpu ? FrameTimingGpu.RequiredGroups : DetailGroup.Core, [parent], [], gpu ? [] : default, records:
        [
            new(991, 1450, 1450, 710, source, FrameTimingSpan.CaptureReplayEntry,
                FrameTimingRecordKind.Point, ReplayParentId: 700),
        ]);
        var path = this.PathFor("bad-parent");
        FrameTimingCaptureFile.Write(path, capture);
        var token = TestContext.Current.CancellationToken;
        Assert.Contains("parent contributor", Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.ReadForInspection(path, token)).Message);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(this.PathFor("shared"), capture, sanitize: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConvertedRoutesRetainRolesAndShiftChangesAndUncertaintyWithTheCapture(bool gpu)
    {
        var capture = WithOptionalGpu(gpu);
        var armed = new ReShadeRoute(SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Game, RouteReason.Observing,
                                     0, CallbackPolicy.Direct, ReShadeCapability.Full, true, NvPresentDetector.DetectionResult.Detected);
        var late = armed with { Route = PresentationRoute.Late, Reason = RouteReason.Ready };
        var fallback = armed with { Reason = RouteReason.Strike, Strikes = 1 };
        var routes = new FrameTimingRoutes([new(1000, late), new(1300, fallback)], 1850);
        var details = capture.Details!;
        var summary = FrameTimingCaptureSummary.Create(
            700, 1000, 2000, 1000, 32, 0, 0, true,
            [
                .. capture.Summary.Records.Select(row => row.Span == FrameTimingSpan.CaptureReplayEntry ? row with { Source = fallback.Source } : row),
                new(11, 1050, 1050, 90, FrameTimingSource.ReShadePresent, FrameTimingSpan.OverlayCallback,
                    FrameTimingRecordKind.Cadence, Role: FrameTimingRole.Correlation),
                new(12, 1100, 1100, 90, late.Source, FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence, Role: FrameTimingRole.Draw),
                new(12, 1110, 1110, 90, late.Source, FrameTimingSpan.MainDelivery, FrameTimingRecordKind.Point,
                    Target: FrameTimingTarget.Display, Role: FrameTimingRole.Draw),
            ], routes: routes);
        var original = capture with
        {
            Options = capture.Options with { Settings = capture.Options.Settings with { EffectivePresentationSource = armed.Source, Route = armed } },
            Summary = summary,
            Details = details with
            {
                Records = details.Records.Select(row => row.RootId == 310 ? row with { Source = fallback.Source, Role = FrameTimingRole.Draw } : row)
                                 .ToImmutableArray(),
            },
        };
        var path = this.WriteBothWays(original);
        var converted = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
        Assert.Equal(gpu ? 8 : 7, converted.CollectorVersion);
        Assert.Equal(armed, converted.Options.Settings.Route);
        var history = Assert.IsType<FrameTimingRoutes>(converted.Summary.Routes);
        Assert.Equal<FrameTimingRouteChange>([new(201, late), new(501, fallback)], history.Changes);
        Assert.Equal(1051, history.UncertainFromTick);
        Assert.Equal(FrameTimingRole.Draw, converted.Details!.Records[2].Role);
        Assert.Equal(fallback.Source, Assert.Single(converted.Recovery.Operations, row => row.Span == FrameTimingSpan.CaptureReplayEntry).Source);
        var correlation = Assert.Single(converted.Summary.Records, row => row.Role == FrameTimingRole.Correlation);
        Assert.Equal(FrameTimingSource.ReShadePresent, correlation.Source);
        Assert.Equal(late.Source, Assert.Single(converted.Summary.Records, row => row.Span == FrameTimingSpan.MainDelivery).Source);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FrozenAndSavedGpuExportsKeepSharedReferencesCarryInAndPollEvidence(bool plugins)
    {
        var original = GpuCapture(plugins);
        var path = this.WriteBothWays(original);
        var document = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken);
        Assert.True(document.IsSanitized);
        Assert.Equal(8, document.CollectorVersion);
        var capture = document.Capture;
        var details = Assert.IsType<FrameTimingDetails>(capture.Details);
        Assert.Equal(original.Options.Details, details.Groups);
        Assert.Equal((3L, 4L, 5, 6L, 251L), (details.Dropped, details.Evicted, details.Pending, details.Unmapped, details.RetainedFromTick));

        // Two loads with identical names appear in reverse order. Only the evicted invocation's GPU row refers to load 3.
        DetailOwner[] loads = plugins ? [new("同じ\"", 1), new("同じ\"", 2), new("Only GPU", 3)] : [];
        Assert.Equal<DetailOwner>(loads, details.Owners);
        var lines = File.ReadAllLines(path);
        Assert.Equal(loads.Length, JsonNode.Parse(lines[1])!["details"]!["ownerCount"]!.GetValue<int>());
        for (var i = 0; i < loads.Length; i++)
        {
            var owner = JsonNode.Parse(lines[4 + i])!;
            Assert.Equal(loads[i].Label, owner["label"]!.GetValue<string>());
            Assert.Equal(loads[i].Generation, owner["generation"]!.GetValue<long>());
        }

        // Contributor IDs include references to the missing root, GPU Step, GPU operation and missing parent.
        var rows = details.Records;
        Assert.Equal([5L, 4L, 6L, 7L, 9L, 10L, 11L, 12L], rows.Select(row => row.Id));
        Assert.Equal((8L, 1L), (rows[^1].ParentId, rows[^1].RootId));
        Assert.Equal((4L, 4L, 3, 3, 291L, 351L),
                     (rows[0].ParentId, rows[0].RootId, rows[0].ThreadId, rows[0].EndThreadId, rows[0].StartTick, rows[0].EndTick));
        Assert.Equal((17, 3, 4, 8, DetailResult.Failed), (rows[0].Ordinal, rows[0].Layer, rows[0].Value, rows[0].Count, rows[0].Result));
        Assert.Equal([1U, 0U, 0U, 0U, 2U, 1U, 2U, 3U], rows.Select(row => row.Target));
        Assert.Equal([plugins ? 1 : 0, 0, 0, 0, plugins ? 2 : 0, -1, -2, -3], rows.Select(row => row.Owner));
        Assert.Equal((2, 4), (rows[4].ThreadId, rows[4].EndThreadId));
        Assert.Equal((0L, 0, DetailResult.Unknown), (rows[3].EndTick, rows[3].EndThreadId, rows[3].Result));
        var replay = Assert.Single(capture.Recovery.Operations);
        Assert.Equal((2L, 3L), (rows[2].Link, rows[3].Link));
        Assert.Equal(rows[2].Link, replay.ParentOperationId);
        Assert.Equal(rows[3].Link, replay.OperationId);
        Assert.Equal(rows[3].ThreadId, replay.ThreadId);
        Assert.Equal(2L, replay.SnapshotId);
        Assert.Equal(replay.SnapshotId, rows[1].SnapshotId);
        Assert.Equal(replay.SnapshotId, rows[3].SnapshotId);
        Assert.Equal(550, replay.MillisecondsToCutoff);

        // Read the actual block and GPU JSON independently of the production importer.
        var block = Convert.FromBase64String(lines[^4][1..^1]);
        Assert.Equal(rows.Length * RowBytes, block.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            var bytes = block.AsSpan(i * RowBytes, RowBytes);
            Assert.Equal(rows[i].Id, BinaryPrimitives.ReadInt64LittleEndian(bytes));
            Assert.Equal(rows[i].Target, BinaryPrimitives.ReadUInt32LittleEndian(bytes[64..]));
            Assert.Equal(rows[i].Owner, BinaryPrimitives.ReadInt32LittleEndian(bytes[76..]));
        }

        var pending = JsonNode.Parse(lines[^3])!;
        Assert.Equal(1, pending["id"]!.GetValue<int>());
        Assert.Equal(3, pending["operationId"]!.GetValue<int>());
        Assert.Equal(2, pending["stepId"]!.GetValue<int>());
        Assert.Equal(1, pending["snapshotId"]!.GetValue<int>());
        Assert.Equal(1, pending["threadId"]!.GetValue<int>());
        Assert.Equal(plugins ? 3 : 0, pending["owner"]!.GetValue<int>());
        Assert.Equal(51, pending["issueTick"]!.GetValue<int>());
        Assert.Equal(61, pending["endTick"]!.GetValue<int>());
        Assert.Equal(new[] { 91, 291 }, pending["pollTicks"]!.Deserialize<int[]>());
        Assert.Equal(1003, pending["openPollTick"]!.GetValue<int>());
        foreach (var field in new[] { "resultTick", "start", "end", "frequency" })
            Assert.Equal(0, pending[field]!.GetValue<int>());

        var completed = JsonNode.Parse(lines[^2])!;
        Assert.Equal(0, completed["start"]!.GetValue<int>());
        Assert.Equal(20, completed["end"]!.GetValue<int>());
        Assert.Equal(20000, completed["frequency"]!.GetValue<int>());
        Assert.Equal(901, completed["resultTick"]!.GetValue<int>());
        Assert.Equal(new[] { 401, 901 }, completed["pollTicks"]!.Deserialize<int[]>());
        var gpu = Assert.IsType<FrameTimingGpu>(capture.Gpu);
        Assert.Equal(7, gpu.Dropped);
        Assert.Equal([1L, 2L, 3L], gpu.Records.Select(row => row.Id));
        Assert.Equal([1L, 2L, 2L], gpu.Records.Select(row => row.Generation));
        Assert.Equal((rows[0].Id, rows[1].Id, rows[1].SnapshotId, rows[0].ThreadId, rows[0].Owner),
                     (gpu.Records[1].OperationId, gpu.Records[1].StepId, gpu.Records[1].SnapshotId, gpu.Records[1].ThreadId, gpu.Records[1].Owner));
        Assert.Equal(1d, gpu.Records[1].Milliseconds);
        Assert.Equal((rows[3].Id, 0L, 0L), (gpu.Records[2].OperationId, gpu.Records[2].EndTick, gpu.Records[2].StepId));
        Assert.Null(gpu.Records[2].Milliseconds);
        var before = Assert.Single(original.Gpu!.Intervals);
        Assert.Equal(before with { StartTick = 201, CutoffTick = 1201, LastPollTick = 901, LastCompletionTick = 901 },
                     Assert.Single(gpu.Intervals));
        var view = Assert.IsType<FrameTimingDetailProjection>(capture.DetailView);
        Assert.False(view.Complete);
        var callback = Assert.Single(view.Distributions, row => row.Longest.Phase == DetailPhase.CustomCallback);
        Assert.Equal(rows[0], callback.Longest);
        Assert.Equal(60, callback.Statistics.Max);
        Assert.Contains(rows[3], view.Progress);
    }

    [Theory]
    [InlineData("header")]
    [InlineData("owner")]
    [InlineData("row")]
    public void InvalidMetadataOrFirstDetailStopsReadingBeforeTheRemainingBlocks(string section)
    {
        var path = this.PathFor("invalid-first-row");
        var rows = Enumerable.Range(1, 3 * 512).Select(i => Row(i, DetailPhase.PluginDraw) with { Owner = 1 }).ToImmutableArray();
        FrameTimingCaptureFile.Write(path, Capture(DetailGroup.Core, rows, [new("Example", 30)]), sanitize: true);
        var lines = File.ReadAllLines(path);
        if (section == "header")
        {
            var header = JsonNode.Parse(lines[1])!;
            header["options"]!["notes"]!["machine"] = "private";
            lines[1] = header.ToJsonString();
        }
        else if (section == "owner")
        {
            var owner = JsonNode.Parse(lines[2])!;
            owner["label"] = "private/path";
            lines[2] = owner.ToJsonString();
        }
        else
        {
            var first = Convert.FromBase64String(lines[^3][1..^1]);
            BinaryPrimitives.WriteInt64LittleEndian(first, 0);
            lines[^3] = JsonSerializer.Serialize(first);
        }

        File.WriteAllLines(path, lines);
        using var input = File.OpenRead(path);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.ReadFromStream(input, TestContext.Current.CancellationToken));
        Assert.True(input.Position < input.Length);
    }

    [Fact]
    public void SanitizedReadbackPollsRetainTheSubmissionAndElapsedTime()
    {
        var submission = Row(300, DetailPhase.ReadbackTexture) with { Result = DetailResult.Created };
        var busy = Row(350, DetailPhase.ReadbackTexture) with
        {
            Link = submission.Id, StartTick = 1200, EndTick = 1210, Result = DetailResult.Contended,
        };
        var ready = Row(400, DetailPhase.ReadbackTexture) with { Link = submission.Id, StartTick = 1300, EndTick = 1320 };
        var capture = Capture(DetailGroup.Readback, [submission, busy, ready], []);
        var frozen = FrameTimingDetailProjection.Create(capture.Details!, capture.Summary, TestContext.Current.CancellationToken);
        Assert.Equal(0, frozen.MissingLinks);
        var observed = Assert.Single(frozen.Distributions, row => row.Measurement == DetailMeasurement.ReadbackLatency);
        Assert.Equal(220, observed.Statistics.Max);
        var document = FrameTimingCaptureFile.Read(this.WriteBothWays(capture), TestContext.Current.CancellationToken);
        var rows = document.Capture.Details!.Records;
        Assert.Equal([1L, 2L, 3L], rows.Select(row => row.Id));
        Assert.Equal([0L, 1L, 1L], rows.Select(row => row.Link));
        Assert.Equal(220, rows[2].EndTick - rows[0].StartTick);
        var latency = Assert.Single(document.Capture.DetailView!.Distributions, row => row.Measurement == DetailMeasurement.ReadbackLatency);
        Assert.Equal(observed.Statistics, latency.Statistics);
        Assert.Equal(rows[2].Id, latency.Longest.Id);

        var invalid = Capture(DetailGroup.Readback, [submission with { Phase = DetailPhase.ReadbackMap }, ready], []);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(this.PathFor("invalid"), invalid, sanitize: true));
    }

    [Fact]
    public void SummaryAndContributorLinksUseSeparateMapsIncludingMissingOrigins()
    {
        var rows = ImmutableArray.Create(
            Row(830, DetailPhase.ExecuteBefore) with { Link = 400, StartTick = 1300, EndTick = 1310 },
            Row(400, DetailPhase.EnqueueBefore),
            Row(930, DetailPhase.RetirePromotion) with { Link = 500 },
            Row(940, DetailPhase.RetireAction) with { Link = 500 },
            Row(820, DetailPhase.ExecuteAfter) with { Link = 530 },
            Row(600, DetailPhase.FrameworkUpdate) with { Link = 500 },
            Row(650, DetailPhase.KernelPresent) with { Link = 100 },
            Row(750, DetailPhase.OverlayCallback) with { Link = 400 },
            Row(760, DetailPhase.MainReplay) with { Link = 990 },
            Row(980, DetailPhase.SecondaryViewport) with { Target = 77, StartTick = 1200, EndTick = 1250, ParentId = 950, RootId = 950 },
            Row(950, DetailPhase.Step) with { EndTick = 1300 },
            Row(970, DetailPhase.UiFinalize) with { ParentId = 950, RootId = 950 },
            Row(990, DetailPhase.ViewportReadback) with { Target = 77 });
        // The missing callback and the missing ExecuteAfter submission can have the same numeric ID.
        var capture = Capture(DetailGroup.All, rows, [], records:
        [
            new(991, 1450, 1450, 710, FrameTimingSource.GameOverlay, FrameTimingSpan.CaptureReplayEntry,
                FrameTimingRecordKind.Point, ReplayParentId: 530),
        ]);
        var document = FrameTimingCaptureFile.Read(this.WriteBothWays(capture), TestContext.Current.CancellationToken);
        Assert.Equal(7, document.CollectorVersion);
        var mapped = document.Capture.Details!.Records;
        Assert.Equal([9L, 1L, 10L, 11L, 8L, 4L, 5L, 6L, 7L, 14L, 12L, 13L, 15L], mapped.Select(row => row.Id));
        Assert.Equal([1L, 0L, 2L, 2L, 3L, 3L, 1L, 2L, 5L, 0L, 0L, 0L, 0L], mapped.Select(row => row.Link));
        Assert.Equal(4L, Assert.Single(document.Capture.Recovery.Operations).ParentOperationId);
        Assert.Equal((1U, 1U), (mapped[^4].Target, mapped[^1].Target));
        var view = document.Capture.DetailView!;
        Assert.Equal(3, view.MissingLinks);
        Assert.Equal(200, Assert.Single(view.Distributions, row => row.Measurement == DetailMeasurement.QueueDelay).Statistics.Max);
        Assert.Equal(50, Assert.Single(view.Distributions, row => row.Measurement == DetailMeasurement.SecondaryAge).Statistics.Max);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(4, 4000)]
    public async Task GuardAndViewportFirstUseRemainIndependentAcrossBlocksAndLoads(int tamperedRow, int changedTarget)
    {
        var owners = Enumerable.Range(1, 100).Select(i => new DetailOwner($"名前 \"{i}\"", 9000 + i)).ToImmutableArray();
        var hold = Row(9600, DetailPhase.SnapshotWriteHold) with
        {
            Target = uint.MaxValue, EndTick = 0, EndThreadId = 0, Result = DetailResult.Unknown,
        };
        var wait = hold with { Id = 9700, RootId = 9700, Phase = DetailPhase.SnapshotReadWait, ThreadId = 45, StartTick = 1150 };
        var rows = Enumerable.Range(1, 512).Select(i =>
            Row(i * 17, DetailPhase.CustomCallback) with { Owner = 100 - (i % 100), Target = i == 1 ? uint.MaxValue : 77U })
            .Append(Row(9500, DetailPhase.BackendRenderHold) with { Target = 77 })
            .Append(hold)
            .Append(wait)
            .Append(Row(9800, DetailPhase.DeviceEnter) with { Target = 77 })
            .Append(Row(9900, DetailPhase.CustomCallback) with { Target = uint.MaxValue, Owner = 99, EndTick = 1120 })
            .ToImmutableArray();
        var fixture = Capture(DetailGroup.Core, rows, owners);
        var path = this.WriteBothWays(fixture with { Details = fixture.Details! with { Pending = 0 } });
        var lines = File.ReadAllLines(path);
        Assert.Equal("名前 \"99\"", JsonNode.Parse(lines[2])!["label"]!.GetValue<string>());
        Assert.Equal("名前 \"100\"", JsonNode.Parse(lines[101])!["label"]!.GetValue<string>());
        var targets = lines[102..].SelectMany(line => Convert.FromBase64String(line[1..^1]).Chunk(RowBytes))
                                  .Select(row => BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(64))).ToArray();
        uint[] expected = [1U, .. Enumerable.Repeat(2U, 511), 1U, 2U, 2U, 1U, 1U];
        Assert.Equal(expected, targets);
        var capture = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
        var mapped = capture.Details!.Records;
        Assert.Equal(new[] { 1, 2, 100, 1 }, new[] { mapped[0].Owner, mapped[1].Owner, mapped[99].Owner, mapped[^1].Owner });
        Assert.Equal(mapped[^4].ThreadId, capture.DetailView!.PossibleHolder(mapped[^3]));

        // The final callback in the second block is absent from the bounded progress and distribution previews.
        var second = Convert.FromBase64String(lines[^1][1..^1]);
        BinaryPrimitives.WriteInt32LittleEndian(second.AsSpan((tamperedRow * RowBytes) + 64), changedTarget);
        lines[^1] = JsonSerializer.Serialize(second);
        File.WriteAllLines(path, lines);
        await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PresentEmptySectionsPreserveLossWhileDiscardingUnusedOwners(bool gpu)
    {
        var capture = Capture(DetailGroup.All, [], [new("unused/path", 711)], gpu ? [] : default);
        var result = FrameTimingCaptureFile.Read(this.WriteBothWays(capture), TestContext.Current.CancellationToken);
        Assert.Equal(gpu ? 8 : 7, result.CollectorVersion);
        var details = Assert.IsType<FrameTimingDetails>(result.Capture.Details);
        Assert.Empty(details.Records);
        Assert.Empty(details.Owners);
        Assert.Equal(4, details.Evicted);
        if (gpu)
        {
            var timing = Assert.IsType<FrameTimingGpu>(result.Capture.Gpu);
            Assert.Empty(timing.Records);
            Assert.Equal(7, timing.Dropped);
        }
        else
        {
            Assert.Null(result.Capture.Gpu);
        }
    }

    [Fact]
    public void PreviousCaptureLeadInAndEvictedOwnersDoNotFollowTheRetainedLoad()
    {
        var session = new DetailBuffer.OwnerTable();
        var clock = new TestClock { Tick = 900 };
        var first = new DetailBuffer(DetailGroup.Core, 1, 700, clock, 1, session);
        first.Begin(DetailPhase.PluginDraw, plugin: new("Previous", 101)).End();
        Assert.Single(first.Freeze(900, 1000).Owners);

        var second = new DetailBuffer(DetailGroup.Core, 2, 700, clock, 2, session);
        second.SetBounds(1000, 2000);
        second.Begin(DetailPhase.PluginDraw, plugin: new("Lead-in", 202)).End();
        clock.Tick = 1100;
        second.Begin(DetailPhase.PluginDraw, plugin: new("Evicted", 303)).End();
        clock.Tick = 1200;
        for (var i = 0; i < 2; i++)
            second.Begin(DetailPhase.PluginDraw, plugin: new("Retained", 404)).End();

        var original = second.Freeze(1000, 2000);
        Assert.Equal(4, original.Owners.Length);
        Assert.Equal(1, original.Evicted);
        var path = this.WriteBothWays(Capture(DetailGroup.Core, [], []) with { Details = original });
        var result = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture.Details!;
        Assert.Equal(new DetailOwner("Retained", 1), Assert.Single(result.Owners));
        Assert.Equal([1, 1], result.Records.Select(row => row.Owner));
        Assert.Equal(1, result.Evicted);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("unsafe\nname")]
    [InlineData("D:\\private\\plugin.dll")]
    [InlineData("  c:private")]
    [InlineData("/private/plugin.dll")]
    public async Task InvalidReferencedNamesAreRejectedByExportConversionAndReader(string label)
    {
        var original = Capture(DetailGroup.Core, [Row(40, DetailPhase.PluginDraw) with { Owner = 1 }], [new(label, 751)]);
        var source = this.PathFor("source");
        var destination = this.PathFor("shared");
        var token = TestContext.Current.CancellationToken;
        FrameTimingCaptureFile.Write(source, original);
        var (document, digest) = FrameTimingCaptureFile.ReadForInspection(source, token);
        Assert.Equal(label, Assert.Single(document.Capture.Details!.Owners).Label);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(destination, original, sanitize: true));
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.ConvertToSanitized(source, digest, destination, token));
        Assert.False(File.Exists(destination));
        Assert.Empty(this.directory.GetFiles("*.tmp"));

        FrameTimingCaptureFile.Write(destination, GpuCapture(true), sanitize: true);
        var lines = File.ReadAllLines(destination);
        var owner = JsonNode.Parse(lines[6])!;
        owner["label"] = label;
        lines[6] = owner.ToJsonString();
        File.WriteAllLines(destination, lines);
        await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(destination);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("unusedOwner")]
    [InlineData("ownerOrder")]
    [InlineData("targetOrder")]
    [InlineData("targetGap")]
    [InlineData("unexpectedTarget")]
    [InlineData("unexpectedLink")]
    [InlineData("completionThread")]
    [InlineData("evictedParent")]
    [InlineData("invalidBlock")]
    [InlineData("missingSection")]
    [InlineData("gpuGroups")]
    [InlineData("gpuGeneration")]
    [InlineData("gpuSubmission")]
    [InlineData("gpuOperation")]
    [InlineData("gpuStep")]
    [InlineData("gpuStart")]
    [InlineData("gpuPoll")]
    public async Task HiddenFieldsAreValidatedBeforePublishingAnyPreview(string change)
    {
        var path = this.PathFor("private-input");
        FrameTimingCaptureFile.Write(path, GpuCapture(true), sanitize: true);
        var lines = File.ReadAllLines(path);
        switch (change)
        {
            case "generation": Change(5, "generation", 9000); break;
            case "unusedOwner": Change(lines.Length - 3, "owner", 0); break;
            case "ownerOrder": ChangeBlock(1, 76, 3); break;
            case "targetOrder": ChangeBlock(0, 64, 2); break;
            case "targetGap": ChangeBlock(7, 64, uint.MaxValue); break;
            case "unexpectedTarget": ChangeBlock(1, 64, 1); break;
            case "unexpectedLink": ChangeBlock(1, 48, 1); break;
            case "completionThread": ChangeBlock(4, 60, 5); break;
            case "evictedParent": ChangeBlock(7, 8, 7); break;
            case "invalidBlock": lines[^4] = lines[^4][..^4]; break;
            case "missingSection": Change(1, "gpu", null); break;
            case "gpuGroups":
                var header = JsonNode.Parse(lines[1])!;
                header["details"]!["groups"] = (int)DetailGroup.Core;
                lines[1] = header.ToJsonString();
                break;
            case "gpuGeneration": Change(lines.Length - 3, "generation", 3); break;
            case "gpuSubmission": Change(lines.Length - 1, "id", 6); break;
            case "gpuOperation": Change(lines.Length - 2, "operationId", 4); break;
            case "gpuStep": Change(lines.Length - 2, "stepId", 5); break;
            case "gpuStart": Change(lines.Length - 2, "start", 10); break;
            case "gpuPoll": Change(lines.Length - 3, "openPollTick", 1201); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }

        File.WriteAllLines(path, lines);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken));
        await FrameTimingMonitorComparisonTests.AssertRejectedInAllPositionsAsync(path);

        void Change(int index, string field, JsonNode? value)
        {
            var node = JsonNode.Parse(lines[index])!;
            node[field] = value;
            lines[index] = node.ToJsonString();
        }

        void ChangeBlock(int row, int offset, uint value)
        {
            var bytes = Convert.FromBase64String(lines[^4][1..^1]);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan((row * RowBytes) + offset), value);
            lines[^4] = JsonSerializer.Serialize(bytes);
        }
    }

    [Fact]
    public void InvalidRetainedGpuEdgeCannotPublishOrLeaveAnIntermediateFile()
    {
        var fixture = GpuCapture(true);
        var records = fixture.Gpu!.Records;
        var bad = fixture with { Gpu = fixture.Gpu! with { Records = records.SetItem(1, records[1] with { StepId = 170 }) } };
        var path = this.PathFor("retry");
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(path, bad, sanitize: true));
        Assert.Empty(this.directory.EnumerateFileSystemInfos());
        FrameTimingCaptureFile.Write(path, fixture, sanitize: true);
        Assert.True(FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).IsSanitized);
    }

    public void Dispose() => this.directory.Delete(recursive: true);

    private static DetailRecord Row(long id, DetailPhase phase) =>
        new(id, 0, id, 1100, 1150, 0, 0, 710, 710, 0, -1, -1, 0, 0, 0,
            phase, FrameTimingSource.None, DetailPass.Unknown, DetailResult.Completed);

    private static FrameTimingFrozenCapture GpuCapture(bool plugins)
    {
        var step = Row(130, DetailPhase.Step) with { StartTick = 1020, EndTick = 1300, SnapshotId = 9001 };
        var callback = Row(170, DetailPhase.CustomCallback) with
        {
            ParentId = 130, RootId = 130, StartTick = 1090, Owner = plugins ? 4 : 0, Target = uint.MaxValue,
            Ordinal = 17, Layer = 3, Value = 4, Count = 8, Pass = DetailPass.CaptureWhole, Result = DetailResult.Failed,
        };
        var overlay = Row(310, DetailPhase.OverlayCallback) with
        {
            ThreadId = 90, StartTick = 1400, EndTick = 0, EndThreadId = 0, Result = DetailResult.Unknown, Link = 700,
        };
        var replay = overlay with { Phase = DetailPhase.MainReplay, Id = 340, ParentId = 310, StartTick = 1450, Link = 991, SnapshotId = 9001 };
        var blur = Row(390, DetailPhase.Blur) with
        {
            ParentId = 340, RootId = 310, ThreadId = 90, EndThreadId = 900, StartTick = 1470, EndTick = 1490,
            SnapshotId = 9001, Target = 29, Owner = plugins ? 2 : 0,
        };
        ImmutableArray<DetailOwner> owners = plugins
            ? [new("Evicted", 1001), new("同じ\"", 2002), new("Only GPU", 3003), new("同じ\"", 4004)] : [];
        return Capture(
            plugins ? DetailGroup.All : FrameTimingGpu.RequiredGroups,
            [
                callback, step, overlay, replay, blur,
                Row(410, DetailPhase.ViewportCopy) with { Target = uint.MaxValue, Owner = -1 },
                Row(420, DetailPhase.UploadGeometry) with { Target = 29, Owner = -2 },
                Row(490, DetailPhase.ViewportReadback) with { Target = 5001, Owner = -3, RootId = 80, ParentId = 380 },
            ],
            owners,
            [
                new(810, 70, 101, 90, 3333, 33, plugins ? 3 : 0, DetailPhase.ViewportCopy, DetailPass.Unknown,
                    850, 860, [890, 1090], 0, FrameTimingGpuStatus.Pending, 0, 0, 0) { OpenPollTick = 1802 },
                new(940, 900, 170, 130, 9001, 710, callback.Owner, callback.Phase, callback.Pass,
                    1100, 1110, [1200, 1700], 1700, FrameTimingGpuStatus.Completed, ulong.MaxValue - 20, ulong.MaxValue, 20000),
                new(960, 900, 340, 0, 9001, 90, 0, replay.Phase, DetailPass.Direct,
                    1460, 0, [], 0, FrameTimingGpuStatus.Partial, 0, 0, 0),
            ],
            [
                new(51, 1200, 1200, 710, FrameTimingSource.KernelPresent, FrameTimingSpan.Step, FrameTimingRecordKind.Publication,
                    FrameTimingOutcome.Completed, SnapshotId: 9001),
                new(991, 1450, 1450, 90, FrameTimingSource.None, FrameTimingSpan.CaptureReplayEntry, FrameTimingRecordKind.Point,
                    SnapshotId: 9001, SnapshotAgeTicks: 400, ReplayParentId: 700),
            ]);
    }

    private static FrameTimingFrozenCapture WithOptionalGpu(bool gpu)
    {
        var capture = GpuCapture(plugins: false);
        return gpu ? capture : capture with { Options = capture.Options with { GpuTiming = false }, Gpu = null };
    }

    private static FrameTimingFrozenCapture Capture(
        DetailGroup groups, ImmutableArray<DetailRecord> rows, ImmutableArray<DetailOwner> owners,
        ImmutableArray<FrameTimingGpuRecord> gpu = default, FrameTimingRecord[]? records = null)
    {
        var options = new FrameTimingCaptureOptions(
            TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1),
            new(60, FrameTimingSource.DxgiPresent, false, false, "build", null, null), new("work", "machine", true))
        {
            Details = groups,
            GpuTiming = !gpu.IsDefault,
        };
        var summary = FrameTimingCaptureSummary.Create(700, 1000, 2000, 1000, 32, 0, 0, true, records ?? []);
        return new(options, FrameTimingCaptureStopReason.Deadline, summary, 800, [], true)
        {
            Details = new(groups, rows, owners, 3, 4, 5, 1050, 6),
            Gpu = gpu.IsDefault ? null : new(700, 1000, 2000, 1000, 7, gpu),
        };
    }

    private string WriteBothWays(FrameTimingFrozenCapture original)
    {
        var source = this.PathFor("source");
        var frozen = this.PathFor("frozen");
        var converted = this.PathFor("converted");
        var token = TestContext.Current.CancellationToken;
        FrameTimingCaptureFile.Write(source, original);
        var before = File.ReadAllBytes(source);
        var (document, digest) = FrameTimingCaptureFile.ReadForInspection(source, token);
        Assert.False(document.IsSanitized);
        Assert.Equal<DetailOwner>(original.Details!.Owners, document.Capture.Details!.Owners);
        FrameTimingCaptureFile.Write(frozen, original, sanitize: true);
        FrameTimingCaptureFile.ConvertToSanitized(source, digest, converted, token);
        Assert.Equal(before, File.ReadAllBytes(source));
        Assert.Equal(File.ReadAllBytes(frozen), File.ReadAllBytes(converted));
        Assert.Equal<DetailRecord>(document.Capture.Details.Records, original.Details.Records);
        return frozen;
    }

    private string PathFor(string name) => Path.Combine(this.directory.FullName, name + ".frametime");

    private sealed class TestClock : TimeProvider
    {
        internal long Tick { get; set; }

        public override long GetTimestamp() => this.Tick;
    }
}
