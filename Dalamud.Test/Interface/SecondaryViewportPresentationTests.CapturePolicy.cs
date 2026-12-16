using System;
using System.Linq;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Utility.Timing;

using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
#if DEBUG
    [InlineData(false, true)]
    [InlineData(true, true)]
#endif
    public void GameThreadCallbackCapturePreservesNvPresentProtectionPolicy(bool nvPresent, bool forceCapture)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            // The fixture bypasses backend construction. Supply its per-instance settings and WARP context gate.
            SetField(backend, "enableMultithreadProtection", nvPresent);
#if DEBUG
            SetField(backend, "forceGameThreadCallbackCapture", forceCapture);
#endif
            var context = ReadComPointer(backend.Renderer, "context");
            var iid = IID.IID_ID3D11Multithread;
            var setGate = PointerWriter(backend.GetType(), "deviceMultithread");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(context, in iid, out var gate));
            setGate(backend, gate);

            var capture = nvPresent || forceCapture;
            var calls = 0;
            DrawCallback draw = (_, _) => calls++;
            backend.BuildUi += () => AddCallback(
                NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())),
                Marshal.GetFunctionPointerForDelegate(draw),
                1);

            var rows = CaptureOptionalWork(DetailGroup.Renderer | DetailGroup.Synchronization, () =>
            {
                backend.Step();
                Assert.Equal(capture ? 1 : 0, calls);
                backend.Render();
                backend.Render();
            });
            GC.KeepAlive(draw);

            Assert.Equal(capture ? 1 : 2, calls);
            var callbacks = rows.Where(row => row.Phase == DetailPhase.CustomCallback).ToArray();
            Assert.Equal(calls, callbacks.Length);
            Assert.All(callbacks, row => Assert.Equal(capture ? DetailPass.CaptureWhole : DetailPass.Direct, row.Pass));
            Assert.Equal(capture ? 2 : 0, rows.Count(row => row.Phase == DetailPhase.CompositeLayer));

            var protection = rows.Where(row => row.Phase == DetailPhase.DeviceProtection).ToArray();
            Assert.Equal(3, protection.Length);
            Assert.All(protection, row => Assert.Equal(nvPresent ? DetailResult.Completed : DetailResult.Bypassed, row.Result));
        });
    }
}
