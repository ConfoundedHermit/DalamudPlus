using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dalamud.Configuration.Internal;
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
            using var fixture = new BackendFixture();
            using var hooks = new InterfaceShutdownTests.ShutdownFixture();
            using var presentation = new PresentationTestFixture(manager: hooks.Manager);
            var backend = fixture.Backend;
            var device = ReadComPointer(backend.Renderer, "device");
            Marshal.AddRef(device);
            PointerWriter(backend.GetType(), "device")(backend, device);
            var configuration = (DalamudConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(DalamudConfiguration));
            configuration.IsDisableViewport = true;
            SetField(hooks.Manager, "dalamudConfiguration", configuration);
            SetField(hooks.Manager, "backend", backend);
            SetField(hooks.Manager, "runAfterImGuiRender", new ConcurrentQueue<Action>());

            var calls = 0;
            void Install(int status, Action? original = null) => hooks.InstallHook(
                "dxgiSwapChainPresentHook", "dxgiSwapChainPresentFallback",
                original ?? (() => calls++), () => Assert.Fail("Unexpected fallback."), status);
            var present = hooks.BindDetour<Func<nint, uint, uint, int>>("DxgiSwapChainPresentDetour");
            Install(0);
            Assert.Equal(0, present(presentation.SwapChain, 0, 0));
            using (backend.BeginResize())
                Assert.Equal(0, present(presentation.SwapChain, 0, 0));

            // Simulate confirmed loss while keeping the real WARP device healthy for the fresh removal query.
            SetField(backend, "rendererRemovalReason", DXGI.DXGI_ERROR_DEVICE_REMOVED);
            Assert.Equal(0, present(presentation.SwapChain, 0, DXGI.DXGI_PRESENT_TEST));
            Assert.Equal(0, present(presentation.ForeignSwapChain, 0, 0));
            Install(DXGI.DXGI_STATUS_OCCLUDED);
            Assert.Equal(DXGI.DXGI_STATUS_OCCLUDED, present(presentation.SwapChain, 0, 0));
            var error = new InvalidOperationException();
            Install(0, () => throw error);
            Assert.Same(error, Assert.Throws<InvalidOperationException>(() => present(presentation.SwapChain, 0, 0)));
            Assert.Equal(0, presentation.ConstructorCalls);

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

            Install(0);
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
            Assert.Equal(1, deviceCalls + presentation.ConstructorCalls);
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
