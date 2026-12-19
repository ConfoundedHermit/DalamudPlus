using System;
using System.Linq;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Utility.Timing;

using Serilog;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false, 1, null, null)]
    [InlineData(true, 0, null, null)]
    [InlineData(true, 1, "CallbackReturn", "CaptureComplete")]
    [InlineData(true, 2, "CaptureComplete", "BeforePublication")]
    [InlineData(true, 3, "BeforePublication", "KernelHandoff")]
    [InlineData(true, 4, "KernelHandoff", "FirstReplay")]
    [InlineData(true, 2, "CaptureComplete", "BeforePublication", unchecked((int)0x80004005))]
    public void GpuDeviceChecksBoundLossAndPreserveRetirement(
        bool enabled, int failAt, string? previous, string? failed, int reason = DXGI.DXGI_ERROR_DEVICE_REMOVED)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "forceGameThreadCallbackCapture", true);
            var calls = 0;
            var retired = 0;
            DrawCallback draw = (_, _) => calls++;
            backend.BuildUi += () => AddCallback(
                NativeAddress(ImGui.GetBackgroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(draw), 1);
            backend.PostCopy += () => retired++;

            // The renderer, callback and state restore use WARP. Inject only the backend's
            // device query, with loss first visible at a selected observation boundary.
            var checks = 0;
            GetDeviceRemovedReasonCallback query = _ => ++checks == failAt ? reason : 0;
            var device = CreateDeviceWithRemovalReason(query);
            var write = PointerWriter(backend.GetType(), "device");
            var log = new PresentObservationLog("GPU timing renderer device checks");
            using var logger = new LoggerConfiguration().WriteTo.Sink(log).CreateLogger();
            var original = Log.Logger;
            try
            {
                Log.Logger = logger;
                write(backend, Marshal.UnsafeAddrOfPinnedArrayElement(device, 0));
                var rows = CaptureOptionalWork(FrameTimingGpu.RequiredGroups, () =>
                {
                    backend.Step();
                    backend.Render();
                    backend.Render();
                }, gpuTiming: enabled);

                // A failed diagnostic alone must not suspend the device. Only a recognized
                // removal reason ends submission. Healthy frames check the first replay once.
                var suspended = failed is not null && reason == DXGI.DXGI_ERROR_DEVICE_REMOVED;
                Assert.Equal(suspended ? failAt : enabled ? 4 : 0, checks);
                Assert.Equal(1, calls);
                Assert.Equal(1, retired);
                Assert.Equal(suspended, backend.IsDeviceLost);
                Assert.Equal(!suspended || failAt >= 3, rows.Any(r => r.Phase == DetailPhase.Publication));
                Assert.Equal(suspended ? 0 : 2, rows.Count(r => r.Phase == DetailPhase.MainReplay));
                if (failed is null)
                {
                    Assert.Empty(log.Entries);
                    return;
                }

                var entry = Assert.Single(log.Entries);
                Assert.Contains($"Last S_OK at {previous} (", entry);
                Assert.Contains($"first failure 0x{reason:X8} at {failed} (", entry);
                if (!suspended)
                    return;

                Assert.All(rows.Where(r => r.Phase == DetailPhase.MainRender), r => Assert.Equal(DetailResult.Suspended, r.Result));
                Assert.False(backend.TryReadViewportBackBuffer(1, _ => Assert.Fail("Unexpected device access.")));
            }
            finally
            {
                write(backend, 0);
                Log.Logger = original;
                GC.KeepAlive(device);
                GC.KeepAlive(query);
                GC.KeepAlive(draw);
            }
        });
    }
}
