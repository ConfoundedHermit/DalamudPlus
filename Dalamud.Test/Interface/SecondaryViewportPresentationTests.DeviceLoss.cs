using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend;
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
    [InlineData(false, false, DXGI.DXGI_ERROR_DEVICE_REMOVED, 0, 2)]
    [InlineData(true, false, DXGI.DXGI_ERROR_DEVICE_REMOVED, 0, 2)]
    [InlineData(false, true, 0, 0, 2)]
    [InlineData(true, true, 0, 0, 2)]
    [InlineData(false, true, DXGI.DXGI_ERROR_DEVICE_REMOVED, 0, 0)]
    [InlineData(true, true, DXGI.DXGI_ERROR_INVALID_CALL, 0, 0)]
    [InlineData(false, true, 0, DXGI.DXGI_ERROR_INVALID_CALL, 1)]
    [InlineData(true, true, 0, DXGI.DXGI_ERROR_DEVICE_REMOVED, 1)]
    [InlineData(true, true, 0, DXGI.DXGI_ERROR_DEVICE_RESET, 1, true)]
    [InlineData(false, true, unchecked((int)0x80004005), 0, 2)]
    [InlineData(true, true, 0, unchecked((int)0x80004005), 2)]
    [InlineData(false, true, unchecked((int)0x80004005), DXGI.DXGI_ERROR_DEVICE_REMOVED, 1)]
    public void CallbackDeviceLossStopsThePassAndRequiresHealthyEntryForAttribution(
        bool captureCallbacks, bool gpuTiming, int entry, int returned, int expectedCalls, bool segmented = false)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var pipeline = fixture.BindPipelineState();
            var backend = fixture.Backend;
            SetField(backend, "forceGameThreadCallbackCapture", captureCallbacks);
            var calls = 0;
            DrawCallback draw = (_, _) => calls++;
            var address = Marshal.GetFunctionPointerForDelegate(draw);
            var blur = GC.AllocateArray<BlurCallbackData>(1, pinned: true);
            backend.BuildUi += () =>
            {
                var list = NativeAddress(ImGui.GetBackgroundDrawList(ImGui.GetMainViewport()));
                AddCallback(list, address, 1);
                if (segmented)
                    AddCallback(list, (nint)CustomImDrawCallbackEnum.Blur, Marshal.UnsafeAddrOfPinnedArrayElement(blur, 0));
                AddCallback(list, address, 2);
            };

            var renderer = backend.Renderer;
            var original = ReadComPointer(renderer, "device");
            var write = PointerWriter(renderer.GetType(), "device");
            var checks = 0;
            GetDeviceRemovedReasonCallback reason = _ => ++checks % 2 != 0 ? entry : returned;
            var device = CreateDeviceWithRemovalReason(reason);
            var retired = 0;
            var lost = expectedCalls < 2;
            var rows = CaptureOptionalWork(FrameTimingGpu.RequiredGroups | DetailGroup.Secondary, () =>
            {
                // Prime the real WARP views, buffers and query pool before substituting just the removal check.
                for (var i = 0; i < 2; i++)
                {
                    backend.Step();
                    if (!captureCallbacks)
                        backend.Render();
                }

                calls = 0;
                backend.PostCopy += () => retired++;
                try
                {
                    write(renderer, Marshal.UnsafeAddrOfPinnedArrayElement(device, 0));
                    backend.Step();
                    if (!captureCallbacks)
                        backend.Render();
                }
                finally
                {
                    write(renderer, original);
                    GC.KeepAlive(device);
                    GC.KeepAlive(reason);
                }

                pipeline.AssertRestored();
                Assert.False(backend.IsSnapshotLockHeld);
                Assert.Equal(lost, backend.IsDeviceLost);
                Assert.Equal(1, retired);
                if (lost)
                    Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
            }, gpuTiming: gpuTiming);

            GC.KeepAlive(draw);
            GC.KeepAlive(blur);
            Assert.Equal(expectedCalls, calls);
            Assert.Equal(!gpuTiming ? 0 : expectedCalls == 0 ? 1 : 2 * expectedCalls, checks);
            var callbacks = rows.Where(x => x.Phase == DetailPhase.CustomCallback).OrderBy(x => x.Id).Skip(4).ToArray();
            Assert.Equal(lost ? 1 : 2, callbacks.Length);
            var pass = !captureCallbacks ? DetailPass.Direct : segmented ? DetailPass.CaptureSegmented : DetailPass.CaptureWhole;
            var attributed = expectedCalls == 1 && entry == 0;
            var result = lost && !attributed ? DetailResult.Suspended : DetailResult.Completed;
            Assert.All(callbacks, row =>
            {
                Assert.Equal(pass, row.Pass);
                Assert.Equal(result, row.Result);
                Assert.Equal(expectedCalls == 0 ? 0 : 1, row.Count);
                Assert.Equal(!lost ? 0 : expectedCalls == 0 ? entry : returned, row.Value);
            });

            var capture = FrameTimingRecorder.Instance.FrozenCapture!;
            if (lost)
            {
                Assert.DoesNotContain(rows, row => row.Id > callbacks[0].Id &&
                    row.Phase is DetailPhase.LayerDraw or DetailPhase.SecondaryDraw or DetailPhase.SecondaryPresent);
                Assert.Contains(rows, row => row.Phase == (captureCallbacks ? DetailPhase.Step : DetailPhase.MainRender) &&
                                             row.Result == DetailResult.Suspended);
                CaptureOptionalWork(FrameTimingGpu.RequiredGroups, () =>
                {
                    Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
                    Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
                }, gpuTiming: true);
                Assert.Equal(2, retired);
                Assert.Empty(FrameTimingRecorder.Instance.FrozenCapture!.Gpu!.Records);
            }

            if (!attributed)
                Assert.Null(capture.DetailView!.CallbackDeviceLoss);
            if (!lost)
                return;

            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".frametime");
            try
            {
                FrameTimingCaptureFile.Write(path, capture, sanitize: true);
                var saved = FrameTimingCaptureComparison.Inspect(path, TestContext.Current.CancellationToken).Metadata;
                Assert.True(saved.IsSanitized);
                if (!attributed)
                {
                    Assert.Null(saved.Details!.CallbackDeviceLoss);
                    return;
                }

                Assert.Equal(callbacks[0], capture.DetailView!.CallbackDeviceLoss);
                var loss = Assert.IsType<DetailRecord>(saved.Details!.CallbackDeviceLoss);
                Assert.Equal(returned, loss.Value);
                Assert.Equal(callbacks[0].Ordinal, loss.Ordinal);
                Assert.Equal(pass, loss.Pass);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void SecondaryCallbackLossStopsPresentationAndRetiresUnderTheWriter()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            backend.Step();
            backend.Step();
            var viewport = ImGui.GetPlatformIO().Viewports[1];
            using var presentation = new SynchronousPresent(viewport);
            using var pipeline = fixture.BindPipelineState();
            var retired = 0;
            backend.PostCopy += () =>
            {
                Assert.True(backend.IsSnapshotLockHeld);
                retired++;
            };

            var rows = CaptureLossOnCallbackReturn(backend, viewport, backend.Step);
            Assert.Equal(0, presentation.PresentCalls);
            Assert.Equal(1, retired);
            Assert.DoesNotContain(rows, r => r.Phase is DetailPhase.SecondaryPresent or DetailPhase.Publication);
            Assert.Contains(rows, r => r is { Phase: DetailPhase.SecondaryDraw, Result: DetailResult.Suspended });
            Assert.Equal(DetailPass.Secondary, FrameTimingRecorder.Instance.FrozenCapture!.DetailView!.CallbackDeviceLoss?.Pass);
            pipeline.AssertRestored();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GameCallbackLossFailsQueuedReadbackAndForwardsNativePresent(bool capture)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            SetField(target.Backend, "forceGameThreadCallbackCapture", capture);
            using var route = new GameRouteFixture(target);
            using var manager = new SceneService<InterfaceManager>(route.Manager);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var pipeline = target.BindPipelineState();
            using var copy = new ViewportTextureWrap(new() { ViewportId = ImGui.GetMainViewport().ID }, null, null, default);
            var update = typeof(ViewportTextureWrap).GetMethod("Update", PrivateInstance)!.CreateDelegate<Action>(copy);
            var after = route.Manager.RunAfterImGuiRender(update);
            var retired = 0;
            route.Manager.DeferUntilFrameRetired(() => retired++);
            route.BeforeNative += () => pipeline.AssertRestored();

            CaptureLossOnCallbackReturn(target.Backend, ImGui.GetMainViewport(), route.Present);
            var loss = FrameTimingRecorder.Instance.FrozenCapture!.DetailView!.CallbackDeviceLoss;
            Assert.Equal(capture ? DetailPass.CaptureWhole : DetailPass.Direct, loss?.Pass);
            Assert.Equal(1, route.NativeCalls);
            Assert.True(after.IsCompletedSuccessfully);
            Assert.True(copy.FirstUpdateTask.IsFaulted);
            var error = Assert.IsType<InvalidOperationException>(copy.FirstUpdateTask.Exception!.InnerException);
            Assert.Contains("device was lost", error.Message);
            Assert.Equal(0, retired);
            route.Present();
            Assert.Equal(2, route.NativeCalls);
            Assert.Equal(1, retired);
        });
    }

    [Fact]
    public void ReplayRetriesBlurAllocationAfterDeviceLossOnTheSameSnapshot()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "forceGameThreadCallbackCapture", true);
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
            Assert.Null(typeof(Dx11Renderer).GetField("blurScratch", PrivateInstance)!.GetValue(renderer));
            Assert.Null(typeof(Dx11Renderer).GetField("spareBlurScratch", PrivateInstance)!.GetValue(renderer));
            Assert.Equal(0xff008040u, fixture.RenderPixel(Vector4.Zero));
            Assert.NotNull(typeof(Dx11Renderer).GetField("blurScratch", PrivateInstance)!.GetValue(renderer));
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
            using var target = new GameTargetFixture();
            using var presentation = new PresentationTestFixture();
            using var route = new GameRouteFixture(target);
            var backend = target.Backend;
            var calls = 0;
            const int status = DXGI.DXGI_ERROR_DEVICE_REMOVED;
            var present = route.InstallDisplayPresent(status, presentation.SwapChain, () => calls++);

            // Each display draw consumes a fresh game publication. Fail only the renderer's
            // temporary view creation, leaving the retained device healthy for removal checks.
            backend.BuildUi += () =>
            {
                var viewport = ImGui.GetMainViewport();
                ImGui.GetForegroundDrawList(viewport).AddRectFilled(viewport.Pos, viewport.Pos + new Vector2(16), uint.MaxValue);
            };
            using var failure = new BackendConstructionTests.NativeComObject(10);
            failure.SetCallback(9, new PipelineState.CreateViewCallback((nint _, nint _, nint _, out nint view) =>
            {
                view = 0;
                return DXGI.DXGI_ERROR_DEVICE_RESET;
            }));
            var write = PointerWriter(backend.Renderer.GetType(), "device");
            route.BeforeNative += () =>
            {
                Assert.True(backend.HasGameSnapshot);
                try
                {
                    if (replayFails && route.NativeCalls <= 2)
                        write(backend.Renderer, failure.Address);
                    Assert.Equal(status, present(presentation.SwapChain, 0, 0));
                }
                finally
                {
                    write(backend.Renderer, target.Device);
                }

                Assert.False(backend.HasGameSnapshot);
            };

            var deviceCalls = 0;
            GetDeviceCallback getDevice = (nint _, nint _, out nint result) =>
            {
                deviceCalls++;
                result = target.Device;
                Marshal.AddRef(result);
                return 0;
            };

            var drained = 0;
            var recorder = FrameTimingRecorder.Instance;
            Assert.True(recorder.SetEnabled(true));
            try
            {
                if (!replayFails)
                    Marshal.WriteIntPtr(Marshal.ReadIntPtr(presentation.SwapChain), 7 * nint.Size, Marshal.GetFunctionPointerForDelegate(getDevice));

                Assert.Equal(status, present(presentation.SwapChain, 0, DXGI.DXGI_PRESENT_TEST));
                Assert.Equal(status, present(presentation.ForeignSwapChain, 0, 0));
                Assert.Equal(0, deviceCalls + presentation.GetDeviceCalls);

                for (var i = 0; i < 2; i++)
                {
                    var after = route.Manager.RunAfterImGuiRender(() => drained++);
                    route.Present();
                    if (replayFails)
                        Assert.False(after.IsCompleted);
                    else
                        Assert.True(after.IsCompletedSuccessfully);
                    Assert.Equal(replayFails ? 0 : i + 1, drained);
                }

                Assert.Equal(4, calls);
                Assert.Equal(2, route.NativeCalls);
                Assert.False(backend.IsDeviceLost);
                // Only the first display failure looks up the device, even when GetDevice fails.
                Assert.Equal(1, deviceCalls + presentation.GetDeviceCalls);
                var records = recorder.ReadSummary()!.Records;
                var renders = records.Where(x => x.Span == FrameTimingSpan.MainRender).ToArray();
                Assert.Equal(2, renders.Length);
                Assert.All(renders, x =>
                {
                    Assert.Equal(FrameTimingSource.DxgiPresent, x.Source);
                    Assert.Equal(replayFails ? FrameTimingOutcome.Failed : FrameTimingOutcome.Completed, x.Outcome);
                    Assert.Equal(replayFails ? DXGI.DXGI_ERROR_DEVICE_RESET : (int?)null, x.NativeStatus);
                    var replay = Assert.Single(records, row => row.OperationId == x.OperationId && row.Span == FrameTimingSpan.MainReplay);
                    Assert.Equal(x.Outcome, replay.Outcome);
                });
                Assert.Equal(2, records.Count(x => x is
                {
                    Span: FrameTimingSpan.DxgiNativePresent, Target: FrameTimingTarget.Display,
                    Outcome: FrameTimingOutcome.Failed, NativeStatus: DXGI.DXGI_ERROR_DEVICE_REMOVED,
                }));
            }
            finally
            {
                recorder.SetEnabled(false);
            }

            // The next successful draw drains deferred copies. A display loss before
            // GPU capture started must still prevent new queries on the renderer.
            CaptureOptionalWork(FrameTimingGpu.RequiredGroups, route.Present, gpuTiming: true);
            Assert.Equal(2, drained);
            Assert.Equal(5, calls);
            Assert.Equal(1, deviceCalls + presentation.GetDeviceCalls);
            var capture = recorder.FrozenCapture!;
            var recovered = Assert.Single(capture.Summary.Records, row => row.Span == FrameTimingSpan.MainReplay);
            Assert.Equal(FrameTimingSource.DxgiPresent, recovered.Source);
            Assert.Equal(FrameTimingOutcome.Completed, recovered.Outcome);
            Assert.Empty(capture.Gpu!.Records);
            GC.KeepAlive(getDevice);
        });
    }

    [Fact]
    public void StandaloneReplayGetBufferFailureLeavesHealthyDeviceAvailable()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            var device = ReadComPointer(backend.Renderer, "device");
            Marshal.AddRef(device);
            PointerWriter(backend.GetType(), "device")(backend, device);
            backend.Step();
            var viewport = typeof(Dx11Renderer).GetField("mainViewport", PrivateInstance)!.GetValue(backend.Renderer)!;
            var original = ReadComPointer(viewport, "swapChain");
            var write = PointerWriter(viewport.GetType(), "swapChain");
            using var chain = new BackendConstructionTests.NativeComObject(10);
            chain.SetCallback(9, new GetBufferCallback((nint _, uint _, nint _, out nint buffer) =>
            {
                buffer = 0;
                return DXGI.DXGI_ERROR_DEVICE_RESET;
            }));
            try
            {
                write(viewport, chain.Address);
                Assert.Equal(FrameTimingOutcome.Failed, backend.Render(default));
                Assert.False(backend.IsDeviceLost);
            }
            finally
            {
                write(viewport, original);
            }

            Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));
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
            using var target = new GameTargetFixture();
            using var presentation = new PresentationTestFixture();
            using var route = new GameRouteFixture(target);
            var backend = target.Backend;
            SetField(route.Manager, "lastWantCapture", true);
            var suppressed = 0;
            route.Manager.DrawSuppressed += () => suppressed++;
            var calls = 0;
            const int status = DXGI.DXGI_ERROR_DEVICE_REMOVED;
            var present = route.InstallDisplayPresent(status, presentation.SwapChain, () => calls++);

            // Substitute only the retained device's removal query. For a display failure
            // install it after Step so the initial game-side poll still sees healthy WARP.
            var queries = 0;
            using var device = new BackendConstructionTests.NativeComObject(40);
            device.SetCallback(39, new GetDeviceRemovedReasonCallback(_ => ++queries == 1 && wrapperFailsFirst ? 0 : status));
            var write = PointerWriter(backend.GetType(), "device");
            route.BeforeNative += () =>
            {
                write(backend, device.Address);
                Assert.Equal(status, present(presentation.SwapChain, 0, 0));
            };
            try
            {
                if (wrapperFailsFirst)
                {
                    route.Present();
                    Assert.False(backend.IsDeviceLost);
                }

                if (lossDuringStep)
                {
                    write(backend, device.Address);
                    backend.NewRenderFrame += () => throw new COMException("Device reset", DXGI.DXGI_ERROR_DEVICE_RESET);
                    Assert.Throws<COMException>(() => backend.Step());
                }
                else
                {
                    route.Present();
                }

                Assert.True(backend.IsDeviceLost);
                Assert.Equal(0, suppressed);

                var builds = 0;
                backend.BuildUi += () => builds++;
                var retired = 0;
                route.Manager.DeferUntilFrameRetired(() => retired++);
                Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
                Assert.False(backend.TryReadViewportBackBuffer(1, _ => Assert.Fail("Read after device loss.")));
                AssertViewportCaptureStops(route.Manager);
                Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
                Assert.Equal(0, retired);
                Assert.False((bool)typeof(InterfaceManager).GetField("lastWantCapture", PrivateInstance)!.GetValue(route.Manager)!);
                Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
                Assert.Equal(1, retired);
                Assert.Equal(1, suppressed);
                Assert.Equal(0, builds);

                // A standalone display call can drain terminal work without a new publication.
                var before = route.Manager.RunBeforeImGuiRender(() => { });
                var after = route.Manager.RunAfterImGuiRender(() => { });
                Assert.Equal(status, present(presentation.SwapChain, 0, 0));
                Assert.True(before.IsCompletedSuccessfully && after.IsCompletedSuccessfully);
                Assert.Equal((wrapperFailsFirst ? 1 : 0) + (lossDuringStep ? 0 : 1), route.NativeCalls);
                Assert.Equal(route.NativeCalls + 1, calls);
                Assert.Equal(wrapperFailsFirst ? 2 : 1, queries);
                Assert.Equal(1, presentation.GetDeviceCalls);
            }
            finally
            {
                write(backend, target.Device);
            }
        });
    }

    private static ImmutableArray<DetailRecord> CaptureLossOnCallbackReturn(
        Dx11Win32Backend backend, ImGuiViewportPtr viewport, Action submit)
    {
        var renderer = backend.Renderer;
        var original = ReadComPointer(renderer, "device");
        var write = PointerWriter(renderer.GetType(), "device");
        GetDeviceRemovedReasonCallback reason = _ => DXGI.DXGI_ERROR_DEVICE_HUNG;
        var device = CreateDeviceWithRemovalReason(reason);
        var calls = 0;
        DrawCallback draw = (_, _) =>
        {
            calls++;
            write(renderer, Marshal.UnsafeAddrOfPinnedArrayElement(device, 0));
        };
        backend.BuildUi += () =>
        {
            var list = NativeAddress(ImGui.GetBackgroundDrawList(viewport));
            AddCallback(list, Marshal.GetFunctionPointerForDelegate(draw), 1);
            AddCallback(list, Marshal.GetFunctionPointerForDelegate(draw), 2);
        };
        try
        {
            var rows = CaptureOptionalWork(FrameTimingGpu.RequiredGroups | DetailGroup.Secondary, submit, gpuTiming: true);
            Assert.True(backend.IsDeviceLost);
            Assert.Equal(1, calls);
            Assert.False(backend.IsSnapshotLockHeld);
            return rows;
        }
        finally
        {
            write(renderer, original);
            GC.KeepAlive(device);
            GC.KeepAlive(reason);
            GC.KeepAlive(draw);
        }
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
