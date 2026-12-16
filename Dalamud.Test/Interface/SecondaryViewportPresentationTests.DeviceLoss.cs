using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.TextureWraps.Internal;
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

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDeviceRemovedReasonCallback(nint self);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void CallbackDeviceLossRequiresGpuTimingAndAHealthyEntry(bool gpuTiming, bool alreadyLost)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "enableMultithreadProtection", true);
            var calls = 0;
            DrawCallback draw = (_, _) => calls++;
            var address = Marshal.GetFunctionPointerForDelegate(draw);
            backend.BuildUi += () =>
            {
                var list = NativeAddress(ImGui.GetBackgroundDrawList(ImGui.GetMainViewport()));
                AddCallback(list, address, 1);
                AddCallback(list, address, 2);
            };

            var renderer = backend.Renderer;
            var original = ReadComPointer(renderer, "device");
            var write = PointerWriter(renderer.GetType(), "device");
            var checks = 0;
            GetDeviceRemovedReasonCallback reason = _ =>
            {
                checks++;
                return alreadyLost || calls > 0 ? DXGI.DXGI_ERROR_DEVICE_REMOVED : 0;
            };
            var device = CreateDeviceWithRemovalReason(reason);
            var rows = CaptureOptionalWork(FrameTimingGpu.RequiredGroups, () =>
            {
                // Prime the callback layer and the GPU query pool on the real WARP device.
                backend.Step();
                backend.Step();
                calls = 0;
                try
                {
                    write(renderer, Marshal.UnsafeAddrOfPinnedArrayElement(device, 0));
                    backend.Step();
                }
                finally
                {
                    write(renderer, original);
                    GC.KeepAlive(device);
                    GC.KeepAlive(reason);
                }

                backend.Render();
                backend.Render();
            }, gpuTiming: gpuTiming);

            Assert.Equal(2, calls);
            Assert.Equal(!gpuTiming ? 0 : alreadyLost ? 1 : 2, checks);
            var callbacks = rows.Where(x => x.Phase == DetailPhase.CustomCallback).OrderBy(x => x.Id).ToArray();
            Assert.Equal(6, callbacks.Length);
            Assert.All(callbacks, x => Assert.True(x is { Result: DetailResult.Completed, Count: 1, Owner: 0 }));
            var expected = gpuTiming && !alreadyLost ? DXGI.DXGI_ERROR_DEVICE_REMOVED : 0;
            Assert.Equal([0, 0, 0, 0, expected, 0], callbacks.Select(x => x.Value));

            var capture = FrameTimingRecorder.Instance.FrozenCapture!;
            if (gpuTiming)
            {
                // A subsequent capture must not resume profiling the lost device.
                CaptureOptionalWork(FrameTimingGpu.RequiredGroups, () =>
                {
                    for (var i = 0; i < 16; i++)
                        backend.Step();
                }, gpuTiming: true);
                Assert.Empty(FrameTimingRecorder.Instance.FrozenCapture!.Gpu!.Records);
            }

            GC.KeepAlive(draw);
            if (expected == 0)
            {
                Assert.Null(capture.DetailView!.CallbackDeviceLoss);
                return;
            }

            Assert.Equal(callbacks[4], capture.DetailView!.CallbackDeviceLoss);
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".frametime");
            try
            {
                FrameTimingCaptureFile.Write(path, capture, sanitize: true);
                var saved = FrameTimingCaptureComparison.Inspect(path, TestContext.Current.CancellationToken).Metadata;
                Assert.True(saved.IsSanitized);
                var loss = Assert.IsType<DetailRecord>(saved.Details!.CallbackDeviceLoss);
                Assert.Equal(expected, loss.Value);
                Assert.Equal(callbacks[4].Ordinal, loss.Ordinal);
                Assert.Equal(DetailPass.CaptureWhole, loss.Pass);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ConfirmedDeviceLossStopsOverlayButPreservesPresentationAndRetirement(bool wrapperFailsFirst, bool lossDuringStep)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var hooks = new InterfaceShutdownTests.ShutdownFixture();
            using var presentation = new PresentationTestFixture(manager: hooks.Manager);
            var backend = fixture.Backend;
            var configuration = (DalamudConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(DalamudConfiguration));
            configuration.IsDisableViewport = true;
            SetField(hooks.Manager, "dalamudConfiguration", configuration);
            SetField(hooks.Manager, "backend", backend);
            SetField(hooks.Manager, "runAfterImGuiRender", new ConcurrentQueue<Action>());
            SetField(hooks.Manager, "pendingRetireQueue", new ConcurrentQueue<InterfaceManager.Retirement>());
            SetField(hooks.Manager, "frameRetireActions", new List<InterfaceManager.Retirement>());
            SetField(hooks.Manager, "lastWantCapture", true);
            backend.PostCopy += hooks.BindDetour<Action>("PostImGuiCopy");
            backend.RendererDeviceLost += hooks.BindDetour<Action<int>>("OnRendererDeviceLost");
            var suppressed = 0;
            hooks.Manager.DrawSuppressed += () => suppressed++;
            var calls = 0;
            hooks.InstallHook(
                "dxgiSwapChainPresentHook", "dxgiSwapChainPresentFallback", () => calls++,
                () => throw new InvalidOperationException(), DXGI.DXGI_ERROR_DEVICE_REMOVED);
            var present = hooks.BindDetour<Func<nint, uint, uint, int>>("DxgiSwapChainPresentDetour");

            // Only substitute the backend's removal query, leaving the renderer and its context on WARP.
            var queries = 0;
            GetDeviceRemovedReasonCallback reason = _ => ++queries == 1 && wrapperFailsFirst ? 0 : DXGI.DXGI_ERROR_DEVICE_REMOVED;
            var device = CreateDeviceWithRemovalReason(reason);
            var write = PointerWriter(backend.GetType(), "device");
            backend.Step();
            try
            {
                write(backend, Marshal.UnsafeAddrOfPinnedArrayElement(device, 0));
                if (wrapperFailsFirst)
                {
                    Assert.Equal(DXGI.DXGI_ERROR_DEVICE_REMOVED, present(presentation.SwapChain, 0, 0));
                    Assert.False(backend.IsDeviceLost);
                }

                if (lossDuringStep)
                {
                    backend.NewRenderFrame += () => throw new COMException("Device reset", DXGI.DXGI_ERROR_DEVICE_RESET);
                    Assert.Throws<COMException>(() => backend.Step());
                }
                else
                {
                    Assert.Equal(DXGI.DXGI_ERROR_DEVICE_REMOVED, present(presentation.SwapChain, 0, 0));
                }

                Assert.True(backend.IsDeviceLost);
                Assert.Equal(0, suppressed);

                var builds = 0;
                backend.BuildUi += () => builds++;
                var retired = 0;
                hooks.Manager.DeferUntilFrameRetired(() => retired++);
                Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
                Assert.False(backend.TryReadViewportBackBuffer(1, _ => Assert.Fail("Read after device loss.")));
                AssertViewportCaptureStops(hooks.Manager);
                Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
                Assert.Equal(0, retired);
                Assert.False((bool)hooks.GetField("lastWantCapture")!);
                Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
                Assert.Equal(1, retired);
                Assert.Equal(1, suppressed);
                Assert.Equal(0, builds);

                var before = hooks.Manager.RunBeforeImGuiRender(() => { });
                var after = hooks.Manager.RunAfterImGuiRender(() => { });
                Assert.Equal(DXGI.DXGI_ERROR_DEVICE_REMOVED, present(presentation.SwapChain, 0, 0));
                Assert.True(before.IsCompletedSuccessfully && after.IsCompletedSuccessfully);
                Assert.Equal(1 + (wrapperFailsFirst ? 1 : 0) + (lossDuringStep ? 0 : 1), calls);
                Assert.Equal(wrapperFailsFirst ? 2 : 1, queries);
                Assert.Equal(1, presentation.ConstructorCalls);
            }
            finally
            {
                write(backend, 0);
                GC.KeepAlive(device);
                GC.KeepAlive(reason);
            }
        });
    }

    private static void AssertViewportCaptureStops(InterfaceManager manager)
    {
        var service = typeof(Service<InterfaceManager>).GetField("instanceTcs", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = service.GetValue(null);
        try
        {
            var source = new TaskCompletionSource<InterfaceManager>();
            source.SetResult(manager);
            service.SetValue(null, source);
            using var texture = new ViewportTextureWrap(new() { ViewportId = 1, AutoUpdate = true }, null, null, default);
            typeof(ViewportTextureWrap).GetMethod("Update", PrivateInstance)!.CreateDelegate<Action>(texture)();
            Assert.True(texture.FirstUpdateTask.IsFaulted);
            Assert.IsType<InvalidOperationException>(texture.FirstUpdateTask.Exception!.InnerException);
        }
        finally
        {
            service.SetValue(null, previous);
        }
    }

    private static nint[] CreateDeviceWithRemovalReason(GetDeviceRemovedReasonCallback reason)
    {
        var device = GC.AllocateArray<nint>(41, pinned: true);
        device[0] = Marshal.UnsafeAddrOfPinnedArrayElement(device, 1);
        device[1 + 39] = Marshal.GetFunctionPointerForDelegate(reason); // ID3D11Device::GetDeviceRemovedReason
        return device;
    }
}
