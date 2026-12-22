using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

[Collection("Native framework render synchronization")]
public class FrameTimingDetailCostTests(ITestOutputHelper output)
{
    private const int Rate = 144;
    private const int Seconds = 60;
    private static readonly DetailOwner[] Plugins = [new("A", 1), new("B", 2), new("C", 3), new("D", 4)];
    private static readonly FrameTimingCaptureOptions Options = new(
        TimeSpan.Zero, TimeSpan.FromSeconds(Seconds), new(Rate, FrameTimingSource.DxgiPresent, false, false, "test", null, null),
        new("Synthetic update, kernel and DXGI callbacks", "test", false));

    [Fact]
    public async Task ContributorFanOutPreservesSummaryAndCallbackCounts()
    {
        const int cycles = 16;
        var capture = await CaptureAsync(DetailGroup.All, cycles, callbacks: 64, presents: 2);
        var rows = capture.Details!.Records;
        Assert.Equal(cycles * 64, rows.Count(row => row.Phase == DetailPhase.CustomCallback));
        Assert.Equal(cycles * 2, rows.Count(row => row.Phase == DetailPhase.CompositeLayer));
        Assert.Equal(cycles * Plugins.Length, rows.Count(row => row.Phase == DetailPhase.PluginUpdateHandler));
        Assert.Equal(cycles * Plugins.Length, rows.Count(row => row.Phase == DetailPhase.PluginDrawHandler));
        Assert.Equal(Plugins.Length, capture.Details.Owners.Length);
        Assert.Equal(0, capture.Details.Evicted);
        Assert.DoesNotContain(rows, row => row.EndTick == 0);
    }

