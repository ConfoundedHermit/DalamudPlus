using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.Helpers;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Serilog;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Interface.ImGuiBackend.Renderers;

/// <summary>
/// Deals with rendering ImGui using DirectX 11.
/// See https://github.com/ocornut/imgui/blob/master/examples/imgui_impl_dx11.cpp for the original implementation.
/// </summary>
[SuppressMessage(
    "StyleCop.CSharp.LayoutRules",
    "SA1519:Braces should not be omitted from multi-line child statement",
    Justification = "Multiple fixed/using scopes")]
internal unsafe partial class Dx11Renderer
{
    /// <summary>Acquires an owned reference to a secondary viewport's current back buffer.</summary>
    /// <remarks>The caller must exclude viewport destruction, resize, and other renderer operations.</remarks>
    /// <param name="rendererUserData">The live viewport's renderer GCHandle.</param>
    /// <returns>An independently retained texture reference, or an empty reference during recovery.</returns>
    public ComPtr<ID3D11Texture2D> GetViewportBackBuffer(nint rendererUserData)
    {
        var data = ViewportData.TryAttach((void*)rendererUserData)
                   ?? throw new InvalidOperationException("The viewport renderer is not initialized.");
        return data.GetBackBuffer(this);
    }

    private class ViewportHandler : IDisposable
    {
        private readonly Dx11Renderer renderer;

        [SuppressMessage("ReSharper", "NotAccessedField.Local", Justification = "Keeping reference alive")]
        private readonly ImGuiViewportHelpers.CreateWindowDelegate cwd;

        public ViewportHandler(Dx11Renderer renderer)
        {
            this.renderer = renderer;

            var pio = ImGui.GetPlatformIO();
            pio.RendererCreateWindow = Marshal.GetFunctionPointerForDelegate(this.cwd = this.OnCreateWindow).ToPointer();
            pio.RendererDestroyWindow = (delegate* unmanaged<ImGuiViewportPtr, void>)&OnDestroyWindow;
            pio.RendererSetWindowSize = (delegate* unmanaged<ImGuiViewportPtr, Vector2, void>)&OnSetWindowSize;
            pio.RendererRenderWindow = (delegate* unmanaged<ImGuiViewportPtr, nint, void>)&OnRenderWindow;
            pio.RendererSwapBuffers = (delegate* unmanaged<ImGuiViewportPtr, nint, void>)&OnSwapBuffers;
        }

        ~ViewportHandler() => ReleaseUnmanagedResources();

        public void Dispose()
        {
            ReleaseUnmanagedResources();
            GC.SuppressFinalize(this);
        }

        private static void ReleaseUnmanagedResources()
        {
            var pio = ImGui.GetPlatformIO();
            pio.RendererCreateWindow = null;
            pio.RendererDestroyWindow = null;
            pio.RendererSetWindowSize = null;
            pio.RendererRenderWindow = null;
            pio.RendererSwapBuffers = null;
        }

        [UnmanagedCallersOnly]
        private static void OnDestroyWindow(ImGuiViewportPtr viewport)
        {
            var data = ViewportData.TryAttach(viewport.RendererUserData);
            viewport.RendererUserData = null;
            try
            {
                data?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to release a secondary viewport.");
            }
        }

        [UnmanagedCallersOnly]
        private static void OnSetWindowSize(ImGuiViewportPtr viewport, Vector2 size) =>
            ViewportData.TryAttach(viewport.RendererUserData)?.RequestResize(size);

        [UnmanagedCallersOnly]
        private static void OnRenderWindow(ImGuiViewportPtr viewport, nint v) =>
            ViewportData.TryAttach(viewport.RendererUserData)?.DrawSecondary(viewport.DrawData);

        [UnmanagedCallersOnly]
        private static void OnSwapBuffers(ImGuiViewportPtr viewport, nint v) =>
            ViewportData.TryAttach(viewport.RendererUserData)?.PresentSecondary();

