using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingGpuFileTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("dalamud-timing-gpu-");

    [Fact]
    public void DelayedResultsAndCarryInSurviveInspectAndCompareWithoutChangingCpuCoverage()
    {
        var completed = Completed();
        var pending = completed with
        {
            Id = 1, OperationId = 40, StepId = 0, SnapshotId = 8, ThreadId = 2,
            Phase = DetailPhase.MainReplay, Pass = DetailPass.Direct,
            IssueTick = 850, EndTick = 855, PollTicks = [900, 1200, 1900], ResultTick = 0,
            Status = FrameTimingGpuStatus.Pending, Start = 0, End = 0, Frequency = 0,
        };
        var original = Capture([pending, completed]);
        var path = this.Write(original);
        var cancellation = TestContext.Current.CancellationToken;
        var document = FrameTimingCaptureFile.Read(path, cancellation);
        Assert.Equal(8, document.CollectorVersion);
        Assert.False(document.HasReducedCollectorValidation);
        Assert.Equal(original.Options, document.Capture.Options);
        Assert.True(document.Capture.Summary.CoverageComplete);
        var gpu = Assert.IsType<FrameTimingGpu>(document.Capture.Gpu);
        var expectedGpu = original.Gpu!;
        Assert.Equal(expectedGpu.SessionId, gpu.SessionId);
        Assert.Equal(expectedGpu.ClockFrequency, gpu.ClockFrequency);
        Assert.Equal(expectedGpu.Dropped, gpu.Dropped);
        Assert.Equal(expectedGpu.StartTick, gpu.StartTick);
        Assert.Equal(expectedGpu.CutoffTick, gpu.CutoffTick);
        Assert.Equal<FrameTimingGpuInterval>(expectedGpu.Intervals, gpu.Intervals);
        Assert.Equal(2, gpu.Records.Length);
        for (var i = 0; i < gpu.Records.Length; i++)
        {
            var expected = expectedGpu.Records[i];
            var actual = gpu.Records[i];
            Assert.Equal<long>(expected.PollTicks, actual.PollTicks);
            Assert.Equal(expected, actual with { PollTicks = expected.PollTicks });
        }

        var frozen = FrameTimingCaptureComparison.Analyze(original, null, cancellation);
        var saved = FrameTimingCaptureComparison.Read(path, cancellation);
        Assert.Equal(frozen.Metadata.CollectorVersion, saved.Metadata.CollectorVersion);
        Assert.Equal(gpu.Records[0].LastPollTick, saved.Metadata.Gpu!.Records[0].LastPollTick);
        Assert.Same(original.Gpu, frozen.Metadata.Gpu);
        var cpu = original with { Options = original.Options with { GpuTiming = false }, Gpu = null };
        var baseline = FrameTimingCaptureComparison.Read(this.Write(cpu), cancellation);
        Assert.Equal(7, baseline.Metadata.CollectorVersion);
        Assert.Null(baseline.Metadata.Gpu);
        var result = FrameTimingCaptureComparison.Compare(baseline, saved);
        Assert.Contains(FrameTimingComparisonLimit.GpuTimingDiffers, result.Limits);
        Assert.Contains(FrameTimingComparisonLimit.IncompleteGpuCoverage, result.Limits);
        Assert.DoesNotContain(FrameTimingComparisonLimit.IncompleteCoverage, result.Limits);
    }

    [Fact]
    public void BoundedPollHistoryFitsAlongsideMaximumCpuSections()
    {
        var row = Completed() with
        {
            Id = long.MaxValue, Generation = long.MaxValue, OperationId = long.MaxValue,
            StepId = long.MaxValue, SnapshotId = long.MaxValue, ThreadId = int.MaxValue,
            Owner = DetailBuffer.MaxOwners, Phase = DetailPhase.CustomCallback, Pass = DetailPass.CompositeSegmented,
            IssueTick = long.MaxValue, EndTick = long.MaxValue, PollTicks = Enumerable.Repeat(long.MaxValue, FrameTimingGpu.MaxPolls).ToImmutableArray(),
            ResultTick = long.MaxValue, Start = ulong.MaxValue - 1, End = ulong.MaxValue, Frequency = ulong.MaxValue,
        };
        var line = File.ReadAllLines(this.WriteUncheckedRows([row]))[^1];
        var maximumBytes = (Encoding.UTF8.GetByteCount(line) + 2L) * FrameTimingGpu.Capacity;
        Assert.InRange(maximumBytes, 1, 28L * 1024 * 1024);
        Assert.True(((403L + 79 + 2) * 1024 * 1024) + maximumBytes <= FrameTimingCaptureFile.MaximumFileBytes);
    }

    [Fact]
    public void ReaderRejectsMislabelledMissingTruncatedOrUnboundedGpuSections()
    {
        var lines = File.ReadAllLines(this.Write(Capture([Completed()])));
        Assert.Throws<InvalidDataException>(() => Read(lines[..^1]));
        Assert.Throws<InvalidDataException>(() => Read([.. lines, lines[^1]]));
        var header = JsonNode.Parse(lines[1])!;
        header["collectorVersion"] = 7;
        Assert.Throws<InvalidDataException>(() => ReadWithHeader(header));
        header["collectorVersion"] = 8;
        header["gpu"] = null;
        Assert.Throws<InvalidDataException>(() => ReadWithHeader(header));
        header = JsonNode.Parse(lines[1])!;
        header["details"]!["groups"] = (int)DetailGroup.Renderer;
        Assert.Throws<InvalidDataException>(() => ReadWithHeader(header));
        header = JsonNode.Parse(lines[1])!;
        header["gpu"]!["recordCount"] = FrameTimingGpu.Capacity + 1;
        Assert.Throws<InvalidDataException>(() => ReadWithHeader(header));
        header["gpu"]!["recordCount"] = 1;
        header["gpu"]!["dropped"] = -1;
        Assert.Throws<InvalidDataException>(() => ReadWithHeader(header));

        void ReadWithHeader(JsonNode data) => Read([lines[0], data.ToJsonString(), .. lines[2..]]);
    }

    [Fact]
    public void ReaderRequiresDeclaredPassAndStatusNamesAndCompleteRows()
    {
        var lines = File.ReadAllLines(this.Write(Capture([Completed()])));
        var last = JsonNode.Parse(lines[^1])!;
        last["pass"] = "Ghost";
        Assert.Throws<InvalidDataException>(() => Read([.. lines[..^1], last.ToJsonString()]));
        last["pass"] = "CaptureWhole";
        last["status"] = 2;
        Assert.Throws<InvalidDataException>(() => Read([.. lines[..^1], last.ToJsonString()]));
        last["status"] = "Completed";
        last.AsObject().Remove("owner");
        Assert.Throws<InvalidDataException>(() => Read([.. lines[..^1], last.ToJsonString()]));
    }

    [Fact]
    public void ReaderRejectsStaleLinksInvalidDurationsAndImpossibleProgress()
    {
        var row = Completed();
        FrameTimingGpuRecord[] invalid =
        [
            row with { Generation = 0 },
            row with { Owner = 1 },
            row with { OperationId = 1 },
            row with { StepId = 2 },
            row with { ThreadId = 7 },
            row with { SnapshotId = 14 },
            row with { Pass = DetailPass.Secondary },
            row with { Phase = DetailPhase.FrameworkUpdate },
            row with { IssueTick = 799 },
            row with { IssueTick = 1050 },
            row with { EndTick = 1099 },
            row with { EndTick = 0 },
            row with { PollTicks = [] },
            row with { OpenPollTick = 1850 },
            row with { PollTicks = [1100, 1800] },
            row with { PollTicks = [1600, 1500, 1800] },
            row with { PollTicks = [2000], ResultTick = 2000 },
            row with { PollTicks = Enumerable.Repeat(1800L, FrameTimingGpu.MaxPolls + 1).ToImmutableArray() },
            row with { ResultTick = 1799 },
            row with { ResultTick = 1801 },
            row with { Frequency = 0 },
            row with { End = row.Start },
            row with { End = row.Start - 1 },
            row with { Status = FrameTimingGpuStatus.Disjoint },
            row with { Status = FrameTimingGpuStatus.Pending, Start = 0, End = 0, Frequency = 0 },
            row with { Status = FrameTimingGpuStatus.Partial, Start = 0, End = 0, Frequency = 0, ResultTick = 0 },
        ];
        foreach (var bad in invalid)
        {
            var path = this.WriteUncheckedRows([bad]);
            Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken));
        }

        var duplicate = this.WriteUncheckedRows([row, row]);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(duplicate, TestContext.Current.CancellationToken));
        var reversed = this.WriteUncheckedRows([row, row with { Id = 1 }]);
        Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Read(reversed, TestContext.Current.CancellationToken));
    }

    public void Dispose() => this.directory.Delete(recursive: true);

    private static FrameTimingGpuRecord Completed() =>
        new(2, 3, 2, 1, 9, 5, 0, DetailPhase.CustomCallback, DetailPass.CaptureWhole, 1100, 1110, [1500, 1800], 1800,
            FrameTimingGpuStatus.Completed, 230, 250, 20000);

    private static FrameTimingFrozenCapture Capture(ImmutableArray<FrameTimingGpuRecord> records)
    {
        var options = new FrameTimingCaptureOptions(
            TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1),
            new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("test", string.Empty, false))
        {
            Details = FrameTimingGpu.RequiredGroups,
            GpuTiming = true,
        };
        var summary = FrameTimingCaptureSummary.Create(2, 1000, 2000, 1000, 32, 0, 0, true, []);
        var step = new DetailRecord(1, 0, 1, 1000, 1300, 9, 0, 5, 5, 0, -1, -1, 0, 0, 0,
                                    DetailPhase.Step, FrameTimingSource.KernelPresent, DetailPass.Unknown, DetailResult.Completed);
        var callback = step with
        {
            Id = 2, ParentId = 1, StartTick = 1090, EndTick = 1120, SnapshotId = 0,
            Phase = DetailPhase.CustomCallback, Pass = DetailPass.CaptureWhole,
        };
        return new(options, FrameTimingCaptureStopReason.Deadline, summary, 800, [], true)
        {
            Details = new(options.Details, [step, callback], [], 0, 0, 0, 1000, 0),
            Gpu = new(2, 1000, 2000, 1000, 3, records),
        };
    }

    private static void Read(string[] lines)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\r\n", lines)));
        FrameTimingCaptureFile.ReadFromStream(stream, TestContext.Current.CancellationToken);
    }

    // Supply malformed file rows without running interval analysis on out-of-range ticks.
    private string WriteUncheckedRows(ImmutableArray<FrameTimingGpuRecord> records)
    {
        var capture = Capture([]);
        return this.Write(capture with { Gpu = capture.Gpu! with { Records = records } });
    }

    private string Write(FrameTimingFrozenCapture capture)
    {
        var path = Path.Combine(this.directory.FullName, $"{Guid.NewGuid():N}.frametime");
        FrameTimingCaptureFile.Write(path, capture);
        return path;
    }
}
