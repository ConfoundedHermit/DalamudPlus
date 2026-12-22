using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal;

/// <summary>
/// This class manages interaction with the ImGui interface.
/// </summary>
internal unsafe partial class InterfaceManager
{
    // NOTE: Do not use HRESULT as return value type. It appears that .NET marshaller thinks HRESULT needs to be still
    // treated as a type that does not fit into RAX.

    /// <summary>Delegate for <c>DXGISwapChain::on_present(UINT flags, const DXGI_PRESENT_PARAMETERS *params)</c> in
    /// <c>dxgi_swapchain.cpp</c>.</summary>
    /// <param name="swapChain">Pointer to an instance of <c>DXGISwapChain</c>, which happens to be an
    /// <see cref="IDXGISwapChain"/>.</param>
    /// <param name="flags">An integer value that contains swap-chain presentation options. These options are defined by
    /// the <c>DXGI_PRESENT</c> constants.</param>
    /// <param name="presentParams">Optional; DXGI present parameters.</param>
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void ReShadeDxgiSwapChainPresentDelegate(
        ReShadeDxgiSwapChain* swapChain,
        uint flags,
        DXGI_PRESENT_PARAMETERS* presentParams);

    /// <summary>Delegate for <see cref="IDXGISwapChain.Present"/>.
    /// <a href="https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgiswapchain-present">Microsoft
    /// Learn</a>.</summary>
    /// <param name="swapChain">Pointer to an instance of <see cref="IDXGISwapChain"/>.</param>
    /// <param name="syncInterval">An integer that specifies how to synchronize presentation of a frame with the
    /// vertical blank.</param>
    /// <param name="flags">An integer value that contains swap-chain presentation options. These options are defined by
    /// the <c>DXGI_PRESENT</c> constants.</param>
    /// <returns>A <see cref="HRESULT"/> representing the result of the operation.</returns>
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate int DxgiSwapChainPresentDelegate(IDXGISwapChain* swapChain, uint syncInterval, uint flags);

    /// <summary>Detour function for <see cref="IDXGISwapChain.ResizeBuffers"/>.
    /// <a href="https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgiswapchain-resizebuffers">
    /// Microsoft Learn</a>.</summary>
    /// <param name="swapChain">Pointer to an instance of <see cref="IDXGISwapChain"/>.</param>
    /// <param name="bufferCount">The number of buffers in the swap chain (including all back and front buffers).
    /// This number can be different from the number of buffers with which you created the swap chain. This number
    /// can't be greater than <see cref="DXGI.DXGI_MAX_SWAP_CHAIN_BUFFERS"/>. Set this number to zero to preserve the
    /// existing number of buffers in the swap chain. You can't specify less than two buffers for the flip presentation
    /// model.</param>
    /// <param name="width">The new width of the back buffer. If you specify zero, DXGI will use the width of the client
    /// area of the target window. You can't specify the width as zero if you called the
    /// <see cref="IDXGIFactory2.CreateSwapChainForComposition"/> method to create the swap chain for a composition
    /// surface.</param>
    /// <param name="height">The new height of the back buffer. If you specify zero, DXGI will use the height of the
    /// client area of the target window. You can't specify the height as zero if you called the
    /// <see cref="IDXGIFactory2.CreateSwapChainForComposition"/> method to create the swap chain for a composition
    /// surface.</param>
    /// <param name="newFormat">A DXGI_FORMAT-typed value for the new format of the back buffer. Set this value to
    /// <see cref="DXGI_FORMAT.DXGI_FORMAT_UNKNOWN"/> to preserve the existing format of the back buffer. The flip
    /// presentation model supports a more restricted set of formats than the bit-block transfer (bitblt) model.</param>
    /// <param name="swapChainFlags">A combination of <see cref="DXGI_SWAP_CHAIN_FLAG"/>-typed values that are combined
    /// by using a bitwise OR operation. The resulting value specifies options for swap-chain behavior.</param>
    /// <returns>A <see cref="HRESULT"/> representing the result of the operation.</returns>
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate int ResizeBuffersDelegate(
        IDXGISwapChain* swapChain,
        uint bufferCount,
        uint width,
        uint height,
        DXGI_FORMAT newFormat,
        uint swapChainFlags);

    private bool MatchesDisplayRoute(DisplayHooks route, IDXGISwapChain* chain) =>
        route == this.displayHooks && route.IsReady && (nint)chain == route.DisplayChain &&
        this.getGameTarget().Chain == route.GameChain;