    // Run this test alone in Release with DALAMUD_FRAME_TIMING_COST=1 and detailed console output.
    // The common stopwatch measures recorder calls only. Game, driver and window costs need an in-game run.
    [Fact]
    public async Task MeasureClosedWindowRecorderAndRetentionWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("DALAMUD_FRAME_TIMING_COST") != "1")
            return;

        var modes = Enum.GetValues<Mode>();
        foreach (var (callbacks, presents) in new[] { (4, 1), (64, 2) })
        {
            // Rotate the first mode to avoid always giving one selection a cold machine.
            for (var round = 0; round < modes.Length; round++)
            {
                for (var i = 0; i < modes.Length; i++)
                {
                    var mode = modes[(i + round) % modes.Length];
                    var recorder = new FrameTimingRecorder(captureCapacity: 128 * 1024);
                    try
                    {
                        if (mode >= Mode.Live)
                            Assert.True(recorder.SetEnabled(true));
                        if (mode >= Mode.SummaryCapture)
                        {
                            var groups = mode >= Mode.All ? DetailGroup.All : mode == Mode.Core ? DetailGroup.Core : DetailGroup.None;
                            var options = Options with { Details = groups, GpuTiming = mode == Mode.AllGpu };
                            Assert.True(recorder.TryStartCapture(options, out var error), error);
                        }

                        var result = await Task.Factory.StartNew(
                            () => Measure(mode == Mode.Reference ? null : recorder, callbacks, presents, mode == Mode.AllGpu),
                            TestContext.Current.CancellationToken,
                            TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        output.WriteLine($"synthetic round={round + 1} mode={mode} callbacks={callbacks} presents={presents} {result}");
                        if (mode >= Mode.SummaryCapture)
                        {
                            Assert.True(recorder.StopCapture());
                            await FrozenAsync(recorder);
                        }
                    }
                    finally
                    {
                        recorder.Shutdown();
                    }
                }
            }

            foreach (var (groups, gpuTiming) in new[] { (DetailGroup.None, false), (DetailGroup.Core, false), (DetailGroup.All, false), (DetailGroup.All, true) })
            {
                var frozen = await CaptureAsync(groups, Rate * Seconds, callbacks, presents, gpuTiming);
                var directory = Directory.CreateTempSubdirectory("frametime-cost-");
                var path = Path.Combine(directory.FullName, "closed.frametime");
                try
                {
                    var start = Stopwatch.GetTimestamp();
                    FrameTimingCaptureFile.Write(path, frozen);
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    var saved = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
                    Assert.Equal(frozen.Summary.Records.Count, saved.Summary.Records.Count);
                    Assert.Equal(frozen.Details?.Records.Length, saved.Details?.Records.Length);
                    Assert.Equal(frozen.Details?.Evicted, saved.Details?.Evicted);
                    var summary = saved.Summary;
                    var detail = saved.Details;
                    var retained = (summary.CutoffTick - (detail?.RetainedFromTick ?? summary.RetainedFromTick)) / (double)summary.ClockFrequency;
                    var bytes = (summary.Records.Count * Unsafe.SizeOf<FrameTimingRecord>()) + ((detail?.Records.Length ?? 0) * Unsafe.SizeOf<DetailRecord>());
                    var gpu = saved.Gpu;
                    Assert.Equal(frozen.Gpu?.Records.Length, gpu?.Records.Length);
                    if (gpuTiming)
                    {
                        Assert.NotNull(gpu);
                        Assert.Equal(0, gpu.Dropped);
                        Assert.Contains(gpu.Records, row => row.Status == FrameTimingGpuStatus.Completed);
                        Assert.All(gpu.Records, row => Assert.True(row.Status is FrameTimingGpuStatus.Completed or FrameTimingGpuStatus.Pending));
                        bytes += (gpu.Records.Length * Unsafe.SizeOf<FrameTimingGpuRecord>()) + (gpu.Records.Sum(row => row.Polls) * sizeof(long)) +
                                 (gpu.Intervals.Length * Unsafe.SizeOf<FrameTimingGpuInterval>());
                    }

                    output.WriteLine($"synthetic groups={groups} callbacks={callbacks} presents={presents} summary={summary.Records.Count} " +
                                     $"gpu_rows={gpu?.Records.Length ?? 0} gpu_pending={gpu?.Intervals[^1].Pending ?? 0} gpu_dropped={gpu?.Dropped ?? 0} " +
                                     $"details={detail?.Records.Length ?? 0} retained_s={retained:F3} evicted={detail?.Evicted ?? 0} " +
                                     $"dropped={detail?.Dropped ?? 0} pending={detail?.Pending ?? 0} frozen_row_bytes={bytes} " +
                                     $"file_bytes={new FileInfo(path).Length} export_ms={elapsed.TotalMilliseconds:F2}");
                    Assert.InRange(retained, 2, Seconds);
                }
                finally
                {
                    File.Delete(path);
                    directory.Delete();
                }
            }
        }
    }

    private static string Measure(FrameTimingRecorder? recorder, int callbacks, int presents, bool gpuTiming)
    {
        const int cycles = 2000;
        using var pool = gpuTiming ? new FrameTimingGpuPool(new SyntheticQueries()) : null;
        var update = new long[cycles];
        var kernel = new long[cycles];
        var overlay = new long[cycles * presents];
        for (var i = 0; i < 256; i++)
            Cycle(recorder, callbacks, overlay.AsSpan(0, presents), pool);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < cycles; i++)
            (update[i], kernel[i]) = Cycle(recorder, callbacks, overlay.AsSpan(i * presents, presents), pool);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return $"cycles={cycles} allocated_bytes={allocated} update_us={Statistics(update)} kernel_us={Statistics(kernel)} present_us={Statistics(overlay)}";

        static string Statistics(long[] ticks)
        {
            Array.Sort(ticks);
            var scale = 1_000_000d / Stopwatch.Frequency;
            return $"mean/{ticks.Average() * scale:F3},p99/{ticks[((ticks.Length * 99 + 99) / 100) - 1] * scale:F3}";
        }
    }

    private static async Task<FrameTimingFrozenCapture> CaptureAsync(DetailGroup groups, int cycles, int callbacks, int presents, bool gpuTiming = false)
    {
        var clock = new CycleClock();
        var recorder = new FrameTimingRecorder(captureClock: clock, captureCapacity: cycles == Rate * Seconds ? null : cycles * 64);
        try
        {
            Assert.True(recorder.SetEnabled(true));
            var options = Options with { Details = groups, GpuTiming = gpuTiming };
            Assert.True(recorder.TryStartCapture(options, out var error, expectedCyclesPerSecond: Rate * presents), error);
            using var pool = gpuTiming ? new FrameTimingGpuPool(new SyntheticQueries()) : null;
            var overlay = new long[presents];
            for (var i = 0; i < cycles; i++)
            {
                Cycle(recorder, callbacks, overlay, pool);
                clock.Advance();
            }

            recorder.StopCapture();
            var frozen = await FrozenAsync(recorder);
            Assert.Equal(cycles == Rate * Seconds ? FrameTimingCaptureStopReason.Deadline : FrameTimingCaptureStopReason.Manual, frozen.StopReason);
            Assert.Equal(cycles * (FrameTimingCaptureCapacityTests.SimpleDxgiRecordsPerCycle + (15 * (presents - 1))), frozen.Summary.Records.Count);
            Assert.Equal(cycles * presents, frozen.Summary.Records.Count(row => row.Span == FrameTimingSpan.CaptureReplayEntry));
            if (groups != DetailGroup.None)
            {
                Assert.Equal(groups, frozen.Details!.Groups);
                Assert.Equal(0, frozen.Details.Dropped);
                Assert.Equal(0, frozen.Details.Pending);
            }

            return frozen;
        }
        finally
        {
            recorder.Shutdown();
        }
    }

    private static async Task<FrameTimingFrozenCapture> FrozenAsync(FrameTimingRecorder recorder)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (recorder.CaptureStatus is not null)
            await Task.Delay(5, timeout.Token);
        Assert.Null(recorder.CaptureError);
        var capture = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
        Assert.True(capture.Summary.CoverageComplete);
        Assert.Empty(capture.Recovery.Operations);
        return capture;
    }

    // Nest the kernel and presentation callbacks inside one update. Count a captured callback
    // exactly once even when the same snapshot is composited more than once.
    private static (long Update, long Kernel) Cycle(FrameTimingRecorder? recorder, int callbacks, Span<long> presents, FrameTimingGpuPool? pool)
    {
        var start = Stopwatch.GetTimestamp();
        if (recorder is null)
        {
            // The synthetic cycle has no game work. Time just the common external clock boundaries
            // to separate measurement harness cost from the Off path.
            var kernelStart = Stopwatch.GetTimestamp();
            foreach (ref var sample in presents)
            {
                var before = Stopwatch.GetTimestamp();
                sample = Stopwatch.GetTimestamp() - before;
            }

            var duration = Stopwatch.GetTimestamp() - kernelStart;
            return (Stopwatch.GetTimestamp() - start, duration);
        }

        var update = recorder.Begin(FrameTimingSource.FrameworkUpdate, FrameTimingSpan.FrameworkUpdate, out _);
        var managed = update.Begin(FrameTimingSpan.FrameworkManagedTick);
        foreach (var plugin in Plugins)
            FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, plugin, 0).End();
        managed.End();
        update.Begin(FrameTimingSpan.FrameworkGuard).End();
        var native = update.Begin(FrameTimingSpan.FrameworkNativeUpdate);
        var beforeKernel = Stopwatch.GetTimestamp();
        var kernel = recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
        kernel.Begin(FrameTimingSpan.KernelStepAdmission).End();
        var step = kernel.Begin(FrameTimingSpan.Step);
        var build = step.Begin(FrameTimingSpan.UiBuild);
        foreach (var plugin in Plugins)
        {
            var dispatch = FrameTimingDetail.BeginPlugin(DetailPhase.PluginDraw, plugin);
            FrameTimingDetail.BeginPlugin(DetailPhase.PluginDrawHandler, plugin, 0).End();
            dispatch.End();
        }

        var request = FrameTimingDetail.Begin(DetailPhase.RetireRequest, DetailGroup.Retirement);
        var retirementId = request.Id;
        var captureId = request.CaptureId;
        request.End();
        build.End();
        var finalized = step.Begin(FrameTimingSpan.UiFinalize).End();
        step.Begin(FrameTimingSpan.StepDeviceGuard).End();
        FrameTimingDetail.Begin(DetailPhase.DeviceEnter, DetailGroup.Synchronization).End();
        var device = FrameTimingDetail.Begin(DetailPhase.DeviceHold, DetailGroup.Synchronization);
        step.Begin(FrameTimingSpan.StepWriterGuard).End();
        FrameTimingDetail.Begin(DetailPhase.SnapshotWriteWait, DetailGroup.Synchronization).End();
        var writer = FrameTimingDetail.Begin(DetailPhase.SnapshotWriteHold, DetailGroup.Synchronization);
        step.Begin(FrameTimingSpan.Platform).End();
        step.Begin(FrameTimingSpan.SnapshotCopy).End();
        pool?.Poll();
        var capture = FrameTimingDetail.Begin(DetailPhase.CaptureCallbacks, DetailGroup.Renderer);
        FrameTimingDetail.Begin(DetailPhase.ScanCallbacks, DetailGroup.Renderer).End();
        FrameTimingDetail.Begin(DetailPhase.PrepareLayers, DetailGroup.Renderer).End();
        var upload = FrameTimingDetail.Begin(DetailPhase.UploadGeometry, DetailGroup.Renderer);
        FrameTimingDetail.Begin(DetailPhase.MapVertices, DetailGroup.Renderer).End();
        FrameTimingDetail.Begin(DetailPhase.MapIndices, DetailGroup.Renderer).End();
        FrameTimingDetail.Begin(DetailPhase.CopyGeometry, DetailGroup.Renderer).End();
        var unmap = FrameTimingDetail.Begin(DetailPhase.UnmapGeometry, DetailGroup.Renderer, DetailPass.CaptureSegmented);
        pool?.Begin(DetailPhase.UnmapGeometry, DetailPass.CaptureSegmented, unmap).Dispose();
        unmap.End();
        upload.End();
        var layer = FrameTimingDetail.Begin(DetailPhase.LayerDraw, DetailGroup.Renderer, DetailPass.CaptureSegmented, layer: 0);
        using (pool?.Begin(DetailPhase.LayerDraw, DetailPass.CaptureSegmented, layer) ?? default)
        {
            for (var i = 0; i < callbacks; i++)
            {
                var callback = FrameTimingDetail.Begin(DetailPhase.CustomCallback, DetailGroup.Renderer, DetailPass.CaptureSegmented, i, 0);
                pool?.Begin(DetailPhase.CustomCallback, DetailPass.CaptureSegmented, callback).Dispose();
                callback.End();
            }
        }

        layer.End();
        capture.End();
        var secondary = step.Begin(FrameTimingSpan.SecondaryWork);
        FrameTimingDetail.Begin(DetailPhase.SecondaryViewport, DetailGroup.Secondary, DetailPass.Secondary, target: 2).End();
        secondary.End();
        var retirement = step.Begin(FrameTimingSpan.Retirement);
        FrameTimingDetail.Begin(DetailPhase.RetirePromotion, DetailGroup.Retirement, link: retirementId, linkCapture: captureId).End();
        retirement.End();
        var snapshot = step.CreateSnapshot(finalized);
        step.RecordPublication(snapshot);
        writer.End();
        device.End();
        step.End();
        var present = kernel.Begin(FrameTimingSpan.KernelNativePresent);
        foreach (ref var elapsed in presents)
        {
            var before = Stopwatch.GetTimestamp();
            Present(recorder, snapshot, pool);
            elapsed = Stopwatch.GetTimestamp() - before;
        }

        present.End();
        kernel.End();
        var kernelTime = Stopwatch.GetTimestamp() - beforeKernel;
        native.End();
        update.End();
        return (Stopwatch.GetTimestamp() - start, kernelTime);
    }

    private static void Present(FrameTimingRecorder recorder, FrameTimingSnapshot snapshot, FrameTimingGpuPool? pool)
    {
        var enqueue = FrameTimingDetail.Begin(DetailPhase.EnqueueBefore, DetailGroup.Queue);
        var request = enqueue.Id;
        var capture = enqueue.CaptureId;
        enqueue.End();
        var overlay = recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _);
        var admission = overlay.Begin(FrameTimingSpan.MainAdmission);
        overlay.Begin(FrameTimingSpan.MainFrameworkGuard).End();
        FrameTimingDetail.Begin(DetailPhase.FrameworkTry, DetailGroup.Synchronization).End();
        overlay.Begin(FrameTimingSpan.MainRenderGuard).End();
        FrameTimingDetail.Begin(DetailPhase.InterfaceRenderWait, DetailGroup.Synchronization).End();
        var gate = FrameTimingDetail.Begin(DetailPhase.InterfaceRenderHold, DetailGroup.Synchronization);
        admission.End();
        overlay.RecordPoint(FrameTimingSpan.MainReadyAttempt);
        var queue = overlay.Begin(FrameTimingSpan.MainPreQueue);
        FrameTimingDetail.Begin(DetailPhase.ExecuteBefore, DetailGroup.Queue, link: request, linkCapture: capture).End();
        queue.End();
        var render = overlay.Begin(FrameTimingSpan.MainRender);
        render.Begin(FrameTimingSpan.ReplayDeviceGuard).End();
        FrameTimingDetail.Begin(DetailPhase.DeviceEnter, DetailGroup.Synchronization).End();
        var device = FrameTimingDetail.Begin(DetailPhase.DeviceHold, DetailGroup.Synchronization);
        render.Begin(FrameTimingSpan.ReplayRenderGuard).End();
        FrameTimingDetail.Begin(DetailPhase.BackendRenderWait, DetailGroup.Synchronization).End();
        var backend = FrameTimingDetail.Begin(DetailPhase.BackendRenderHold, DetailGroup.Synchronization);
        render.Begin(FrameTimingSpan.ReplayReaderGuard).End();
        FrameTimingDetail.Begin(DetailPhase.SnapshotReadWait, DetailGroup.Synchronization).End();
        var reader = FrameTimingDetail.Begin(DetailPhase.SnapshotReadHold, DetailGroup.Synchronization);
        pool?.Poll();
        FrameTimingActiveCapture.Replay entry;
        long tick;
        using (var observation = recorder.BeginCapturePoint())
        {
            tick = observation.IsActive ? observation.SampleReplayEntryTick() : render.SampleReplayEntryTick(snapshot);
            entry = observation.RecordReplay(snapshot, tick, render);
        }

        var detail = FrameTimingDetail.BeginReplay(entry, snapshot);
        var replay = render.Begin(FrameTimingSpan.MainReplay);
        using (pool?.Begin(DetailPhase.MainReplay, DetailPass.CompositeSegmented, detail) ?? default)
        {
            var composite = FrameTimingDetail.Begin(DetailPhase.CompositeLayer, DetailGroup.Renderer, DetailPass.CompositeSegmented, layer: 0);
            pool?.Begin(DetailPhase.CompositeLayer, DetailPass.CompositeSegmented, composite).Dispose();
            composite.End();
            var blur = FrameTimingDetail.Begin(DetailPhase.Blur, DetailGroup.Blur, DetailPass.CompositeSegmented);
            pool?.Begin(DetailPhase.Blur, DetailPass.CompositeSegmented, blur).Dispose();
            blur.End();
        }

        replay.EndReplay(entry, snapshot, tick, FrameTimingOutcome.Completed, detail);
        reader.End();
        backend.End();
        device.End();
        render.End();
        var post = overlay.Begin(FrameTimingSpan.MainPostQueue);
        FrameTimingDetail.Begin(DetailPhase.ViewportReadback, DetailGroup.Readback).End();
        post.End();
        gate.End();
        overlay.Begin(FrameTimingSpan.DxgiNativePresent).End();
        overlay.End();
    }

    private enum Mode
    {
        Reference,
        Off,
        Live,
        SummaryCapture,
        Core,
        All,
        AllGpu,
    }

    // Exercise the real sampling and recording paths with a valid pair on the next poll.
    // This isolates synthetic observer cost and performs no graphics or driver work.
    private sealed class SyntheticQueries : IFrameTimingGpuQueries
    {
        public FrameTimingGpuStatus Begin(int slot) => FrameTimingGpuStatus.Pending;

        public void End(int slot)
        {
        }

        public FrameTimingGpuStatus Poll(int slot, out ulong start, out ulong end, out ulong frequency)
        {
            start = 1;
            end = 2;
            frequency = 1000;
            return FrameTimingGpuStatus.Completed;
        }

        public void Release(int slot)
        {
        }
    }

    private sealed class CycleClock : TimeProvider
    {
        private long timestamp = 1000;

        public override long TimestampFrequency => Rate;

        public override long GetTimestamp() => Volatile.Read(ref this.timestamp);

        internal void Advance() => Interlocked.Increment(ref this.timestamp);
    }
}