        private void OnCreateWindow(ImGuiViewportPtr viewport)
        {
            // PlatformHandleRaw should always be a HWND, whereas PlatformHandle might be a higher-level handle (e.g. GLFWWindow*, SDL_Window*).
            // Some backend will leave PlatformHandleRaw NULL, in which case we assume PlatformHandle will contain the HWND.
            var hWnd = viewport.PlatformHandleRaw;
            if (hWnd == null)
                hWnd = viewport.PlatformHandle;
            if (this.renderer.removalReason != 0)
                return;

            try
            {
                // ImGui marks the window created even on failure. Keep the pending request
                // on the viewport itself so destroying the window also cancels any retry.
                var data = new ViewportData(this.renderer, (HWND)hWnd);
                viewport.RendererUserData = data.Handle;
                data.TryPrepare();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to initialize secondary viewport data.");
            }
        }
    }

    private sealed class ViewportData : IDisposable
    {
        private readonly Dx11Renderer parent;
        private readonly bool gameMain;
        private readonly HWND window;

        private GCHandle selfGcHandle;
        private ComPtr<IDXGISwapChain> swapChain;
        private ComPtr<ID3D11Texture2D> renderTarget;
        private ComPtr<ID3D11RenderTargetView> renderTargetView;
        private ComPtr<IDCompositionVisual> dcompVisual;
        private ComPtr<IDCompositionTarget> dcompTarget;

        private int width;
        private int height;
        private Vector2? requestedSize;
        private int? failedFrame;
        private int setupRetryFrames;
        private bool stopped;

        public ViewportData(Dx11Renderer parent, HWND window)
        {
            this.parent = parent;
            this.window = window;
            this.selfGcHandle = GCHandle.Alloc(this);
        }

        public ViewportData(Dx11Renderer parent, IDXGISwapChain* swapChain, D3D11_TEXTURE2D_DESC? gameTarget)
        {
            this.parent = parent;
            if (gameTarget is { } target)
            {
                this.gameMain = true;
                this.swapChain = new(swapChain);
                this.width = (int)target.Width;
                this.height = (int)target.Height;
            }
            else
            {
                this.SetChain(swapChain, null, null);
            }

            this.selfGcHandle = GCHandle.Alloc(this);
        }

        public IDXGISwapChain* SwapChain => this.swapChain;

        public void* Handle => GCHandle.ToIntPtr(this.selfGcHandle).ToPointer();

        private DXGI_FORMAT RtvFormat => this.parent.rtvFormat;

        private bool RetryPending => this.failedFrame is { } frame &&
                                     unchecked(ImGui.GetFrameCount() - frame) < Math.Max(1, this.setupRetryFrames);

