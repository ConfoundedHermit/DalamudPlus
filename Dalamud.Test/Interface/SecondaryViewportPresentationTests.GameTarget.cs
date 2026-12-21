using System;
using System.Numerics;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Console;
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
    private delegate int GameFullscreen(nint chain, out int fullscreen, nint output);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReadDeviceData(nint device, nint key, nint size, nint data);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int WriteDeviceData(nint device, nint key, uint size, nint data);

    [Fact]
    public void KernelForwarderComparisonReportsCanonicalIdentityWithoutChoosingTheRenderer()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var forwarder = new BackendConstructionTests.NativeComObject(3);
            var backend = target.Backend;
            Marshal.AddRef(target.Device);
            var references = Marshal.Release(target.Device);
            Assert.Equal("unknown", backend.CompareForwarderIdentity(0));
            Assert.Equal("unknown", backend.CompareForwarderIdentity(forwarder.Address));

            forwarder.SetCallback(0, new GetDeviceCallback((nint _, nint _, out nint identity) =>
            {
                identity = forwarder.Acquire();
                return 0;
            }));
            Assert.Equal("different", backend.CompareForwarderIdentity(forwarder.Address));
            Assert.Equal(1, forwarder.ReferenceCount);

            forwarder.SetCallback(0, new GetDeviceCallback((nint _, nint _, out nint identity) =>
            {
                var iid = typeof(IUnknown).GUID;
                return Marshal.QueryInterface(target.Device, in iid, out identity);
            }));
            Assert.Equal("same", backend.CompareForwarderIdentity(forwarder.Address));
            Marshal.AddRef(target.Device);
            Assert.Equal(references, Marshal.Release(target.Device));
            Assert.Equal(target.Device, backend.DeviceHandle);
            Assert.False(backend.IsTargetIncompatible);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CompatibleDeviceProxyRecoversAfterTransientViewFailure(bool videoSupport, bool proxyContext)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var proxy = new BackendConstructionTests.NativeComObject(40);
            using var context = new BackendConstructionTests.NativeComObject(3);
            using var texture = new BackendConstructionTests.NativeComObject(11);
            var backend = target.Backend;

            // Model ReShade's GetDevice substitution. With video support the native WARP
            // texture reports the original device, even when the renderer holds the proxy.
            if (!videoSupport)
            {
                texture.SetCallback(3, new ReadChildDevice((nint _, out nint device) => device = proxy.Acquire()));
                texture.SetCallback(10, new GetPulseDescription((nint _, out D3D11_TEXTURE2D_DESC desc) =>
                    ComMethod<GetPulseDescription>(target.Texture, 10)(target.Texture, out desc)));
                target.ActiveTexture = texture.Address;
            }

            // A wrapped immediate context can have another IUnknown as well. Forward the
            // marker to the real device so the original texture owner can see it.
            var reads = 0;
            var cleared = 0;
            context.SetCallback(0, new GetDeviceCallback((nint _, nint _, out nint identity) =>
            {
                identity = context.Acquire();
                return 0;
            }));
            proxy.SetCallback(34, new ReadDeviceData((_, key, size, data) =>
            {
                reads++;
                return ComMethod<ReadDeviceData>(target.Device, 34)(target.Device, key, size, data);
            }));
            proxy.SetCallback(35, new WriteDeviceData((_, key, size, data) =>
            {
                var result = ComMethod<WriteDeviceData>(target.Device, 35)(target.Device, key, size, data);
                if (size == 0 && result == 0)
                    cleared++;
                return result;
            }));

            var attempts = 0;
            proxy.SetCallback(0, new GetDeviceCallback((nint _, nint _, out nint identity) =>
            {
                identity = proxy.Acquire();
                return 0;
            }));
            proxy.SetCallback(39, new GetDeviceRemovedReasonCallback(_ => 0));
            proxy.SetCallback(9, new PipelineState.CreateViewCallback((nint _, nint resource, nint _, out nint view) =>
            {
                view = 0;
                if (++attempts == 1 || resource != target.ActiveTexture)
                    return E.E_FAIL;

                return ComMethod<PipelineState.CreateViewCallback>(target.Device, 9)(target.Device, target.Texture, 0, out view);
            }));

            var write = PointerWriter(backend.GetType(), "device");
            var writeContext = PointerWriter(backend.GetType(), "deviceContext");
            using (backend.BeginResize())
            {
                backend.OnPreResize();
                write(backend, proxy.Address);
                if (proxyContext)
                    writeContext(backend, context.Address);
                try
                {
                    Assert.Equal("different", backend.CompareForwarderIdentity(target.Device));
                    Assert.False(target.TryUpdate());
                    Assert.Equal(proxyContext ? 1 : 0, reads);
                    Assert.Equal(reads, cleared);
                    Assert.Equal(1, context.ReferenceCount);
                    Assert.False(backend.IsTargetIncompatible);
                    Assert.False(backend.IsDeviceLost);
                    Assert.True(target.TryUpdate());
                    Assert.Equal(proxy.Address, backend.DeviceHandle);
                    Assert.Equal(2, attempts);
                    Assert.Equal(1, proxy.ReferenceCount);
                    Assert.Equal(1, texture.ReferenceCount);
                }
                finally
                {
                    writeContext(backend, target.Context);
                    write(backend, target.Device);
                    target.ActiveTexture = target.Texture;
                }
            }

            Assert.True(target.TryUpdate());
            Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
            Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GameTargetIgnoresWrapperBuffersAndRefreshesWindowQueriesAfterChainReplacement(bool protection)
    {
        RunOnOwner(() =>
        {
            using var proxy = new BackendConstructionTests.NativeComObject(18);
            using var target = new GameTargetFixture(createBackend: false);
            Assert.Equal(0, ComMethod<ReadChainDescription>(target.SwapChain, 12)(target.SwapChain, out var desc));
            desc.BufferDesc.Width = 42;
            desc.BufferDesc.Height = 24;
            desc.BufferDesc.Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;
            var wrapperQueries = 0;
            proxy.SetCallback(7, new GetDeviceCallback((nint _, nint _, out nint device) =>
            {
                wrapperQueries++;
                device = 0;
                return E.E_NOINTERFACE;
            }));
            proxy.SetCallback(9, new GetBufferCallback((nint _, uint _, nint _, out nint buffer) =>
            {
                wrapperQueries++;
                buffer = 0;
                return E.E_NOINTERFACE;
            }));
            proxy.SetCallback(11, new GameFullscreen((nint _, out int fullscreen, nint _) =>
            {
                fullscreen = 1;
                return 0;
            }));
            proxy.SetCallback(12, new ReadChainDescription((nint _, out DXGI_SWAP_CHAIN_DESC result) =>
            {
                result = desc;
                return 0;
            }));

            target.ActiveChain = proxy.Address;
            target.CreateBackend(protection);
            var backend = target.Backend;
            Assert.True(backend.IsMainViewportFullScreen());
            Assert.Equal(proxy.Address, ReadComPointer(backend, "swapChain"));
            Assert.Equal(target.Device, backend.DeviceHandle);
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
                Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
                Assert.Equal(new Vector2(160, 100), ImGui.GetIO().DisplaySize);
                Assert.Equal(0, calls);
                Assert.True(backend.HasGameSnapshot);
                Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));
                Assert.False(backend.HasGameSnapshot);
                Assert.Equal(FrameTimingOutcome.MissingSnapshot, backend.Render(default));
                Assert.Equal(1, calls);
                Assert.True(backend.TryReadViewportBackBuffer(ImGui.GetMainViewport().ID, buffer =>
                {
                    Assert.Equal(target.Texture, buffer);
                    Assert.Equal(0xff0000ffu, ReadRgbaPixel(target.Device, target.Context, buffer, 4, 4));
                }));

                // Replace just the chain, preserving the window, device, plugin texture and current buffer.
                backend.Step();
                target.ActiveChain = target.SwapChain;
                Assert.False(backend.TryReadViewportBackBuffer(ImGui.GetMainViewport().ID, _ => Assert.Fail("Stale chain")));
                Assert.False(backend.HasGameSnapshot);
                Assert.True(target.TryUpdate());
                Assert.Equal(1, proxy.ReferenceCount);
                Assert.Equal(target.SwapChain, ReadComPointer(backend, "swapChain"));
                Assert.False(backend.IsMainViewportFullScreen());
                Assert.Equal(FrameTimingOutcome.MissingSnapshot, backend.Render(default));
                target.ClearGameTarget(Vector4.Zero);
                backend.Step();
                backend.Render();
                Assert.Equal(0xff0000ffu, target.ReadGamePixel());
                Assert.Equal(2, calls);

                // Retain the same plugin texture and exposed device across a real back-buffer replacement.
                target.ReleaseTexture();
                using (backend.BeginResize())
                {
                    Assert.True(backend.IsMainViewportFullScreen());
                    backend.OnPreResize();
                    var resize = ComMethod<ResizeChain>(target.SwapChain, 13);
                    Assert.Equal(0, resize(target.SwapChain, 0, 230, 110, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0));
                    target.AcquireTexture();
                    Assert.True(target.TryUpdate());
                }

                Assert.Equal(target.Device, backend.DeviceHandle);
                target.ClearGameTarget(Vector4.Zero);
                backend.Step();
                backend.Render();
                Assert.Equal(0xff0000ffu, target.ReadGamePixel());
                Assert.Equal(3, calls);
                Assert.Equal(0, wrapperQueries);
            }
            finally
            {
                ((IDeferredDisposable)red).RealDispose();
                GC.KeepAlive(draw);
            }
        });
    }

    [Fact]
    public void GameBufferIsReleasedBeforeRealResizeAndReacquiredAfterSuccessOrFailure()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            var backend = target.Backend;
            var resize = ComMethod<ResizeChain>(target.SwapChain, 13);
            var id = ImGui.GetMainViewport().ID;
            backend.Step();
            backend.Render();
            Assert.True(backend.TryReadViewportBackBuffer(id, texture => Assert.Equal(target.Texture, texture)));

            // The game releases its own texture reference before entering the hooked resize routine.
            target.ReleaseTexture();
            using (backend.BeginResize())
            {
                backend.OnPreResize();
                Assert.False(target.TryUpdate());
                Assert.Equal(0, resize(target.SwapChain, 0, 160, 100, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0));
                target.AcquireTexture();
                Assert.True(target.TryUpdate());
            }

            Assert.Equal(FrameTimingOutcome.MissingSnapshot, backend.Render(default));
            backend.Step();
            backend.Render();
            using (backend.BeginResize())
            {
                // A foreign reference makes DXGI reject the request. The game can recover its old buffer.
                backend.OnPreResize();
                Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, resize(target.SwapChain, 0, 230, 110, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0));
                Assert.True(target.TryUpdate());
            }

            backend.Step();
            Assert.Equal(new Vector2(160, 100), ImGui.GetIO().DisplaySize);
            target.ReleaseTexture();
            using (backend.BeginResize())
            {
                backend.OnPreResize();
                Assert.Equal(0, resize(target.SwapChain, 0, 230, 110, DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, 0));
                target.AcquireTexture();
                Assert.True(target.TryUpdate());
            }

            Assert.Equal(FrameTimingOutcome.MissingSnapshot, backend.Render(default));
            Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
            Assert.Equal(new Vector2(230, 110), ImGui.GetIO().DisplaySize);
            Assert.Equal(DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, (DXGI_FORMAT)typeof(Dx11Renderer)
                .GetField("rtvFormat", PrivateInstance)!.GetValue(backend.Renderer)!);
            Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));
            Assert.True(backend.TryReadViewportBackBuffer(id, texture => Assert.Equal(target.Texture, texture)));
        });
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(DXGI.DXGI_ERROR_DEVICE_REMOVED, false)]
    public void FailedReplacementViewChecksForRendererLossBeforeRetrying(int reason, bool successWithoutView)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var failure = new BackendConstructionTests.NativeComObject(40);
            var checks = 0;
            failure.SetCallback(9, new PipelineState.CreateViewCallback((nint _, nint _, nint _, out nint view) =>
            {
                view = 0;
                return successWithoutView ? 0 : E.E_FAIL;
            }));
            failure.SetCallback(39, new GetDeviceRemovedReasonCallback(_ =>
            {
                checks++;
                return reason;
            }));

            var backend = target.Backend;
            var lost = 0;
            backend.RendererDeviceLost += _ => lost++;
            backend.Step();
            var write = PointerWriter(backend.GetType(), "device");
            using (backend.BeginResize())
            {
                backend.OnPreResize();
                write(backend, failure.Address);
                try
                {
                    Assert.False(target.TryUpdate());
                }
                finally
                {
                    write(backend, target.Device);
                }
            }

            Assert.Equal(1, checks);
            Assert.False(backend.HasGameSnapshot);
            Assert.False(backend.IsTargetIncompatible);
            Assert.Equal(reason != 0, backend.IsDeviceLost);
            Assert.Equal(reason == 0, target.TryUpdate());
            Assert.Equal(reason == 0 ? FrameTimingOutcome.Completed : FrameTimingOutcome.Suspended, backend.Step(default));
            Assert.Equal(reason == 0 ? 0 : 1, lost);
        });
    }

    [Fact]
    public void DifferentGameDeviceSuspendsInputAndRetiresWithoutReportingRemoval()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var replacement = new GameTargetFixture(createBackend: false);
            var backend = target.Backend;
            backend.Step();
            var incompatible = 0;
            var retired = 0;
            backend.TargetIncompatible += () => incompatible++;
            backend.RendererDeviceLost += _ => Assert.Fail("Both WARP devices are healthy.");
            backend.PostCopy += () => retired++;
            ImGui.GetIO().WantCaptureMouse = true;
            target.ActiveTexture = replacement.Texture;
            using (backend.BeginResize())
            {
                backend.OnPreResize();
                Assert.False(target.TryUpdate());
            }

            Assert.True(backend.IsTargetIncompatible);
            Assert.False(backend.IsDeviceLost);
            Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
            Assert.False(ImGui.GetIO().WantCaptureMouse);
            Assert.False(backend.TryReadViewportBackBuffer(ImGui.GetMainViewport().ID, _ => Assert.Fail("Wrong device")));
            target.ActiveTexture = target.Texture;
            Assert.False(target.TryUpdate());
            Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
            Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
            Assert.Equal(1, incompatible);
            Assert.Equal(2, retired);
        });
    }

    /// <summary>Provides a native WARP back buffer and a controllable game chain to the production constructor.</summary>
    private sealed class GameTargetFixture : IDisposable
    {
        private readonly bool comInitialized = BackendFixture.CoInitializeEx(0, 0) >= 0;
        private readonly BackendFixture.TestWindow window;
        private readonly SceneService<ConsoleManager> console;

        public GameTargetFixture(bool protection = false, bool createBackend = true, bool flipSequential = false)
        {
            stage = "creating WARP game target";
            this.window = new(borderless: flipSequential);
            this.console = new(this.ConsoleManager);
            try
            {
                var desc = new DXGI_SWAP_CHAIN_DESC
                {
                    BufferDesc = { Width = 160, Height = 100, Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM },
                    SampleDesc = new(1, 0),
                    BufferUsage = 0x20,
                    BufferCount = flipSequential ? 2u : 1u,
                    SwapEffect = flipSequential ? DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL : DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_DISCARD,
                    OutputWindow = (HWND)this.window.Handle,
                    Windowed = true,
                };
                Marshal.ThrowExceptionForHR(BackendFixture.D3D11CreateDeviceAndSwapChain(
                    0, 5, 0, 0, 0, 0, 7, ref desc, out var chain, out var device, out _, out var context));
                this.ActiveChain = this.SwapChain = chain;
                this.Device = device;
                this.Context = context;
                this.AcquireTexture();
                if (createBackend)
                    this.CreateBackend(protection);
            }
            catch
            {
                this.Dispose();
                throw;
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetGameBuffer(nint self, uint index, in Guid iid, out nint buffer);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ClearGameView(nint self, nint view, ref Vector4 color);

        public ConsoleManager ConsoleManager { get; } = new();

        public Dx11Win32Backend Backend { get; private set; } = null!;

        public nint Device { get; }

        public nint Context { get; }

        public nint SwapChain { get; }

        public nint Texture { get; private set; }

        public nint Window => this.window.Handle;

        public nint Kernel => 123;

        public nint ActiveChain { get; set; }

        public nint ActiveTexture { get; set; }

        public (nint Kernel, nint Chain, nint Texture) GetGameTarget() => (this.Kernel, this.ActiveChain, this.ActiveTexture);

        public void UseViewportChain(BackendConstructionTests.NativeComObject chain, GameFullscreen getFullscreenState)
        {
            var describe = ComMethod<ReadChainDescription>(this.SwapChain, 12);
            chain.SetCallback(11, getFullscreenState);
            chain.SetCallback(12, new ReadChainDescription((nint _, out DXGI_SWAP_CHAIN_DESC desc) => describe(this.SwapChain, out desc)));
            this.ActiveChain = chain.Address;
        }

        public void CreateBackend(bool protection)
        {
            stage = "constructing game backend";
            var ctor = Assert.Single(typeof(Dx11Win32Backend).GetConstructors(PrivateInstance));
            this.Backend = (Dx11Win32Backend)ctor.Invoke(
                [this.ActiveChain, protection, this.ActiveTexture, (Func<(nint, nint, nint)>)this.GetGameTarget]);
            this.Backend.IniPath = null;
            ImGui.GetIO().Fonts.Build();
        }

        public void ReleaseTexture()
        {
            if (this.Texture != 0)
                Marshal.Release(this.Texture);
            this.Texture = this.ActiveTexture = 0;
        }

        public void AcquireTexture()
        {
            Assert.Equal(0, this.Texture);
            Marshal.ThrowExceptionForHR(ComMethod<GetGameBuffer>(this.SwapChain, 9)(
                this.SwapChain, 0, typeof(ID3D11Texture2D).GUID, out var texture));
            this.ActiveTexture = this.Texture = texture;
        }

        public bool TryUpdate() => (bool)typeof(Dx11Win32Backend)
            .GetMethod("TryUpdateGameTarget", PrivateInstance)!
            .Invoke(this.Backend, [this.ActiveChain, this.ActiveTexture])!;

        public PipelineState BindPipelineState(int viewportCount = 1, int scissorCount = 1) =>
            new(this.Device, this.Context, viewportCount, scissorCount);

        public void ClearGameTarget(Vector4 rgba)
        {
            Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateViewCallback>(this.Device, 9)(
                this.Device, this.Texture, 0, out var view));
            try
            {
                ComMethod<ClearGameView>(this.Context, 50)(this.Context, view, ref rgba);
            }
            finally
            {
                Marshal.Release(view);
            }
        }

        public uint ReadGamePixel() => ReadRgbaPixel(this.Device, this.Context, this.Texture, 0, 0);

        public void Dispose()
        {
            this.Backend?.Dispose();
            this.ReleaseTexture();
            if (this.SwapChain != 0)
                Marshal.Release(this.SwapChain);
            if (this.Context != 0)
                Marshal.Release(this.Context);
            if (this.Device != 0)
                Marshal.Release(this.Device);
            this.console.Dispose();
            this.window.Dispose();
            if (this.comInitialized)
                BackendFixture.CoUninitialize();
        }
    }
}
