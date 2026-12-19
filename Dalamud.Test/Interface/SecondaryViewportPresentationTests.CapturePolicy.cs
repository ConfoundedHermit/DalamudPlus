using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Interface.Textures;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void CallbackCaptureIsIndependentOfProtection(bool protect, bool capture)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            // The fixture bypasses backend construction. Supply its per-instance settings and WARP context gate.
            SetField(backend, "enableMultithreadProtection", protect);
            SetField(backend, "forceGameThreadCallbackCapture", capture);
            var context = ReadComPointer(backend.Renderer, "context");
            var iid = IID.IID_ID3D11Multithread;
            var setGate = PointerWriter(backend.GetType(), "deviceMultithread");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(context, in iid, out var gate));
            setGate(backend, gate);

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
            Assert.All(protection, row => Assert.Equal(protect ? DetailResult.Completed : DetailResult.Bypassed, row.Result));
        });
    }

    [Theory]
    [InlineData("Detected", true)]
    [InlineData("NotDetected", false)]
    [InlineData("Unknown", false)]
    public void ProtectionPolicyCoversEachInspectionResult(string detection, bool expected)
    {
        var participation = Enum.Parse<NvPresentDetector.DetectionResult>(detection);
        Assert.Equal(expected, InterfaceManager.ShouldRequestMultithreadProtection(participation));
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var backend = target.Backend;
            route.Manager.SetNvPresentParticipation(NvPresentDetector.DetectionResult.Detected);
            backend.Render(default);
            Assert.True(backend.MultithreadProtected);

            // Replacing the chain keeps the device. Only middleware changes its shared state here.
            route.Manager.SetNvPresentParticipation(participation);
            Assert.True(backend.MultithreadProtected);
            var gate = ReadComPointer(backend, "deviceMultithread");
            ComMethod<SetProtection>(gate, 5)(gate, 0);
            backend.Render(default);
            Assert.Equal(expected, backend.MultithreadProtected);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void GameCallbackAndProtectionOverridesAreIndependentAndDebugOnly(bool bypass, bool forceCapture)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(createBackend: false);
            const string Bypass = "DALAMUD_BYPASS_D3D11_MULTITHREAD_PROTECTION";
            const string Capture = "DALAMUD_FORCE_GAME_THREAD_CALLBACK_CAPTURE";
            var previousBypass = Environment.GetEnvironmentVariable(Bypass);
            var previousCapture = Environment.GetEnvironmentVariable(Capture);
            try
            {
                Environment.SetEnvironmentVariable(Bypass, bypass ? "1" : null);
                Environment.SetEnvironmentVariable(Capture, forceCapture ? "1" : null);
                target.CreateBackend(protection: true);
            }
            finally
            {
                Environment.SetEnvironmentVariable(Bypass, previousBypass);
                Environment.SetEnvironmentVariable(Capture, previousCapture);
            }

#if !DEBUG
            bypass = forceCapture = false;
#endif
            var backend = target.Backend;
            Assert.Equal(!bypass, backend.MultithreadProtected);
            using var route = new GameRouteFixture(target);
            var calls = 0;
            DrawCallback draw = (_, _) => calls++;
            var red = backend.Renderer.CreateTexture2D([255, 0, 0, 255], RawImageSpecification.Rgba32(1, 1), false, false, false);
            try
            {
                backend.BuildUi += () =>
                {
                    var viewport = ImGui.GetMainViewport();
                    var list = ImGui.GetForegroundDrawList(viewport);
                    list.AddImage(red.Handle, viewport.Pos, viewport.Pos + new Vector2(16));
                    AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(draw), 1);
                };
                // A later route refresh must respect the same bypass as construction.
                backend.SetMultithreadProtectionRequest(true);
                var beforeDraw = route.Manager.RunBeforeImGuiRender(() => calls);
                target.ClearGameTarget(Vector4.Zero);
                var rows = CaptureOptionalWork(DetailGroup.Renderer | DetailGroup.Synchronization, route.Present);
                Assert.True(beforeDraw.IsCompletedSuccessfully);
                Assert.Equal(forceCapture ? 1 : 0, beforeDraw.Result);
                Assert.Equal(1, calls);
                Assert.Equal(0xff0000ffu, target.ReadGamePixel());
                Assert.Equal(!bypass, backend.MultithreadProtected);
                Assert.Equal(forceCapture ? DetailPass.CaptureWhole : DetailPass.Direct,
                             Assert.Single(rows, r => r.Phase == DetailPhase.CustomCallback).Pass);
                Assert.Equal(2, rows.Count(r => r.Phase == DetailPhase.DeviceHold && r.Result == DetailResult.Completed));
                Assert.Equal(2, rows.Count(r => r.Phase == DetailPhase.DeviceProtection &&
                                               r.Result == (bypass ? DetailResult.Bypassed : DetailResult.Completed)));
            }
            finally
            {
                ((IDeferredDisposable)red).RealDispose();
                GC.KeepAlive(draw);
            }
        });
    }
}
