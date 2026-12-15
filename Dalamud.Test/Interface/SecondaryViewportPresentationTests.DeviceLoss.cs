using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBufferCallback(nint self, uint index, nint iid, out nint buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDeviceCallback(nint self, nint iid, out nint device);

    [Fact]
    public void ReplayRetriesBlurAllocationAfterDeviceLossOnTheSameSnapshot()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "enableMultithreadProtection", true);
            // Prime the main render target before substituting the texture allocator.
            backend.Step();
            backend.Render();

            var calls = 0;
            DrawCallback draw = (_, _) => fixture.ClearBoundTarget(
                ++calls == 1 ? new Vector4(0.5f, 0, 0, 0.5f) : new Vector4(0, 0.5f, 0, 0.5f));
            var blur = GC.AllocateArray<BlurCallbackData>(1, pinned: true);
            backend.BuildUi += () =>
            {
                var list = NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport()));
                AddCallback(list, Marshal.GetFunctionPointerForDelegate(draw), 1);
                AddCallback(list, (nint)CustomImDrawCallbackEnum.Blur, Marshal.UnsafeAddrOfPinnedArrayElement(blur, 0));
                AddCallback(list, Marshal.GetFunctionPointerForDelegate(draw), 2);
            };
            backend.Step();
            Assert.Equal(2, calls);

            var renderer = backend.Renderer;
            var original = ReadComPointer(renderer, "device");
            var write = PointerWriter(renderer.GetType(), "device");
            var width = 0;
            PipelineState.CreateTextureCallback fail = (nint _, ref D3D11_TEXTURE2D_DESC desc, nint _, out nint texture) =>
            {
                width = (int)desc.Width;
                texture = 0;
                return DXGI.DXGI_ERROR_DEVICE_REMOVED;
            };
            var device = GC.AllocateArray<nint>(7, pinned: true);
            device[0] = Marshal.UnsafeAddrOfPinnedArrayElement(device, 1);
            device[1 + 5] = Marshal.GetFunctionPointerForDelegate(fail);
            try
            {
                write(renderer, Marshal.UnsafeAddrOfPinnedArrayElement(device, 0));
                Assert.Equal(FrameTimingOutcome.Failed, backend.Render(default));
            }
            finally
            {
                write(renderer, original);
                GC.KeepAlive(device);
                GC.KeepAlive(fail);
            }

            // Do not let a broken cache pass a null destination to native CopyResource.
            Assert.True(width > 0);
            Assert.NotEqual(width, (int)typeof(Dx11Renderer).GetField("blurTexWidth", PrivateInstance)!.GetValue(renderer)!);
            Assert.Equal(0xff008040u, fixture.RenderPixel(Vector4.Zero));
            Assert.Equal(2, calls);
            GC.KeepAlive(draw);
            GC.KeepAlive(blur);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisplayDeviceLossPreservesReplayOutcomeAndForwardsOriginalPresent(bool replayFails)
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
            var after = new ConcurrentQueue<Action>();
            SetField(hooks.Manager, "runAfterImGuiRender", after);
            var calls = 0;
            hooks.InstallHook(
                "dxgiSwapChainPresentHook", "dxgiSwapChainPresentFallback", () => calls++,
                () => throw new InvalidOperationException(), DXGI.DXGI_ERROR_DEVICE_REMOVED);
            var present = hooks.BindDetour<Func<nint, uint, uint, int>>("DxgiSwapChainPresentDetour");

            // A display failure can follow a successful replay or a separate GetBuffer failure.
            backend.Step();
            var viewport = typeof(Dx11Renderer).GetField("mainViewport", PrivateInstance)!.GetValue(backend.Renderer)!;
            var original = ReadComPointer(viewport, "swapChain");
            var write = PointerWriter(viewport.GetType(), "swapChain");
            var chain = GC.AllocateArray<nint>(11, pinned: true);
            GetBufferCallback getBuffer = (nint _, uint _, nint _, out nint buffer) =>
            {
                buffer = 0;
                return DXGI.DXGI_ERROR_DEVICE_RESET;
            };
            chain[0] = Marshal.UnsafeAddrOfPinnedArrayElement(chain, 1);
            chain[1 + 9] = Marshal.GetFunctionPointerForDelegate(getBuffer);
            var deviceCalls = 0;
            GetDeviceCallback getDevice = (nint _, nint _, out nint result) =>
            {
                deviceCalls++;
                result = device;
                Marshal.AddRef(result);
                return 0;
            };

            var recorder = FrameTimingRecorder.Instance;
            Assert.True(recorder.SetEnabled(true));
            try
            {
                if (replayFails)
                    write(viewport, Marshal.UnsafeAddrOfPinnedArrayElement(chain, 0));
                else
                    Marshal.WriteIntPtr(Marshal.ReadIntPtr(presentation.SwapChain), 7 * nint.Size, Marshal.GetFunctionPointerForDelegate(getDevice));

                Assert.Equal(DXGI.DXGI_ERROR_DEVICE_REMOVED, present(presentation.SwapChain, 0, DXGI.DXGI_PRESENT_TEST));
                Assert.Equal(DXGI.DXGI_ERROR_DEVICE_REMOVED, present(presentation.ForeignSwapChain, 0, 0));
                Assert.Equal(0, deviceCalls + presentation.ConstructorCalls);

                var drained = 0;
                for (var i = 0; i < 2; i++)
                {
                    after.Enqueue(() => drained++);
                    Assert.Equal(DXGI.DXGI_ERROR_DEVICE_REMOVED, present(presentation.SwapChain, 0, 0));
                }

                Assert.Equal(4, calls);
                Assert.Equal(2, drained);
                // Only the first display failure looks up the device, even when GetDevice fails.
                Assert.Equal(1, deviceCalls + presentation.ConstructorCalls);
                var records = recorder.ReadSummary()!.Records;
                var renders = records.Where(x => x.Span == FrameTimingSpan.MainRender).ToArray();
                Assert.Equal(2, renders.Length);
                Assert.All(renders, x =>
                {
                    Assert.Equal(replayFails ? FrameTimingOutcome.Failed : FrameTimingOutcome.Completed, x.Outcome);
                    Assert.Equal(replayFails ? DXGI.DXGI_ERROR_DEVICE_RESET : (int?)null, x.NativeStatus);
                });
                Assert.Equal(2, records.Count(x => x is
                {
                    Span: FrameTimingSpan.DxgiNativePresent, Target: FrameTimingTarget.Display,
                    Outcome: FrameTimingOutcome.Failed, NativeStatus: DXGI.DXGI_ERROR_DEVICE_REMOVED,
                }));
            }
            finally
            {
                write(viewport, original);
                recorder.SetEnabled(false);
                GC.KeepAlive(chain);
                GC.KeepAlive(getBuffer);
                GC.KeepAlive(getDevice);
            }

            // A later capture can still observe replay, but must not start GPU queries
            // on a device that reported loss before GPU timing was enabled.
            CaptureOptionalWork(FrameTimingGpu.RequiredGroups, () =>
            {
                backend.Step();
                Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));
            }, gpuTiming: true);
            Assert.Empty(recorder.FrozenCapture!.Gpu!.Records);
        });
    }
}