    // Validation belongs to the retained installation. A later chain can reuse the same address.
    private bool CanUseGameBuffer((nint Kernel, nint Chain, nint Texture) target, int generation) =>
        Volatile.Read(ref this.displayHooks) is not { NeedsBufferValidation: true } route ||
        route.GameChain != target.Chain || this.ValidateDisplayBuffer(route, target, generation);

    // A standalone replacement can return before the game's texture field changes. Treat that
    // field only as an opaque token until GetBuffer identifies it as the live display buffer.
    private bool ValidateDisplayBuffer(DisplayHooks route, (nint Kernel, nint Chain, nint Texture) target, int generation)
    {
        if (target.Chain == 0 || target.Texture == 0 || this.displayHooks != route || !route.IsReady ||
            route.GameChain != target.Chain || generation != Volatile.Read(ref this.gameTargetGeneration))
            return false;

        if (!route.MatchesBuffer(target.Texture) || this.getGameTarget() != target)
            return false;

        using var guard = this.gameTargetLock.EnterScope();
        if (generation != this.gameTargetGeneration || this.hookCleanupTask != null || this.displayHooks != route || !route.IsReady)
            return false;

        route.NeedsBufferValidation = false;
        return true;
    }

    private FrameTimingOutcome DrawDisplayPublication(Dx11Win32Backend active, FrameTimingProbe timing)
    {
        if (active.IsRenderingTerminated)
            return FrameTimingOutcome.Suspended;

        if (nativePresentDepth != 1 || this.publicationThread != Environment.CurrentManagedThreadId ||
            !this.pendingDisplayDraw || !this.IsGameFrameCurrent(this.publicationGeneration) ||
            !this.HasCurrentSnapshot(active, this.publicationKernel))
            return FrameTimingOutcome.MissingSnapshot;

        this.pendingDisplayDraw = false;
        return this.DrawPublishedFrame(active, this.publicationKernel, this.publicationGeneration, timing);
    }

    private void HandleLegacyPresent(
        DisplayHooks route,
        ReShadeDxgiSwapChainPresentDelegate original,
        ReShadeDxgiSwapChain* swapChain,
        uint flags,
        DXGI_PRESENT_PARAMETERS* presentParams)
    {
        var timing = FrameTimingRecorder.Instance.Begin(
            FrameTimingSource.LegacyReShadePresent, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw);
        var target = FrameTimingTarget.Unknown;
        var outcome = FrameTimingOutcome.Failed;
        try
        {
            using var callback = this.callbackLifetime.Enter();
            var overlayOutcome = FrameTimingOutcome.Shutdown;
            if (!callback.CanUseBackend || presentParams != null)
            {
                // The verified game path uses ordinary Present. Forward other regions untouched.
                timing.RecordPoint(FrameTimingSpan.MainRejected, callback.CanUseBackend ? FrameTimingTarget.Other : FrameTimingTarget.Unknown);
                if (callback.CanUseBackend)
                    overlayOutcome = FrameTimingOutcome.Skipped;
            }
            else
            {
                try
                {
                    overlayOutcome = this.RenderTimedDalamudDraw(swapChain->AsIDxgiSwapChain(), flags, timing, ref target, route);
                }
                catch (Exception ex)
                {
                    overlayOutcome = FrameTimingOutcome.Failed;
                    Log.Error(ex, "Failed to draw before ReShade effects");
                }
            }

            // ReShade owns the system Present call. Time its handler as a separate boundary.
            using var continuation = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.LegacyReShadeContinuation), target);
            original(swapChain, flags, presentParams);
            continuation.End();

