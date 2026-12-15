using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public partial class FrameTimingCaptureTests
{
    [Fact]
    public void GpuPublicationCannotResolveAStepAlreadyFrozenWithoutASnapshot()
    {
        var clock = new CaptureClock();
        var details = new DetailBuffer(FrameTimingGpu.RequiredGroups, 1, 42, clock, 16, gpuTiming: true);
        using var pool = new FrameTimingGpuPool(new BlockedQueries(() => { }));
        using var step = details.Begin(DetailPhase.Step);
        pool.Poll();
        using var layer = details.Begin(DetailPhase.LayerDraw, DetailPass.CaptureWhole);
        pool.Begin(DetailPhase.LayerDraw, DetailPass.CaptureWhole, layer).Dispose();
        layer.End();

        // Stop between sampling the publication tick and making the snapshot visible.
        FrameTimingDetails? cpu = null;
        CaptureClock.AfterNextTimestamp(() =>
        {
            clock.AdvanceTo(1100);
            details.Seal();
            cpu = details.Freeze(1000, 1100);
        });
        step.Publish(new(42, 17, 1000));
        step.End();
        Assert.NotNull(cpu);
        Assert.True(cpu.Pending > 0);
        var frozen = Assert.Single(cpu.Records, row => row.Phase == DetailPhase.Step);
        var gpu = Assert.Single(details.Gpu!.Freeze(1000, 1100).Records);
        Assert.Equal(0, frozen.SnapshotId);
        Assert.Equal(frozen.Id, gpu.StepId);
        Assert.Equal(frozen.SnapshotId, gpu.SnapshotId);
    }

    [Theory]
    [InlineData((int)FrameTimingCaptureStopReason.Deadline, true, false)]
    [InlineData((int)FrameTimingCaptureStopReason.Deadline, false, false)]
    [InlineData((int)FrameTimingCaptureStopReason.Disabled, false, false)]
    [InlineData((int)FrameTimingCaptureStopReason.Shutdown, false, false)]
    [InlineData((int)FrameTimingCaptureStopReason.Deadline, true, true)]
    [InlineData((int)FrameTimingCaptureStopReason.Deadline, false, true)]
    [InlineData((int)FrameTimingCaptureStopReason.Disabled, false, true)]
    [InlineData((int)FrameTimingCaptureStopReason.Shutdown, false, true)]
    public async Task AutomaticExportPreservesGpuProgressWithoutWaitingForTheGraphicsOwner(int stopReason, bool missingEnd, bool sanitize)
    {
        var reason = (FrameTimingCaptureStopReason)stopReason;
        var directory = Directory.CreateTempSubdirectory("gpu-deadline-");
        var path = Path.Combine(directory.FullName, "blocked.frametime");
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 16, captureCapacity: 32, captureClock: clock);
        var options = ManualOptions with
        {
            Duration = TimeSpan.FromSeconds(60),
            Details = FrameTimingGpu.RequiredGroups,
            GpuTiming = true,
            Sanitize = sanitize,
        };
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(options, out var error, automaticExportPath: path), error);
        clock.AdvanceTo(59250);
        var stalled = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var queries = new BlockedQueries(Pause);
        var worker = Task.Factory.StartNew(() =>
        {
            using var pool = new FrameTimingGpuPool(queries, sampleStride: 1);
            pool.Poll();
            var root = recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _);
            var snapshot = root.CreateSnapshot(59000);
            var entry = RecordEntry(recorder, root, snapshot);
            var detail = FrameTimingDetail.BeginReplay(entry, snapshot);
            var replay = root.Begin(FrameTimingSpan.MainReplay);
            using (pool.Begin(DetailPhase.MainReplay, DetailPass.Direct, detail))
            {
                clock.AdvanceTo(59300);
                if (missingEnd)
                    Pause();
            }

            replay.EndReplay(entry, snapshot, 59250, FrameTimingOutcome.Completed, detail);
            root.End();
            if (!missingEnd)
            {
                clock.AdvanceTo(59400);
                pool.Poll(); // Pending.
                clock.AdvanceTo(59500);
                if (reason == FrameTimingCaptureStopReason.Deadline)
                    pool.Poll(); // Driver call returns a valid pair only after the file was reopened.
                else
                    Pause(); // No further graphics activity before disable or shutdown.
            }

            pool.Poll();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            var owner = await stalled.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            var cutoff = reason == FrameTimingCaptureStopReason.Deadline ? 61000 : 60100;
            clock.AdvanceTo(cutoff);
            if (reason == FrameTimingCaptureStopReason.Disabled)
                Assert.True(recorder.SetEnabled(false));
            else if (reason == FrameTimingCaptureStopReason.Shutdown)
                recorder.Shutdown();

            await WaitForFinalizationAsync(recorder);
            using var timeout = new CancellationTokenSource(Timeout);
            while (recorder.IsExportingCapture)
                await Task.Delay(5, timeout.Token);

            Assert.Null(recorder.AutomaticExport?.Error);
            var before = File.ReadAllBytes(path);
            var document = FrameTimingCaptureFile.Read(path, timeout.Token);
            Assert.Equal(sanitize, document.IsSanitized);
            CheckEvidence(document.Capture, sanitize);
            var frozen = recorder.FrozenCapture;
            if (reason == FrameTimingCaptureStopReason.Shutdown)
                Assert.Null(frozen);
            else
                CheckEvidence(Assert.IsType<FrameTimingFrozenCapture>(frozen));

            Assert.False(worker.IsCompleted);
            Assert.Equal(0, queries.ReleaseThread);
            release.Set();
            await worker.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal(owner, queries.ReleaseThread);
            Assert.Equal(missingEnd ? 0 : reason == FrameTimingCaptureStopReason.Deadline ? 2 : 1, queries.Polls);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Same(frozen, recorder.FrozenCapture);
            if (frozen is not null)
                CheckEvidence(frozen);

            void CheckEvidence(FrameTimingFrozenCapture capture, bool sanitized = false)
            {
                var offset = sanitized ? 999 : 0;
                Assert.Equal(reason, capture.StopReason);
                Assert.Equal(cutoff - offset, capture.Summary.CutoffTick);
                Assert.True(capture.Summary.CoverageComplete);
                var replay = Assert.Single(capture.Details!.Records, row => row.Phase == DetailPhase.MainReplay);
                Assert.Equal(missingEnd ? DetailResult.Unknown : DetailResult.Completed, replay.Result);
                var gpu = Assert.IsType<FrameTimingGpu>(capture.Gpu);
                var query = Assert.Single(gpu.Records);
                Assert.Equal(replay.Id, query.OperationId);
                Assert.Equal(1, query.SnapshotId);
                Assert.Equal(sanitized ? 1 : owner, query.ThreadId);
                Assert.Equal(replay.ThreadId, query.ThreadId);
                Assert.Equal(59250 - offset, query.IssueTick);
                Assert.Equal(missingEnd ? 0 : 59300 - offset, query.EndTick);
                Assert.Equal(missingEnd ? 0 : 59400 - offset, query.LastPollTick);
                Assert.Equal(!missingEnd && reason == FrameTimingCaptureStopReason.Deadline ? 59500 - offset : 0, query.OpenPollTick);
                Assert.Equal(missingEnd ? FrameTimingGpuStatus.Partial : FrameTimingGpuStatus.Pending, query.Status);
                Assert.Equal(0, query.ResultTick);
                Assert.Null(query.Milliseconds);
                var last = gpu.Intervals[^1];
                Assert.Equal(1, last.CarryIn);
                Assert.Equal(0, last.Polls);
                Assert.Equal(0, last.LastCompletionTick);
                Assert.Equal(missingEnd ? 1 : 0, last.Partial);
                Assert.Equal(missingEnd ? 0 : 1, last.Pending);
            }
        }
        finally
        {
            release.Set();
            await worker.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }

        void Pause()
        {
            stalled.TrySetResult(Environment.CurrentManagedThreadId);
            if (!release.Wait(Timeout + Timeout))
                throw new TimeoutException("Test cleanup did not release the graphics owner.");
        }
    }

    private sealed class BlockedQueries(Action pause) : IFrameTimingGpuQueries
    {
        private int issuedSlot = -1;

        internal int Polls { get; private set; }

        internal int ReleaseThread { get; private set; }

        public FrameTimingGpuStatus Begin(int slot)
        {
            this.issuedSlot = slot;
            return FrameTimingGpuStatus.Pending;
        }

        public void End(int slot)
        {
        }

        public FrameTimingGpuStatus Poll(int slot, out ulong start, out ulong end, out ulong frequency)
        {
            start = 1;
            end = 2;
            frequency = 1000;
            if (++this.Polls == 1)
                return FrameTimingGpuStatus.Pending;

            pause();
            return FrameTimingGpuStatus.Completed;
        }

        public void Release(int slot)
        {
            if (slot == this.issuedSlot)
                this.ReleaseThread = Environment.CurrentManagedThreadId;
        }
    }
}
