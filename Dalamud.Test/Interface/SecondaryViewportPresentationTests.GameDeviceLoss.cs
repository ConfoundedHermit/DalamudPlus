using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Serilog;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GamePresentDetectsRemovalBeforeMissingOrIncompatibleTargetWithoutMonitoring(bool replaced)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var replacement = new GameTargetFixture(createBackend: false);
            using var route = new GameRouteFixture(target);
            var backend = target.Backend;
            var checks = 0;
            var builds = 0;
            var suppressed = 0;
            var retired = 0;
            var owner = Environment.CurrentManagedThreadId;
            backend.BuildUi += () => builds++;
            route.Manager.DrawSuppressed += () =>
            {
                Assert.Equal(owner, Environment.CurrentManagedThreadId);
                suppressed++;
            };
            Assert.False(FrameTimingRecorder.Instance.IsEnabled);
            route.Manager.DeferUntilFrameRetired(() => retired++);
            route.Present();
            Assert.Equal(1, builds);
            Assert.Equal(0, retired);
            route.Manager.DeferUntilFrameRetired(() => retired++);
            var before = route.Manager.RunBeforeImGuiRender(() => backend.IsDeviceLost);
            var after = route.Manager.RunAfterImGuiRender(() => backend.IsDeviceLost);
            ImGui.GetIO().WantCaptureMouse = true;
            target.ActiveTexture = replaced ? replacement.Texture : 0;
            var success = new PresentObservationLog();
            using var logger = new LoggerConfiguration().WriteTo.Sink(success).CreateLogger();
            var original = Log.Logger;
            using var device = new BackendConstructionTests.NativeComObject(40);
            device.SetCallback(39, new GetDeviceRemovedReasonCallback(_ =>
            {
                checks++;
                return DXGI.DXGI_ERROR_DEVICE_REMOVED;
            }));
            var write = PointerWriter(backend.GetType(), "device");
            try
            {
                Log.Logger = logger;
                write(backend, device.Address);
                route.PresentForeign();
                Assert.Equal(0, checks);
                route.Present();
                Assert.True(backend.IsDeviceLost);
                Assert.False(backend.IsTargetIncompatible);
                Assert.False(ImGui.GetIO().WantCaptureMouse);
                Assert.True(before.IsCompletedSuccessfully && before.Result);
                Assert.True(after.IsCompletedSuccessfully && after.Result);
                Assert.Equal(1, retired);
                route.Present();
                Assert.Equal(2, retired);
                Assert.Equal(1, suppressed);
                Assert.Equal(1, checks);
                Assert.Equal(1, builds);
                Assert.Equal(4, route.NativeCalls);
                Assert.Empty(success.Entries);
            }
            finally
            {
                write(backend, target.Device);
                Log.Logger = original;
            }
        });
    }

    [Theory]
    [InlineData(1, "FirstReplay", "BeforeStep")]
    [InlineData(2, "BeforeStep", "BeforePublication")]
    [InlineData(3, "BeforePublication", "KernelHandoff")]
    public void GamePresentKeepsGpuTimingAfterHealthyPollsAndLogsSeparateChecks(int failAt, string previous, string failed)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var checks = 0;
            var fail = false;
            using var device = new BackendConstructionTests.NativeComObject(40);
            device.SetCallback(39, new GetDeviceRemovedReasonCallback(_ =>
                fail && ++checks == failAt ? DXGI.DXGI_ERROR_INVALID_CALL : 0));
            var write = PointerWriter(target.Backend.GetType(), "device");
            var log = new PresentObservationLog("GPU timing renderer device checks");
            using var logger = new LoggerConfiguration().WriteTo.Sink(log).CreateLogger();
            var original = Log.Logger;
            try
            {
                Log.Logger = logger;
                write(target.Backend, device.Address);
                route.Present();
                route.Present();
                var rows = CaptureOptionalWork(FrameTimingGpu.RequiredGroups, () =>
                {
                    for (var i = 0; i < 8; i++)
                        route.Present();

                    fail = true;
                    route.Present();
                }, gpuTiming: true);

                Assert.True(target.Backend.IsDeviceLost);
                Assert.Equal(failAt, checks);
                Assert.Equal(11, route.NativeCalls);
                Assert.Equal(8, rows.Count(r => r.Phase == DetailPhase.MainReplay));
                Assert.NotEmpty(FrameTimingRecorder.Instance.FrozenCapture!.Gpu!.Records);
                var native = FrameTimingRecorder.Instance.ReadSummary()!.Records.Where(r => r.Span == FrameTimingSpan.KernelNativePresent);
                Assert.Equal(9, native.Count());
                Assert.All(native, r => Assert.Null(r.NativeStatus));
                var entry = Assert.Single(log.Entries);
                Assert.Contains($"Last S_OK at {previous} (", entry);
                Assert.Contains($"at {failed} (", entry);
            }
            finally
            {
                write(target.Backend, target.Device);
                Log.Logger = original;
            }
        });
    }

    [Fact]
    public void GamePresentPollsOnlyAfterAnOuterCallWithoutAnObservedDisplayResult()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var present = route.InstallDisplayPresent();
            var checks = 0;
            using var device = new BackendConstructionTests.NativeComObject(40);
            device.SetCallback(39, new GetDeviceRemovedReasonCallback(_ => ++checks == 1 ? E.E_FAIL : 0));
            var write = PointerWriter(target.Backend.GetType(), "device");
            route.BeforeNative += () =>
            {
                if (route.NativeCalls == 1)
                    Assert.Equal(0, present(target.SwapChain, 0, 0));
                else if (route.NativeCalls == 2)
                {
                    Assert.Equal(0, present(target.SwapChain, 0, DXGI.DXGI_PRESENT_TEST));
                    route.Present();
                }
            };
            try
            {
                write(target.Backend, device.Address);
                route.Present();
                Assert.Equal(1, checks);
                route.Present();
                Assert.Equal(1, checks);
                route.Present();
                Assert.Equal(2, checks);
                Assert.Equal(4, route.NativeCalls);
                Assert.Equal(3, route.Manager.CumulativePresentCalls);
                Assert.False(target.Backend.IsDeviceLost);
            }
            finally
            {
                write(target.Backend, target.Device);
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContendedDisplayPresentChecksTheNativeResultWithoutRetryingTheDraw(bool deviceLost)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var status = deviceLost ? DXGI.DXGI_ERROR_DEVICE_REMOVED : 0;
            var present = route.InstallDisplayPresent(status);
            var checks = 0;
            using var other = new BackendConstructionTests.NativeComObject(18);
            using var device = new BackendConstructionTests.NativeComObject(40);
            device.SetCallback(39, new GetDeviceRemovedReasonCallback(_ => ++checks == 1 ? 0 : DXGI.DXGI_ERROR_DEVICE_RESET));
            var write = PointerWriter(target.Backend.GetType(), "device");
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var timedOut = false;
            var owner = new Thread(() =>
            {
                using var guard = ThreadSafety.EnterFramework();
                entered.Set();
                timedOut = !release.Wait(Limit);
            }) { IsBackground = true };
            route.BeforeNative += () =>
            {
                owner.Start();
                try
                {
                    Assert.True(entered.Wait(Limit));
                    if (deviceLost)
                    {
                        Assert.Equal(status, present(target.SwapChain, 0, DXGI.DXGI_PRESENT_TEST));
                        Assert.Equal(status, present(other.Address, 0, 0));
                        Assert.Equal(1, checks);
                    }

                    Assert.Equal(status, present(target.SwapChain, 0, 0));
                    Assert.Equal(deviceLost, target.Backend.IsDeviceLost);
                    if (deviceLost)
                        Assert.Equal(2, checks);
                }
                finally
                {
                    release.Set();
                    Assert.True(owner.Join(Limit));
                }

                if (!deviceLost)
                    Assert.Equal(status, present(target.SwapChain, 0, 0));
            };

            try
            {
                if (deviceLost)
                {
                    write(target.Backend, device.Address);
                    route.Present();
                }
                else
                {
                    CaptureOptionalWork(DetailGroup.Synchronization, route.Present);
                    var records = FrameTimingRecorder.Instance.FrozenCapture!.Summary.Records;
                    var delivery = Assert.Single(records, row => row.Span == FrameTimingSpan.MainDelivery);
                    var contention = Assert.Single(records, row => row.Span == FrameTimingSpan.MainContention);
                    var repeat = Assert.Single(records, row => row.Span == FrameTimingSpan.MainAmbiguousRepeat);
                    Assert.Equal(delivery.OperationId, contention.OperationId);
                    Assert.NotEqual(delivery.OperationId, repeat.OperationId);
                    Assert.DoesNotContain(records, row => row.Span is FrameTimingSpan.MainReadyAttempt or FrameTimingSpan.MainReplay);
                    Assert.Equal(2, records.Count(row => row.Span == FrameTimingSpan.DxgiNativePresent && row.NativeStatus == 0));
                }

                Assert.Equal(1, route.NativeCalls);
                Assert.False(timedOut);
            }
            finally
            {
                write(target.Backend, target.Device);
            }
        });
    }

    [Fact]
    public void HealthyBeforeStepPollDoesNotAllocate()
    {
        var output = TestContext.Current.TestOutputHelper;
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            var backend = target.Backend;
            const int batch = 4096;
            var samples = new double[31];
            Poll();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < samples.Length; i++)
                samples[i] = Poll();

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Array.Sort(samples);
            output?.WriteLine($"WARP BeforeStep median {samples[samples.Length / 2]:F1} ns per check, {allocated} bytes allocated.");
            Assert.Equal(0, allocated);
            Assert.False(backend.IsDeviceLost);

            double Poll()
            {
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < batch; i++)
                    backend.ObserveBeforeStep(null);
                return Stopwatch.GetElapsedTime(start).TotalNanoseconds / batch;
            }
        });
    }
}