            outcome = overlayOutcome;
        }
        finally
        {
            timing.End(outcome, target);
        }
    }

    private int HandleDisplayPresent(
        DisplayHooks route, DxgiSwapChainPresentDelegate original, IDXGISwapChain* swapChain, uint syncInterval, uint flags)
    {
        var timing = FrameTimingRecorder.Instance.Begin(
            FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw);
        var target = FrameTimingTarget.Unknown;
        var outcome = FrameTimingOutcome.Failed;
        try
        {
            using var callback = this.callbackLifetime.Enter();

            var overlayOutcome = FrameTimingOutcome.Shutdown;
            if (!callback.CanUseBackend)
            {
                timing.RecordPoint(FrameTimingSpan.MainRejected);
            }
            else
            {
                try
                {
                    overlayOutcome = this.RenderTimedDalamudDraw(swapChain, flags, timing, ref target, route);
                }
                catch (Exception ex)
                {
                    // A failed first acquisition must still forward this call and allow a later retry.
                    overlayOutcome = FrameTimingOutcome.Failed;
                    Log.Error(ex, "Failed to draw before DXGI Present");
                }
            }

            using var continuation = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.DxgiNativePresent), target);
            var status = original(swapChain, syncInterval, flags);
            // The native status belongs to the continuation. The callback outcome describes overlay work.
            continuation.End(status >= 0 ? FrameTimingOutcome.Completed : FrameTimingOutcome.Failed, status);

            if (target == FrameTimingTarget.Display && nativePresentDepth == 1 &&
                Volatile.Read(ref this.gamePresentActive) == Environment.CurrentManagedThreadId)
                this.observedDisplayResult = true;

            // Display admission excludes TEST. Require S_OK to exclude occlusion and other status codes.
            if (status < 0 && target == FrameTimingTarget.Display && Dx11Renderer.GpuQueries.IsDeviceLost(status) &&
                this.backend is Dx11Win32Backend backend)
                backend.NotifyPresentDeviceLost(swapChain, status);
            else if (overlayOutcome is FrameTimingOutcome.Suspended or FrameTimingOutcome.Contended && status == S.S_OK &&
                     target == FrameTimingTarget.Display && this.backend is Dx11Win32Backend suspended)
                suspended.NotifyPresentAfterDeviceLoss(swapChain);

            outcome = overlayOutcome;
            return status;
        }
        finally
        {
            timing.End(outcome, target);
        }
    }

    private int HandleDisplayResize(
        DisplayHooks route,
        ResizeBuffersDelegate original,
        IDXGISwapChain* swapChain,
        uint bufferCount,
        uint width,
        uint height,
        DXGI_FORMAT newFormat,
        uint swapChainFlags)
    {
        using var callback = this.callbackLifetime.Enter();
        if (!callback.CanUseBackend || !this.MatchesDisplayRoute(route, swapChain))
            return original(swapChain, bufferCount, width, height, newFormat, swapChainFlags);

        var active = this.backend as Dx11Win32Backend;
        // Serialize the announcement with route retirement. A failed display route must retain
        // this installation while its buffer is unresolved, even if callbacks arrive off-thread.
        int? standaloneGeneration = null;
        using (this.gameTargetLock.EnterScope())
        using (this.hookCleanupLock.EnterScope())
        {
            if (this.gameResizeCount == 0 && route == this.displayHooks && route.IsReady)
            {
                Interlocked.Increment(ref this.gameResizeCount);
                standaloneGeneration = Interlocked.Increment(ref this.gameTargetGeneration);
                route.NeedsBufferValidation = true;
            }
        }

        // Kernel resize owns the outer scope and notification, but only DXGI returns the HRESULT.
        if (standaloneGeneration is not { } generation)
            return ForwardResize();

        IDisposable? scope = null;
        try
        {
            try
            {
                if (active?.IsSnapshotLockHeld == true)
                {
                    active.InvalidateGameTarget();
                }
                else
                {
                    using (this.gameAcquisitionLock.EnterScope())
                        active = this.backend as Dx11Win32Backend;
                    scope = active?.BeginResize();
                    this.ResizeBuffers?.InvokeSafely();
                    active?.OnPreResize();
                }
            }
            catch (Exception ex)
            {
                active?.InvalidateGameTarget();
                Log.Error(ex, "Failed to prepare for display resize");
            }

            var result = ForwardResize();
            if (scope != null && active is { IsRenderingTerminated: false } && generation == Volatile.Read(ref this.gameTargetGeneration))
            {
                try
                {
                    // Even a failed call can leave a valid buffer. Never use requested dimensions or
                    // dereference an old kernel field while the game has yet to publish its replacement.
                    using var acquisition = this.gameAcquisitionLock.EnterScope();
                    var live = this.getGameTarget();
                    if (this.ValidateDisplayBuffer(route, live, generation))
                        active.TryUpdateGameTarget((IDXGISwapChain*)live.Chain, (ID3D11Texture2D*)live.Texture);
                }
                catch (Exception ex)
                {
                    active.InvalidateGameTarget();
                    Log.Error(ex, "Failed to validate the display target after resize");
                }
            }

            return result;
        }
        finally
        {
            try
            {
                scope?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to close the display resize scope");
            }

            Interlocked.Decrement(ref this.gameResizeCount);
        }

        int ForwardResize()
        {
            var result = original(swapChain, bufferCount, width, height, newFormat, swapChainFlags);
            // The admitted callback retains the backend even if the native call retired this route.
            active?.CheckDeviceFailure(result);
            return result;
        }
    }

    /// <summary>Represents <c>DXGISwapChain</c> in ReShade.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ReShadeDxgiSwapChain
    {
        // DXGISwapChain only implements IDXGISwapChain4. The only vtable should be that.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IDXGISwapChain* AsIDxgiSwapChain() => (IDXGISwapChain*)Unsafe.AsPointer(ref this);
    }
}
