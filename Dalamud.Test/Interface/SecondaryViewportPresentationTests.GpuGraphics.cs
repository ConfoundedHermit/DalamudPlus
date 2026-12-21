using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    // Run alone in Release with DALAMUD_FRAME_TIMING_COST=1 and detailed output for matched
    // WARP trials in both orders. The external clock covers Step and two main replays.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GpuGraphicsTimingPreservesCallbackPixelsAndPipelineAcrossRepeatedReplays(bool bounded)
    {
        var measure = Environment.GetEnvironmentVariable("DALAMUD_FRAME_TIMING_COST") == "1";
        var output = TestContext.Current.TestOutputHelper;
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "forceGameThreadCallbackCapture", true);
            using var pipeline = fixture.BindPipelineState();
            var owner = Environment.CurrentManagedThreadId;
            var wrongThread = false;
            var calls = 0;
            DrawCallback draw = (_, _) =>
            {
                wrongThread |= owner != Environment.CurrentManagedThreadId;
                fixture.ClearBoundTarget(++calls % 2 == 1 ? new Vector4(0.5f, 0, 0, 0.5f) : new Vector4(0, 0.5f, 0, 0.5f));
            };
            var address = Marshal.GetFunctionPointerForDelegate(draw);
            var blur = GC.AllocateArray<BlurCallbackData>(1, pinned: true);
            backend.BuildUi += () =>
            {
                var viewport = ImGui.GetMainViewport();
                var list = ImGui.GetForegroundDrawList(viewport);
                AddCallback(NativeAddress(list), address, 1);
                if (bounded)
                    list.PushClipRect(viewport.Pos, viewport.Pos + new Vector2(28, 26), false);
                AddCallback(NativeAddress(list), (nint)CustomImDrawCallbackEnum.Blur, Marshal.UnsafeAddrOfPinnedArrayElement(blur, 0));
                if (bounded)
                    list.PopClipRect();
                AddCallback(NativeAddress(list), address, 2);
            };

            var recorder = FrameTimingRecorder.Instance;
            Assert.True(recorder.SetEnabled(true));
            try
            {
                Trial(false);
                Trial(true);
                if (measure)
                {
                    Trial(true);
                    Trial(false);
                }
            }
            finally
            {
                recorder.SetEnabled(false);
                Assert.True(SpinWait.SpinUntil(() => recorder.CaptureStatus is null, Limit));
                GC.KeepAlive(draw);
                GC.KeepAlive(blur);
            }

            void Trial(bool gpu)
            {
                var options = new FrameTimingCaptureOptions(
                    TimeSpan.Zero, null, new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("", "WARP", false))
                {
                    Details = FrameTimingGpu.RequiredGroups,
                    GpuTiming = gpu,
                };
                var cycles = measure ? 160 : 48;
                const int warmUp = 16;
                var samples = new long[cycles];
                calls = 0;
                Assert.True(recorder.TryStartCapture(options, out var error), error);
                for (var i = 0; i < warmUp; i++)
                    Cycle();

                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < cycles; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    Cycle();
                    samples[i] = Stopwatch.GetTimestamp() - start;
                }

                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(recorder.StopCapture());
                Assert.True(SpinWait.SpinUntil(() => recorder.CaptureStatus is null, Limit));
                var capture = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
                Assert.Equal(FrameTimingCaptureStopReason.Manual, capture.StopReason);
                Assert.Equal(2 * (cycles + warmUp), capture.Details!.Records.Count(row => row.Phase == DetailPhase.CustomCallback));
                pipeline.AssertRestored();

                // Read back only after the cutoff. This independent pixel check cannot advance
                // any of the query results being inspected or affect the measured CPU cost.
                Assert.Equal(0xff008040u, fixture.RenderPixel(Vector4.Zero));
                Assert.Equal(0xff3f8040u, fixture.RenderPixel(new Vector4(0, 0, 1, 1)));
                Assert.Equal(2 * (cycles + warmUp), calls);
                Assert.False(wrongThread);
                pipeline.AssertRestored();
                if (gpu)
                    CheckGpuGraphicsCapture(capture, owner);
                else
                    Assert.Null(capture.Gpu);

                Array.Sort(samples);
                var scale = 1_000_000d / Stopwatch.Frequency;
                var statuses = capture.Gpu?.Records.GroupBy(row => row.Status).Select(g => $"{g.Key}={g.Count()}");
                var phases = capture.Gpu?.Records.GroupBy(row => row.Phase).Select(g => $"{g.Key}={g.Count()}");
                output?.WriteLine($"WARP gpu={gpu} bounded={bounded} cycles={cycles} allocated_bytes={allocated} mean_us={samples.Average() * scale:F2} " +
                                  $"p50_us={samples[(cycles - 1) / 2] * scale:F2} p99_us={samples[((cycles * 99 + 99) / 100) - 1] * scale:F2} " +
                                  $"{string.Join(" ", statuses ?? [])} {string.Join(" ", phases ?? [])}");
            }

            void Cycle()
            {
                backend.Step();
                backend.Render();
                backend.Render();
            }
        });
    }

    private static void CheckGpuGraphicsCapture(FrameTimingFrozenCapture capture, int owner)
    {
        var gpu = Assert.IsType<FrameTimingGpu>(capture.Gpu);
        Assert.NotEmpty(gpu.Records);
        Assert.Equal(0, gpu.Dropped);
        var operations = capture.Details!.Records.ToDictionary(row => row.Id);
        foreach (var row in gpu.Records)
        {
            var operation = operations[row.OperationId];
            Assert.Equal(owner, row.ThreadId);
            Assert.Equal(operation.ThreadId, row.ThreadId);
            Assert.Equal(operation.Phase, row.Phase);
            Assert.InRange(row.IssueTick, operation.StartTick, operation.EndTick);
            Assert.True(row.StepId > 0 && row.SnapshotId > 0);
            Assert.Equal(operations[row.StepId].SnapshotId, row.SnapshotId);
            if (row.Status == FrameTimingGpuStatus.Completed)
            {
                Assert.True(row.Frequency > 0 && row.End > row.Start);
                Assert.True(row.LastPollTick >= row.EndTick);
            }
            else
            {
                Assert.Equal(0UL, row.Frequency);
            }
        }

        Assert.Contains(gpu.Records, row => row.Status is FrameTimingGpuStatus.Completed or FrameTimingGpuStatus.Unsupported or FrameTimingGpuStatus.Disjoint);
        if (!gpu.Records.Any(row => row.Status == FrameTimingGpuStatus.Unsupported))
        {
            var callbackLayers = gpu.Records
                                    .Where(row => row is { Phase: DetailPhase.CustomCallback, Pass: DetailPass.CaptureSegmented })
                                    .Select(row => operations[row.OperationId].Layer);
            Assert.Equal([0, 1], callbackLayers.Distinct().Order());
            Assert.Contains(gpu.Records, row => row is { Phase: DetailPhase.LayerDraw, Pass: DetailPass.CaptureSegmented });
            Assert.Contains(gpu.Records, row => row is { Phase: DetailPhase.MainReplay, Pass: DetailPass.CompositeSegmented });
            Assert.Contains(gpu.Records, row => row is { Phase: DetailPhase.CompositeLayer, Pass: DetailPass.CompositeSegmented });
            Assert.Contains(gpu.Records, row => row.Phase == DetailPhase.UnmapGeometry);
            Assert.Contains(gpu.Records, row => row.Phase == DetailPhase.Blur);
        }

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".frametime");
        try
        {
            FrameTimingCaptureFile.Write(path, capture);
            var saved = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
            Assert.Equal(gpu.Records.Select(row => row.Id), saved.Gpu!.Records.Select(row => row.Id));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
