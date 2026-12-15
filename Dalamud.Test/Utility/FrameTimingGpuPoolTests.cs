using System;
using System.Linq;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingGpuPoolTests : IDisposable
{
    private readonly Clock clock = new();
    private readonly Queries queries = new();
    private readonly FrameTimingGpuPool pool;
    private readonly DetailBuffer details;

    public FrameTimingGpuPoolTests()
    {
        this.pool = new(this.queries, sampleStride: 1);
        this.details = new(FrameTimingGpu.RequiredGroups, 1, 42, this.clock, 64, gpuTiming: true);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void DefaultSamplingRotatesCallbacksInOneLayerAcrossReplays(int callbackCount)
    {
        using var sampler = new FrameTimingGpuPool(this.queries);
        this.queries.Read = _ => FrameTimingGpuStatus.Completed;

        // Four rotations of seven ranges at eight polls each, with a Step and a replay per frame.
        for (var frame = 0; frame < 4 * 7 * 8 / 2; frame++)
        {
            sampler.Poll();
            for (var i = 0; i < callbackCount; i++)
            {
                using var callback = this.details.Begin(DetailPhase.CustomCallback, DetailPass.CaptureWhole, ordinal: i, layer: 0);
                var before = this.queries.Issued;
                using (sampler.Begin(DetailPhase.CustomCallback, DetailPass.CaptureWhole, callback))
                {
                    if (this.queries.Issued > before)
                        Assert.Equal(before % callbackCount, i);
                }

                callback.End();
            }

            sampler.Poll();
        }

        // The initial unrestricted sample is followed by one per callback turn.
        Assert.Equal(5, this.queries.Issued);
        Assert.Equal(this.queries.Issued, this.queries.Ends);
    }

    [Fact]
    public void OutOfOrderReturnsRetainIssuingOperationsPastLaterPublicationAndCpuEviction()
    {
        using var step = this.details.Begin(DetailPhase.Step);
        var original = new FrameTimingSnapshot(42, 27, 950);
        this.Issue(1000, default, DetailPhase.LayerDraw);
        step.Publish(original);
        step.End();
        this.Issue(1100, original);
        this.Issue(1200, original);
        this.queries.Read = slot => slot == 1 ? FrameTimingGpuStatus.Completed : FrameTimingGpuStatus.Pending;
        this.Poll(1300);
        this.Issue(1400, new(42, 28, 1350));
        this.queries.Read = _ => FrameTimingGpuStatus.Completed;
        this.Poll(1500);
        this.Poll(1600);
        for (var i = 0; i < 100; i++)
        {
            using var other = this.details.Begin(DetailPhase.MainReplay);
            other.End();
        }

        var gpu = this.Freeze(2000);
        Assert.Equal(42, gpu.SessionId);
        Assert.Equal(4, gpu.Records.Length);
        Assert.Equal(4, gpu.Records.Select(r => r.OperationId).Distinct().Count());
        Assert.Equal(4, gpu.Records.Select(r => r.Id).Distinct().Count());
        Assert.True(gpu.Records[0].ResultTick > gpu.Records[1].ResultTick);
        // With three pending sets the two-poll budget reaches the second set on the next pass.
        Assert.Equal(1400, gpu.Records[1].ResultTick);
        Assert.All(gpu.Records.Take(3), row =>
        {
            Assert.Equal(27, row.SnapshotId);
            Assert.True(row.StepId > 0);
            Assert.Equal(gpu.Records[0].StepId, row.StepId);
            Assert.Equal(Environment.CurrentManagedThreadId, row.ThreadId);
            Assert.Equal(0, row.Owner);
        });
        Assert.Equal(28, gpu.Records[3].SnapshotId);
        Assert.Equal(0, gpu.Records[3].StepId);
        Assert.All(gpu.Records, row => Assert.Equal(0.25, row.Milliseconds));
        Assert.Equal(4, Assert.Single(gpu.Intervals).Completed);
    }

    [Fact]
    public void SaturationSkipsWithoutOverwritingPendingAndLimitsPollsPerSafePoint()
    {
        for (var i = 0; i <= FrameTimingGpuPool.Capacity; i++)
            this.Issue(1000 + i);

        Assert.Equal(FrameTimingGpuPool.Capacity, this.queries.Issued);
        Assert.Equal(0, this.queries.Released);
        var polls = this.queries.Polls;
        this.Poll(1200);
        Assert.Equal(2, this.queries.Polls - polls);
        var gpu = this.Freeze(2900);
        Assert.Equal(FrameTimingGpuStatus.Skipped, gpu.Records[^1].Status);
        Assert.Equal(1, gpu.Skipped);
        Assert.Equal(0, gpu.Dropped);
        Assert.Equal(1, gpu.Intervals[0].Skipped);
        Assert.Equal(FrameTimingGpuPool.Capacity, gpu.Intervals[0].Issued);
        Assert.Equal(FrameTimingGpuPool.Capacity, gpu.Intervals[1].CarryIn);
        Assert.Equal(FrameTimingGpuPool.Capacity, gpu.Intervals[1].Pending);
        Assert.Equal(0, gpu.Intervals[1].Polls);
        Assert.Equal(1200, gpu.Intervals[1].LastPollTick);
        Assert.All(gpu.Records, row => Assert.Null(row.Milliseconds));
    }

    [Fact]
    public void PendingAcrossIntervalsExpiresEvenWhenFrameProgressStops()
    {
        this.Issue(1500);
        this.Poll(1700);
        this.Poll(2100);
        this.Poll(2300);
        var gpu = this.Freeze(4700);
        var row = Assert.Single(gpu.Records);
        Assert.Equal(FrameTimingGpuStatus.Expired, row.Status);
        Assert.Equal(3500, row.ResultTick);
        Assert.Equal([1, 2, 0, 0], gpu.Intervals.Select(i => i.Polls));
        Assert.Equal([0, 1, 1, 0], gpu.Intervals.Select(i => i.CarryIn));
        Assert.Equal([1, 1, 0, 0], gpu.Intervals.Select(i => i.Pending));
        Assert.Equal(1, gpu.Intervals[2].Expired);
        Assert.Equal(0, this.queries.Released);
        this.Poll(4800);
        Assert.Equal(1, this.queries.Released);
        Assert.Equal(3, this.queries.Polls);
    }

    [Fact]
    public void PollLimitRetiresOutstandingResourcesBeforeReuse()
    {
        this.Issue(1000);
        for (var i = 0; i < FrameTimingGpu.MaxPolls + 3; i++)
            this.Poll(1100 + i);

        Assert.Equal(1, this.queries.Released);
        Assert.Equal(FrameTimingGpu.MaxPolls, this.queries.Polls);
        this.Issue(1300);
        var gpu = this.Freeze(1400);
        Assert.Equal(FrameTimingGpuStatus.Expired, gpu.Records[0].Status);
        Assert.Equal(FrameTimingGpuStatus.Pending, gpu.Records[1].Status);
        Assert.NotEqual(gpu.Records[0].Id, gpu.Records[1].Id);
    }

    [Fact]
    public void ResizeReleasesOnlyOnOwnerAndNeverRecyclesOutstandingResults()
    {
        this.Issue(1000);
        this.clock.Tick = 1050;
        this.pool.Invalidate();
        Assert.Equal(0, this.queries.Released);
        this.Issue(1100);
        Assert.Equal(1, this.queries.Released);
        Assert.Equal(0, this.queries.Polls);
        this.queries.Read = _ => FrameTimingGpuStatus.Completed;
        this.Poll(1200);
        var rows = this.Freeze(1300).Records;
        Assert.Equal(FrameTimingGpuStatus.Invalidated, rows[0].Status);
        Assert.Equal(1050, rows[0].ResultTick);
        Assert.Null(rows[0].Milliseconds);
        Assert.NotEqual(rows[0].Generation, rows[1].Generation);
        Assert.Equal(FrameTimingGpuStatus.Completed, rows[1].Status);
    }

    [Fact]
    public void LossDuringPollRevokesEverySlotAndStopsNewIssues()
    {
        this.Issue(1000);
        this.Issue(1100);
        this.queries.Read = _ => FrameTimingGpuStatus.DeviceLost;
        this.Poll(1200);
        this.Issue(1300);
        Assert.Equal(2, this.queries.Issued);
        Assert.Equal(2, this.queries.Released);
        var gpu = this.Freeze(1400);
        Assert.Equal(2, gpu.Records.Length);
        Assert.All(gpu.Records, row =>
        {
            Assert.Null(row.Milliseconds);
            Assert.Equal(FrameTimingGpuStatus.DeviceLost, row.Status);
            Assert.Equal(1200, row.ResultTick);
        });
        Assert.Equal(2, gpu.Intervals[0].DeviceLost);
    }

    [Fact]
    public void RetiringThePoolAfterSealCannotBackdateResizeIntoAFrozenCapture()
    {
        this.Issue(1000);
        this.queries.Read = _ => FrameTimingGpuStatus.Completed;
        this.Poll(1100);
        this.Issue(1200);
        this.clock.Tick = 1500;
        this.details.Seal();
        this.pool.Dispose();
        var rows = this.Freeze(1400).Records;
        Assert.Equal(FrameTimingGpuStatus.Completed, rows[0].Status);
        Assert.Equal(FrameTimingGpuStatus.Pending, rows[1].Status);
    }

    [Fact]
    public void UnsupportedQueriesRemainUnavailableWithoutRetryingCreation()
    {
        this.queries.BeginStatus = FrameTimingGpuStatus.Unsupported;
        this.Issue(1000);
        this.Issue(1100);
        Assert.Equal(1, this.queries.Issued);
        Assert.Equal(0, this.queries.Polls);
        var gpu = this.Freeze(1200);
        Assert.Equal(2, gpu.Intervals[0].Unsupported);
        Assert.All(gpu.Records, row => Assert.Null(row.Milliseconds));
    }

    [Theory]
    [InlineData(100, 100, 8000)]
    [InlineData(100, 99, 8000)]
    [InlineData(100, 120, 0)]
    public void InvalidTimestampPairsNeverProduceDurations(int start, int end, int frequency)
    {
        this.queries.Values = ((ulong)start, (ulong)end, (ulong)frequency);
        this.queries.Read = _ => FrameTimingGpuStatus.Completed;
        this.Issue(1000);
        this.Poll(1100);
        var row = Assert.Single(this.Freeze(1200).Records);
        Assert.Equal(FrameTimingGpuStatus.Disjoint, row.Status);
        Assert.Equal(0UL, row.Frequency);
        Assert.Null(row.Milliseconds);
        Assert.Equal(1, this.queries.Released);
    }

    [Fact]
    public void DiagnosticFailuresAndNestedCommandsCannotChangeTheOuterOperation()
    {
        this.Poll(1000);
        using var operation = this.details.Begin(DetailPhase.MainReplay);
        using var outer = this.pool.Begin(DetailPhase.MainReplay, DetailPass.Direct, operation);
        this.pool.Poll();
        using var nested = this.pool.Begin(DetailPhase.CustomCallback, DetailPass.Direct, operation);
        nested.Dispose();
        Assert.Equal(0, this.queries.Ends);
        outer.Dispose();
        outer.Dispose();
        operation.End();
        Assert.Equal(1, this.queries.Ends);
        this.queries.Read = _ => throw new InvalidOperationException();
        this.Poll(1100);
        Assert.Equal(1, this.queries.Released);
        Assert.Equal(FrameTimingGpuStatus.Failed, Assert.Single(this.Freeze(1200).Records).Status);
    }

    [Fact]
    public void HistoryIsBoundedIndependentOfCpuDetailEviction()
    {
        this.queries.Read = _ => FrameTimingGpuStatus.Completed;
        for (var i = 0; i < FrameTimingGpu.Capacity + 2; i++)
            this.Issue(1000 + i);

        var gpu = this.Freeze(20000);
        Assert.Equal(FrameTimingGpu.Capacity, gpu.Records.Length);
        Assert.Equal(2, gpu.Dropped);
        Assert.Equal(FrameTimingGpu.Capacity, this.queries.Issued);
        Assert.Equal(FrameTimingGpu.Capacity, gpu.Intervals.Sum(i => i.Completed));
        Assert.Equal(0, gpu.Intervals[^1].Pending);
    }

    public void Dispose() => this.pool.Dispose();

    private void Issue(long tick, FrameTimingSnapshot snapshot = default, DetailPhase phase = DetailPhase.MainReplay)
    {
        this.Poll(tick);
        using var operation = this.details.Begin(phase, snapshot: snapshot);
        using (this.pool.Begin(phase, DetailPass.Direct, operation))
        {
        }

        operation.End();
    }

    private void Poll(long tick)
    {
        this.clock.Tick = tick;
        this.pool.Poll();
    }

    private FrameTimingGpu Freeze(long cutoff) => this.details.Gpu!.Freeze(1000, cutoff);

    private sealed class Clock : TimeProvider
    {
        internal long Tick { get; set; } = 1000;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => this.Tick;
    }

    private sealed class Queries : IFrameTimingGpuQueries
    {
        internal int Issued;
        internal int Ends;
        internal int Polls;
        internal int Released;
        internal FrameTimingGpuStatus BeginStatus = FrameTimingGpuStatus.Pending;
        internal Func<int, FrameTimingGpuStatus> Read = _ => FrameTimingGpuStatus.Pending;
        internal (ulong Start, ulong End, ulong Frequency) Values = (1, 3, 8000);

        public FrameTimingGpuStatus Begin(int slot)
        {
            this.Issued++;
            return this.BeginStatus;
        }

        public void End(int slot) => this.Ends++;

        public FrameTimingGpuStatus Poll(int slot, out ulong start, out ulong end, out ulong frequency)
        {
            this.Polls++;
            (start, end, frequency) = this.Values;
            return this.Read(slot);
        }

        public void Release(int slot) => this.Released++;
    }
}
