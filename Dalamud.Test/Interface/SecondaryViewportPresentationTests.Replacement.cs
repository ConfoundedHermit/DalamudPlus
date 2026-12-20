using System;
using System.Numerics;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Textures;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReadChainDescription(nint self, out DXGI_SWAP_CHAIN_DESC description);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ReadChildDevice(nint self, out nint device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ResizeChain(nint self, uint count, uint width, uint height, DXGI_FORMAT format, uint flags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PresentChain(nint self, uint syncInterval, uint flags);

    [Fact]
    public void SuspendedViewportReleasesBuffersBeforeReplacementOnTheSameWindow()
    {
        var output = TestContext.Current.TestOutputHelper;
        RunOnOwner(() =>
        {
            using var window = new BackendFixture.TestWindow();
            nint originalDevice = 0;
            try
            {
                // Keep the sampled textures alive until their backend has discarded its snapshots.
                using (var originalTextures = new DisposeSafety.ScopedFinalizer())
                using (var first = new BackendFixture(window))
                {
                    // Retain only the device across teardown. A released address can be reused.
                    originalDevice = ReadComPointer(first.Backend.Renderer, "device");
                    Marshal.AddRef(originalDevice);
                    AssertPresentingDevice(first, 0, null);
                    AssertReplacementTarget(first, window);
                    DrawReplacementTexture(first, originalTextures, 0xff0000ff);
                    SuspendAndCheckBufferRelease(first);
                }

                using var replacementTextures = new DisposeSafety.ScopedFinalizer();
                using var second = new BackendFixture(window);
                Assert.Equal(FrameTimingOutcome.MissingSnapshot, second.Backend.Render(default));
                var present = ComMethod<PresentChain>(second.SwapChain, 8);
                foreach (var color in new[] { 0xff00ff00u, 0xffff0000u })
                {
                    AssertPresentingDevice(second, originalDevice, false);
                    AssertReplacementTarget(second, window);
                    DrawReplacementTexture(second, replacementTextures, color);
                    var status = present(second.SwapChain, 0, 0);
                    output?.WriteLine($"Replacement WARP pixel 0x{color:X8}, Present 0x{status:X8}");
                    // An occluded hidden window can verify buffer contents only.
                    Assert.True(status is 0 or DXGI.DXGI_STATUS_OCCLUDED, $"Present returned 0x{status:X8}");
                }
            }
            finally
            {
                if (originalDevice != 0)
                    Marshal.Release(originalDevice);
            }
        });
    }

    private static void SuspendAndCheckBufferRelease(BackendFixture fixture)
    {
        var backend = fixture.Backend;
        GetDeviceRemovedReasonCallback reason = _ => DXGI.DXGI_ERROR_DEVICE_REMOVED;
        var device = CreateDeviceWithRemovalReason(reason);
        var write = PointerWriter(typeof(Dx11Win32Backend), "device");
        try
        {
            // Simulate only the removal report. WARP stays usable for the native resize control.
            write(backend, Marshal.UnsafeAddrOfPinnedArrayElement(device, 0));
            backend.NewRenderFrame += () => throw new COMException("Simulated reset", DXGI.DXGI_ERROR_DEVICE_RESET);
            Assert.Throws<COMException>(backend.Step);
        }
        finally
        {
            write(backend, 0);
            GC.KeepAlive(device);
            GC.KeepAlive(reason);
        }

        Assert.True(backend.IsDeviceLost);
        Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
        Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
        var resize = ComMethod<ResizeChain>(fixture.SwapChain, 13);
        int Resize() => resize(fixture.SwapChain, 0, 160, 100, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0);

        Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, Resize());
        using (backend.BeginResize())
        {
            // Hold a separate reader's reference after OnPreResize drops the renderer's view and texture.
            using (MainBuffer(backend))
            {
                backend.OnPreResize();
                Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, Resize());
            }

            Assert.Equal(0, Resize());
            backend.OnPostResize(160, 100);
        }

        Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
    }

    private static void DrawReplacementTexture(BackendFixture fixture, DisposeSafety.ScopedFinalizer textures, uint color)
    {
        var backend = fixture.Backend;
        var texture = backend.Renderer.CreateTexture2D(
            BitConverter.GetBytes(color), RawImageSpecification.Rgba32(1, 1), false, false, false);
        textures.Add(((IDeferredDisposable)texture).RealDispose);
        try
        {
            AssertDeviceChildOwner((nint)texture.Handle.Handle, backend);
            backend.BuildUi += DrawImage;
            Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
            Assert.Equal(color, fixture.RenderPixel(Vector4.Zero));
            Assert.True(backend.TryReadViewportBackBuffer(ImGui.GetMainViewport().ID, buffer => AssertDeviceChildOwner(buffer, backend)));
        }
        finally
        {
            backend.BuildUi -= DrawImage;
        }

        void DrawImage()
        {
            var viewport = ImGui.GetMainViewport();
            ImGui.GetForegroundDrawList(viewport).AddImage(texture.Handle, viewport.Pos, viewport.Pos + new Vector2(16));
        }
    }

    private static void AssertReplacementTarget(BackendFixture fixture, BackendFixture.TestWindow window)
    {
        var chain = fixture.SwapChain;
        Assert.Equal(0, ComMethod<ReadChainDescription>(chain, 12)(chain, out var description));
        Assert.Equal((HWND)window.Handle, description.OutputWindow);
        Assert.Equal(160u, description.BufferDesc.Width);
        Assert.Equal(100u, description.BufferDesc.Height);
        AssertPresentingDevice(fixture, ReadComPointer(fixture.Backend.Renderer, "device"), true);
        using var buffer = MainBuffer(fixture.Backend);
        AssertDeviceChildOwner(NativeAddress(buffer), fixture.Backend);
    }

    private static void AssertPresentingDevice(BackendFixture fixture, nint rendererDevice, bool? sameDevice)
    {
        // The fixture bypasses backend construction. Borrow the comparison device only during inspection.
        var backend = fixture.Backend;
        var write = PointerWriter(typeof(Dx11Win32Backend), "device");
        var inspect = typeof(Dx11Win32Backend).GetMethod("InspectPresentingDevice", PrivateInstance)!;
        try
        {
            write(backend, rendererDevice);
            var result = Assert.IsType<(int, int?, bool?)>(inspect.Invoke(backend, [fixture.SwapChain, null]));
            Assert.Equal((0, (int?)0, sameDevice), result);
        }
        finally
        {
            write(backend, 0);
        }
    }

    private static ComPtr<ID3D11Texture2D> MainBuffer(Dx11Win32Backend backend) =>
        ((Dx11Renderer)backend.Renderer).GetViewportBackBuffer(
            ReadPointer<ImGuiViewport, ImGuiViewportPtr>(ImGui.GetMainViewport(), "RendererUserData"));

    private static void AssertDeviceChildOwner(nint child, Dx11Win32Backend backend)
    {
        var expected = AcquireIdentity(ReadComPointer(backend.Renderer, "device"));
        try
        {
            ComMethod<ReadChildDevice>(child, 3)(child, out var device);
            try
            {
                AssertDeviceIdentity(device, expected);
            }
            finally
            {
                Marshal.Release(device);
            }
        }
        finally
        {
            Marshal.Release(expected);
        }
    }

    private static void AssertDeviceIdentity(nint device, nint expected)
    {
        var identity = AcquireIdentity(device);
        try
        {
            Assert.Equal(expected, identity);
        }
        finally
        {
            Marshal.Release(identity);
        }
    }

    private static nint AcquireIdentity(nint device)
    {
        var iid = typeof(IUnknown).GUID;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, in iid, out var identity));
        return identity;
    }
}
