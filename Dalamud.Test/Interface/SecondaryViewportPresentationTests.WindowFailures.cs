using System;
using System.Numerics;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.Helpers;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

using NativeComObject = Dalamud.Test.Interface.BackendConstructionTests.NativeComObject;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateCompositionTarget(nint device, nint window, int topmost, out nint target);

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 47)]
    public void FailedCompositionTargetFallsBackOrRetriesCreationOnALaterStep(bool failFallback, bool destroy, int recoveryFrame)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            var renderer = backend.Renderer;
            var device = ReadComPointer(renderer, "device");
            var writeDevice = PointerWriter(typeof(Dx11Renderer), "device");
            var writeComposition = PointerWriter(typeof(Dx11Renderer), "dcompDevice");
            using var composition = new NativeComObject(7);
            using var unavailableDevice = new NativeComObject(40);
            unavailableDevice.SetCallback(39, new GetDeviceRemovedReasonCallback(_ => 0));
            var calls = 0;
            composition.SetCallback(6, new CreateCompositionTarget((nint _, nint _, int _, out nint target) =>
            {
                calls++;
                target = 0;
                // The HWND factory cannot obtain an IDXGIDevice from this stand-in.
                if (failFallback)
                    writeDevice(renderer, unavailableDevice.Address);
                return E.E_FAIL;
            }));

            backend.Step();
            backend.Step();
            var viewport = ImGui.GetPlatformIO().Viewports[1];
            var release = ViewportCallback<ImGuiViewportHelpers.DestroyWindowDelegate>("RendererDestroyWindow");
            release(viewport);
            try
            {
                writeComposition(renderer, composition.Address);
                ViewportCallback<ImGuiViewportHelpers.CreateWindowDelegate>("RendererCreateWindow")(viewport);
                Assert.Equal(1, calls);

                // Both factories keep failing. The first retry is immediate, then the
                // spacing doubles up to 16 frames between attempts (31 to 47).
                for (var frame = 1; frame < recoveryFrame; ++frame)
                {
                    writeDevice(renderer, device);
                    Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
                    var expected = frame switch
                    {
                        < 3 => 2,
                        < 7 => 3,
                        < 15 => 4,
                        < 31 => 5,
                        _ => 6,
                    };
                    Assert.Equal(expected, calls);
                }
            }
            finally
            {
                writeComposition(renderer, 0);
                writeDevice(renderer, device);
            }

            var handle = ReadPointer<ImGuiViewport, ImGuiViewportPtr>(viewport, "RendererUserData");
            Assert.NotEqual(0, handle);
            // Creation has already failed this frame. Submission must not retry it immediately.
            renderer.RenderViewport(handle, viewport.DrawData);
            Assert.Equal(!failFallback, backend.TryReadViewportBackBuffer(viewport.ID, _ => { }));
            Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));

            if (destroy)
            {
                release(viewport);
                ViewportCallback<ImGuiViewportHelpers.SetWindowSizeDelegate>("RendererSetWindowSize")(viewport, new(120, 80));
                ViewportCallback<ImGuiViewportHelpers.RenderWindowDelegate>("RendererRenderWindow")(viewport, 0);
                ViewportCallback<ImGuiViewportHelpers.SwapBuffersDelegate>("RendererSwapBuffers")(viewport, 0);
            }

            Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
            if (destroy)
                Assert.Equal(0, ReadPointer<ImGuiViewport, ImGuiViewportPtr>(viewport, "RendererUserData"));
            else
                Assert.True(backend.TryReadViewportBackBuffer(viewport.ID, _ => { }));
        });
    }

    [Fact]
    public void AChangedSizeResetsOnlyTheFailingSecondaryWindowsRetryDelay()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            backend.BuildUi += () =>
            {
                ImGui.SetNextWindowPos(new Vector2(600, 100), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(120, 80), ImGuiCond.Always);
                ImGui.Begin("Independent secondary viewport", ImGuiWindowFlags.NoSavedSettings);
                ImGui.TextUnformatted("Independent");
                ImGui.End();
            };
            backend.Step();
            backend.Step();
            Assert.Equal(3, ImGui.GetPlatformIO().Viewports.Size);
            var viewport = ImGui.GetPlatformIO().Viewports[1];
            using var sibling = new SynchronousPresent(ImGui.GetPlatformIO().Viewports[2]);
            var handle = ReadPointer<ImGuiViewport, ImGuiViewportPtr>(viewport, "RendererUserData");
            var resize = ViewportCallback<ImGuiViewportHelpers.SetWindowSizeDelegate>("RendererSetWindowSize");
            var size = new Vector2(140, 90);
            using (((Dx11Renderer)backend.Renderer).GetViewportBackBuffer(handle))
            {
                // Two failed resizes leave one frame to skip, even after releasing the buffer.
                resize(viewport, size);
                Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
            }

            Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
            Assert.Equal(2, sibling.PresentCalls);
            resize(viewport, size);
            backend.Renderer.RenderViewport(handle, viewport.DrawData);
            Assert.False(backend.TryReadViewportBackBuffer(viewport.ID, _ => Assert.Fail("Retried the same size too early.")));

            resize(viewport, new(150, 90));
            backend.Renderer.RenderViewport(handle, viewport.DrawData);
            Assert.True(backend.TryReadViewportBackBuffer(viewport.ID, _ => { }));
            Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));
        });
    }

    [Fact]
    public void SecondaryResizeRetriesTheSameRequestAfterAnOutstandingBufferIsReleased()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            backend.Step();
            backend.Step();
            var viewport = ImGui.GetPlatformIO().Viewports[1];
            var handle = ReadPointer<ImGuiViewport, ImGuiViewportPtr>(viewport, "RendererUserData");
            var data = GCHandle.FromIntPtr(handle).Target!;
            var width = data.GetType().GetField("width", PrivateInstance)!;
            var previous = (int)width.GetValue(data)!;
            var requested = new Vector2(previous + 5, 90);
            var resize = ViewportCallback<ImGuiViewportHelpers.SetWindowSizeDelegate>("RendererSetWindowSize");
            using (((Dx11Renderer)backend.Renderer).GetViewportBackBuffer(handle))
            {
                resize(viewport, Vector2.Zero);
                Assert.Equal(previous, width.GetValue(data));
                Assert.False(backend.TryReadViewportBackBuffer(viewport.ID, _ => Assert.Fail("Minimized viewport.")));

                // Force a real DXGI_ERROR_INVALID_CALL, then let ImGui remember the
                // request. No second native resize callback will be supplied.
                resize(viewport, requested);
                Assert.Equal(previous, width.GetValue(data));
                Assert.False(backend.TryReadViewportBackBuffer(viewport.ID, _ => Assert.Fail("Stale back buffer.")));
                Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));
            }

            Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
            Assert.False(backend.IsDeviceLost);
            Assert.Equal((int)requested.X, width.GetValue(data));
            var chain = ReadComPointer(data, "swapChain");
            Assert.Equal(0, ComMethod<ReadChainDescription>(chain, 12)(chain, out var actual));
            Assert.Equal((uint)requested.X, actual.BufferDesc.Width);
            Assert.True(backend.TryReadViewportBackBuffer(viewport.ID, _ => { }));
        });
    }

    [Fact]
    public void NativeSecondaryDrawFailureSuppressesSwapUntilRecovery()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            backend.Step();
            backend.Step();
            var viewport = ImGui.GetPlatformIO().Viewports[1];
            var data = GCHandle.FromIntPtr(ReadPointer<ImGuiViewport, ImGuiViewportPtr>(viewport, "RendererUserData")).Target!;
            var original = ReadComPointer(data, "swapChain");
            var write = PointerWriter(data.GetType(), "swapChain");
            var acquisitions = 0;
            var presentations = 0;
            using var chain = new NativeComObject(10);
            chain.SetCallback(9, new GetBufferCallback((nint _, uint _, nint _, out nint buffer) =>
            {
                acquisitions++;
                buffer = 0;
                return E.E_FAIL;
            }));
            chain.SetCallback(8, new PresentChain((_, _, _) => ++presentations));
            try
            {
                data.GetType().GetMethod("ResetBuffers")!.Invoke(data, null);
                write(data, chain.Address);
                ViewportCallback<ImGuiViewportHelpers.RenderWindowDelegate>("RendererRenderWindow")(viewport, 0);
                ViewportCallback<ImGuiViewportHelpers.SwapBuffersDelegate>("RendererSwapBuffers")(viewport, 0);
                Assert.Equal(1, acquisitions);
                Assert.Equal(0, presentations);
                Assert.False(backend.TryReadViewportBackBuffer(viewport.ID, _ => Assert.Fail("Incomplete frame.")));

                // A second failed draw delays the next buffer acquisition by one extra frame.
                Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
                Assert.Equal(2, acquisitions);
                Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
                Assert.Equal(2, acquisitions);
                Assert.Equal(0, presentations);
            }
            finally
            {
                write(data, original);
            }

            Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));
            Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
            Assert.True(backend.TryReadViewportBackBuffer(viewport.ID, _ => { }));
        });
    }

    [Fact]
    public void RepeatedSecondaryPresentFailuresBackOffUntilPresentationSucceeds()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            backend.Step();
            backend.Step();
            var viewport = ImGui.GetPlatformIO().Viewports[1];
            var data = GCHandle.FromIntPtr(ReadPointer<ImGuiViewport, ImGuiViewportPtr>(viewport, "RendererUserData")).Target!;
            var original = ReadComPointer(data, "swapChain");
            var write = PointerWriter(data.GetType(), "swapChain");
            var calls = 0;
            using var chain = new NativeComObject(9);
            chain.SetCallback(8, new PresentChain((_, _, _) => ++calls == 3 ? 0 : E.E_FAIL));
            try
            {
                write(data, chain.Address);
                // The third attempt succeeds. The next failure must again retry on the very next frame.
                foreach (var expected in new[] { 1, 2, 2, 3, 4, 5, 5 })
                {
                    Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
                    Assert.Equal(expected, calls);
                }
            }
            finally
            {
                write(data, original);
            }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SecondaryPresentFailureOnlyStopsMainPublicationOnConfirmedRemoval(bool terminal, bool removed)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            backend.Step();
            backend.Step();
            var viewport = ImGui.GetPlatformIO().Viewports[1];
            var data = GCHandle.FromIntPtr(ReadPointer<ImGuiViewport, ImGuiViewportPtr>(viewport, "RendererUserData")).Target!;
            var original = ReadComPointer(data, "swapChain");
            var writeChain = PointerWriter(data.GetType(), "swapChain");
            var renderer = backend.Renderer;
            var device = ReadComPointer(renderer, "device");
            var writeDevice = PointerWriter(typeof(Dx11Renderer), "device");
            using var chain = new NativeComObject(9);
            using var lost = new NativeComObject(40);
            lost.SetCallback(39, new GetDeviceRemovedReasonCallback(_ => DXGI.DXGI_ERROR_DEVICE_REMOVED));
            var calls = 0;
            chain.SetCallback(8, new PresentChain((_, _, _) =>
            {
                calls++;
                if (removed)
                    writeDevice(renderer, lost.Address);
                return terminal ? DXGI.DXGI_ERROR_UNSUPPORTED : DXGI.DXGI_ERROR_DEVICE_RESET;
            }));

            try
            {
                writeChain(data, chain.Address);
                Assert.Equal(removed ? FrameTimingOutcome.Suspended : FrameTimingOutcome.Completed, backend.Step(default));
                Assert.Equal(1, calls);
                Assert.Equal(removed, backend.IsDeviceLost);
                Assert.False(backend.IsSnapshotLockHeld);
                ViewportCallback<ImGuiViewportHelpers.SwapBuffersDelegate>("RendererSwapBuffers")(viewport, 0);
                Assert.Equal(1, calls);
                if (terminal)
                {
                    Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
                    Assert.Equal(1, calls);
                }
            }
            finally
            {
                writeDevice(renderer, device);
                writeChain(data, original);
            }

            Assert.Equal(removed ? FrameTimingOutcome.Suspended : FrameTimingOutcome.Completed, backend.Render(default));
            if (terminal)
            {
                Assert.Throws<InvalidOperationException>(() => backend.TryReadViewportBackBuffer(viewport.ID, _ => { }));
            }
            else if (!removed)
            {
                Assert.False(backend.TryReadViewportBackBuffer(viewport.ID, _ => Assert.Fail("Failed secondary frame.")));
                Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
                Assert.True(backend.TryReadViewportBackBuffer(viewport.ID, _ => { }));
            }
        });
    }

    private static T ViewportCallback<T>(string name)
        where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(ReadPointer<ImGuiPlatformIO, ImGuiPlatformIOPtr>(ImGui.GetPlatformIO(), name));
}