        public static ViewportData? TryAttach(void* handle)
        {
            if (handle == null)
                return null;

            try
            {
                return GCHandle.FromIntPtr((nint)handle).Target as ViewportData;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (!this.selfGcHandle.IsAllocated)
                return;

            this.stopped = true;
            this.ResetBuffers();
            this.dcompVisual.Reset();
            this.dcompTarget.Reset();
            this.swapChain.Reset();
            this.selfGcHandle.Free();
        }

        public ComPtr<ID3D11Texture2D> GetBackBuffer(Dx11Renderer renderer)
        {
            if (!ReferenceEquals(this.parent, renderer))
                throw new InvalidOperationException("The viewport belongs to another renderer.");
            if (this.stopped)
                throw new InvalidOperationException("The viewport renderer is no longer available.");
            if (this.failedFrame.HasValue || this.requestedSize.HasValue)
                return default;
            if (this.width < 1 || this.height < 1)
                throw new InvalidOperationException("The viewport has no drawable back buffer.");

            // Capture may precede the viewport's first draw, so initialize its target on demand.
            this.EnsureRenderTarget();
            return new(this.renderTarget.Get());
        }

        public void Draw(ImDrawDataPtr drawData, bool clearRenderTarget, CallbackPass pass = CallbackPass.Direct)
        {
            if (this.width < 1 || this.height < 1)
                return;

            this.EnsureRenderTarget();
            this.parent.RenderDrawDataInternal(
                this.renderTarget,
                this.renderTargetView,
                drawData,
                clearRenderTarget,
                pass,
                secondary: !ReferenceEquals(this, this.parent.mainViewport));
        }

        public void ReplaceGameChain(IDXGISwapChain* chain)
        {
            if (this.SwapChain == chain)
                return;

            this.swapChain.Reset();
            this.swapChain = new(chain);
        }

        public void DrawGameTexture(ID3D11Texture2D* texture, ImDrawDataPtr drawData)
        {
            // The main game pass never clears. A callback-only list still needs to run.
            if (drawData.IsNull || !drawData.Valid || drawData.CmdListsCount == 0)
                return;

            // The game releases its buffer before calling its resize routine. Neither
            // this view nor its backing texture may survive the guarded render pass.
            using var view = default(ComPtr<ID3D11RenderTargetView>);
            this.parent.device.Get()->CreateRenderTargetView((ID3D11Resource*)texture, null, view.GetAddressOf()).ThrowOnError();
            if (view.IsEmpty())
                throw new InvalidOperationException("The game texture has no render target view.");

            this.parent.RenderDrawDataInternal(texture, view, drawData, false, this.parent.MainCallbackPass);
        }

        public void RequestResize(Vector2 size)
        {
            if (this.requestedSize != size)
                this.setupRetryFrames = 0;

            this.requestedSize = size;
            this.TryPrepare();
        }

        public bool TryPrepare()
        {
            if (this.stopped || this.parent.removalReason != 0 || this.RetryPending)
                return false;

            try
            {
                if (this.swapChain.IsEmpty())
                {
                    if (!this.parent.dcompDevice.IsEmpty())
                    {
                        try
                        {
                            this.CreateDComposition();
                        }
                        catch (Exception)
                        {
                            if (this.CheckRemoval())
                                return false;
                        }
                    }

                    if (this.swapChain.IsEmpty())
                        this.CreateWindowChain();
                    this.setupRetryFrames = 0;
                }

                if (this.requestedSize is { } size)
                {
                    // A minimized window has no new drawable size. Keep the old dimensions
                    // private until a positive request succeeds.
                    if (size.X < 1 || size.Y < 1)
                        return false;

                    this.ResizeBuffers((int)size.X, (int)size.Y, true);
                    this.requestedSize = null;
                    this.setupRetryFrames = 0;
                }

                return this.width > 0 && this.height > 0;
            }
            catch (Exception ex)
            {
                this.FailSecondary(ex);
                // Retry next frame, then space out repeated factory or resize failures
                // while the other windows continue drawing under the same device guard.
                if (!this.stopped)
                    this.setupRetryFrames = Math.Clamp(this.setupRetryFrames * 2, 1, 16);
                return false;
            }
        }

        public FrameTimingOutcome DrawSecondary(ImDrawDataPtr drawData, FrameTimingProbe probe = default)
        {
            if (!this.TryPrepare())
                return FrameTimingOutcome.Skipped;

            try
            {
                using var draw = new FrameTimingSpanScope(probe.Begin(FrameTimingSpan.SecondaryDraw));
                this.Draw(drawData, true);
                var outcome = this.parent.removalReason == 0 ? FrameTimingOutcome.Completed : FrameTimingOutcome.Suspended;
                draw.End(outcome);
                return outcome;
            }
            catch (Exception ex)
            {
                this.FailSecondary(ex);
                return FrameTimingOutcome.Failed;
            }
        }

        public FrameTimingOutcome PresentSecondary(FrameTimingProbe probe = default)
        {
            if (this.RetryPending || this.stopped || this.requestedSize.HasValue || this.parent.removalReason != 0 ||
                this.width < 1 || this.height < 1 || this.swapChain.IsEmpty())
                return FrameTimingOutcome.Skipped;

            try
            {
                using var present = new FrameTimingSpanScope(probe.Begin(FrameTimingSpan.SecondaryPresent));
                var status = this.swapChain.Get()->Present(0, 0);
                present.End(status.FAILED ? FrameTimingOutcome.Failed : FrameTimingOutcome.Completed, (int)status);
                status.ThrowOnError();
                this.failedFrame = null;
                return FrameTimingOutcome.Completed;
            }
            catch (Exception ex)
            {
                this.FailSecondary(ex);
                return FrameTimingOutcome.Failed;
            }
        }

        public void ResetBuffers()
        {
            this.renderTargetView.Reset();
            this.renderTarget.Reset();
        }

        public void ResizeBuffers(int newWidth, int newHeight, bool resizeSwapChain)
        {
            this.ResetBuffers();

            if (resizeSwapChain && newWidth > 0 && newHeight > 0 && !this.swapChain.IsEmpty())
            {
                DXGI_SWAP_CHAIN_DESC desc;
                this.swapChain.Get()->GetDesc(&desc).ThrowOnError();
                this.swapChain.Get()->ResizeBuffers(
                    desc.BufferCount,
                    (uint)newWidth,
                    (uint)newHeight,
                    DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
                    desc.Flags).ThrowOnError();
            }

            this.width = newWidth;
            this.height = newHeight;
        }

        private void CreateDComposition()
        {
            var renderer = this.parent;
            var hWnd = this.window;
            var mvsd = default(DXGI_SWAP_CHAIN_DESC);
            renderer.mainViewport.SwapChain->GetDesc(&mvsd).ThrowOnError();

            using var dxgiFactory = default(ComPtr<IDXGIFactory4>);
            fixed (Guid* piidFactory = &IID.IID_IDXGIFactory4)
            {
#if DEBUG
                DirectX.CreateDXGIFactory2(
                    DXGI.DXGI_CREATE_FACTORY_DEBUG,
                    piidFactory,
                    (void**)dxgiFactory.GetAddressOf()).ThrowOnError();
#else
                DirectX.CreateDXGIFactory1(piidFactory, (void**)dxgiFactory.GetAddressOf()).ThrowOnError();
#endif
            }

            RECT rc;
            if (!GetWindowRect(hWnd, &rc) || rc.right == rc.left || rc.bottom == rc.top)
                rc = new(0, 0, 4, 4);

            using var swapChain1 = default(ComPtr<IDXGISwapChain1>);
            var sd1 = new DXGI_SWAP_CHAIN_DESC1
            {
                Width = (uint)(rc.right - rc.left),
                Height = (uint)(rc.bottom - rc.top),
                Format = renderer.rtvFormat,
                Stereo = false,
                SampleDesc = new(1, 0),
                BufferUsage = DXGI.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = Math.Max(2u, mvsd.BufferCount),
                Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
                AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_PREMULTIPLIED,
                Flags = 0,
            };
            dxgiFactory.Get()->CreateSwapChainForComposition(
                (IUnknown*)renderer.device.Get(),
                &sd1,
                null,
                swapChain1.GetAddressOf()).ThrowOnError();

            if (ReShadePeeler.PeelSwapChain(&swapChain1))
            {
                swapChain1.Get()->ResizeBuffers(sd1.BufferCount, sd1.Width, sd1.Height, sd1.Format, sd1.Flags)
                    .ThrowOnError();
            }

            using var dcTarget = default(ComPtr<IDCompositionTarget>);
            renderer.dcompDevice.Get()->CreateTargetForHwnd(hWnd, BOOL.TRUE, dcTarget.GetAddressOf()).ThrowOnError();
            if (dcTarget.IsEmpty())
                throw new InvalidOperationException("DirectComposition returned an empty window target.");

            using var dcVisual = default(ComPtr<IDCompositionVisual>);
            renderer.dcompDevice.Get()->CreateVisual(dcVisual.GetAddressOf()).ThrowOnError();

            dcVisual.Get()->SetContent((IUnknown*)swapChain1.Get()).ThrowOnError();
            dcTarget.Get()->SetRoot(dcVisual).ThrowOnError();
            renderer.dcompDevice.Get()->Commit().ThrowOnError();

            using var swapChain = default(ComPtr<IDXGISwapChain>);
            swapChain1.As(&swapChain).ThrowOnError();
            this.SetChain(swapChain, dcVisual, dcTarget);
        }

        private void CreateWindowChain()
        {
            using var dxgiFactory = default(ComPtr<IDXGIFactory>);
            fixed (Guid* piidFactory = &IID.IID_IDXGIFactory)
            {
#if DEBUG
                DirectX.CreateDXGIFactory2(
                    DXGI.DXGI_CREATE_FACTORY_DEBUG,
                    piidFactory,
                    (void**)dxgiFactory.GetAddressOf()).ThrowOnError();
#else
                DirectX.CreateDXGIFactory(piidFactory, (void**)dxgiFactory.GetAddressOf()).ThrowOnError();
#endif
            }

            // Create swapchain
            using var swapChain = default(ComPtr<IDXGISwapChain>);
            var desc = new DXGI_SWAP_CHAIN_DESC
            {
                BufferDesc =
                {
                    Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                },
                SampleDesc = new(1, 0),
                BufferUsage = DXGI.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = 1,
                OutputWindow = this.window,
                Windowed = true,
                SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_DISCARD,
            };
            dxgiFactory.Get()->CreateSwapChain((IUnknown*)this.parent.device.Get(), &desc, swapChain.GetAddressOf())
                .ThrowOnError();

            if (ReShadePeeler.PeelSwapChain(&swapChain))
            {
                swapChain.Get()->ResizeBuffers(
                        desc.BufferCount,
                        desc.BufferDesc.Width,
                        desc.BufferDesc.Height,
                        desc.BufferDesc.Format,
                        desc.Flags)
                    .ThrowOnError();
            }

            this.SetChain(swapChain, null, null);
        }

        private void SetChain(IDXGISwapChain* chain, IDCompositionVisual* visual, IDCompositionTarget* target)
        {
            DXGI_SWAP_CHAIN_DESC desc;
            chain->GetDesc(&desc).ThrowOnError();
            this.swapChain = new(chain);
            if (visual is not null)
                this.dcompVisual = new(visual);
            if (target is not null)
                this.dcompTarget = new(target);
            this.width = (int)desc.BufferDesc.Width;
            this.height = (int)desc.BufferDesc.Height;
        }

        private void FailSecondary(Exception ex)
        {
            // A retained back buffer can cause DXGI_ERROR_INVALID_CALL while the
            // renderer is healthy. Only its removal query can suspend other windows.
            this.stopped = this.CheckRemoval() || !IsWindow(this.window) ||
                           ex.HResult is DXGI.DXGI_ERROR_UNSUPPORTED or E.E_NOTIMPL;
            if (!this.failedFrame.HasValue)
                Log.Warning(ex, "Failed to render a secondary viewport.");
            this.failedFrame = ImGui.GetFrameCount();
        }

        private bool CheckRemoval()
        {
            if (this.parent.removalReason == 0)
            {
                var reason = (int)this.parent.device.Get()->GetDeviceRemovedReason();
                this.parent.RecordDeviceCheck(FrameTimingRecorder.Instance.Details?.Gpu, RendererDeviceCheck.FailureCheck, reason);
            }

            return this.parent.removalReason != 0;
        }

        private void EnsureRenderTarget()
        {
            if (this.gameMain)
                throw new InvalidOperationException("The main game texture must be supplied for each operation.");

            if (!this.renderTarget.IsEmpty() && !this.renderTargetView.IsEmpty())
                return;

            this.ResetBuffers();

            fixed (ID3D11Texture2D** pprt = &this.renderTarget.GetPinnableReference())
            fixed (ID3D11RenderTargetView** pprtv = &this.renderTargetView.GetPinnableReference())
            {
                if (this.swapChain.IsEmpty())
                {
                    var desc = new D3D11_TEXTURE2D_DESC
                    {
                        Width = (uint)this.width,
                        Height = (uint)this.height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = this.RtvFormat,
                        SampleDesc = new(1, 0),
                        Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                        BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                        CPUAccessFlags = 0,
                        MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_SHARED_NTHANDLE,
                    };
                    this.parent.device.Get()->CreateTexture2D(&desc, null, pprt).ThrowOnError();
                }
                else
                {
                    fixed (Guid* piid = &IID.IID_ID3D11Texture2D)
                    {
                        this.swapChain.Get()->GetBuffer(0u, piid, (void**)pprt)
                            .ThrowOnError();
                    }
                }

                this.parent.device.Get()->CreateRenderTargetView((ID3D11Resource*)*pprt, null, pprtv).ThrowOnError();
            }
        }
    }
}
