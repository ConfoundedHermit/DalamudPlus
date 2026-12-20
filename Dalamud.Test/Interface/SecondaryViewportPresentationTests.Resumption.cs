using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

using Dalamud.Utility.Timing;

using Serilog;
using Serilog.Core;
using Serilog.Events;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuspendedRendererReportsOnlyTheFirstSuccessfulDisplayPresent(bool deviceAvailable)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var presentation = new PresentationTestFixture();
            using var route = new GameRouteFixture(target);
            var backend = target.Backend;
            var device = target.Device;
            var calls = 0;
            var present = route.InstallDisplayPresent(0, presentation.SwapChain, () => calls++);
            route.BeforeNative += () => Assert.Equal(0, present(presentation.SwapChain, 0, 0));
            route.Present();
            Assert.Equal(1, route.Manager.CumulativePresentCalls);
            using (backend.BeginResize())
                Assert.Equal(0, present(presentation.SwapChain, 0, 0));

            // Simulate confirmed loss while keeping the real WARP device healthy for the fresh removal query.
            backend.ReportDeviceFailure(DXGI.DXGI_ERROR_DEVICE_REMOVED);
            Assert.Equal(0, present(presentation.SwapChain, 0, DXGI.DXGI_PRESENT_TEST));
            Assert.Equal(0, present(presentation.ForeignSwapChain, 0, 0));
            route.SetDisplayPresentResult(DXGI.DXGI_STATUS_OCCLUDED, () => calls++);
            Assert.Equal(DXGI.DXGI_STATUS_OCCLUDED, present(presentation.SwapChain, 0, 0));
            var error = new InvalidOperationException();
            route.SetDisplayPresentResult(0, () => throw error);
            Assert.Same(error, Assert.Throws<InvalidOperationException>(() => present(presentation.SwapChain, 0, 0)));
            Assert.Equal(0, presentation.GetDeviceCalls);

            var deviceCalls = 0;
            GetDeviceCallback getDevice = (nint _, nint _, out nint result) =>
            {
                deviceCalls++;
                result = device;
                Marshal.AddRef(result);
                return 0;
            };
            if (deviceAvailable)
                Marshal.WriteIntPtr(Marshal.ReadIntPtr(presentation.SwapChain), 7 * nint.Size, Marshal.GetFunctionPointerForDelegate(getDevice));

            route.SetDisplayPresentResult(0, () => calls++);
            var log = new PresentObservationLog();
            using var capture = new LoggerConfiguration().WriteTo.Sink(log).CreateLogger();
            var previous = Log.Logger;
            var references = Marshal.AddRef(device);
            try
            {
                Log.Logger = capture;
                Assert.Equal(0, present(presentation.SwapChain, 0, 0));
                Assert.Equal(0, present(presentation.SwapChain, 0, 0));
            }
            finally
            {
                Log.Logger = previous;
                GC.KeepAlive(getDevice);
                Assert.Equal(references - 1, Marshal.Release(device));
            }

            Assert.Equal(7, calls);
            Assert.Equal(1, deviceCalls + presentation.GetDeviceCalls);
            var entry = Assert.Single(log.Entries);
            Assert.Contains(deviceAvailable ? "same COM device True" : "same COM device unknown", entry);
            Assert.Contains(deviceAvailable ? "removal reason 0x00000000" : "removal reason unknown", entry);
            Assert.True(backend.IsDeviceLost);
            Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
        });
    }

    private sealed class PresentObservationLog(string prefix = "Display Present returned S_OK") : ILogEventSink
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.MessageTemplate.Text.StartsWith(prefix, StringComparison.Ordinal))
                this.Entries.Enqueue(logEvent.RenderMessage());
        }
    }
}
