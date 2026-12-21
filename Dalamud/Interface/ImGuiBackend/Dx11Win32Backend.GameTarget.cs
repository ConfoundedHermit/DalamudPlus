using System.Threading;

using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.ImGuiBackend;

/// <summary>Validates and acquires the live game texture for rendering and viewport reads.</summary>
internal sealed unsafe partial class Dx11Win32Backend
{
    // Only the chain and device are retained. This token is compared against the live
    // kernel field, never dereferenced. Draw and read each take their own short reference.
    private readonly Func<(nint Kernel, nint Chain, nint Texture)>? getGameTarget;
    private nint gameTextureId;
    private Guid targetMarker;
    private long markedGeneration = -1;
    private bool markedTexture;
    private DXGI_FORMAT gameFormat;
    private volatile bool targetIncompatible;

    /// <inheritdoc/>
    public bool IsTargetIncompatible => this.targetIncompatible;

    /// <summary>Gets a value indicating whether this backend draws directly into the game texture.</summary>
    internal bool IsGameBackend => this.getGameTarget != null;

    /// <summary>Gets a value indicating whether Overlay survives final copy on this single-sample format.</summary>
    internal bool SupportsReShadeOverlay => this.gameFormat is DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;

    /// <summary>Gets a value indicating whether this thread is in a non-recursive snapshot transaction.</summary>
    internal bool IsSnapshotLockHeld => this.drawDataLock.IsReadLockHeld || this.drawDataLock.IsWriteLockHeld;

    /// <summary>Gets a value indicating whether an unconsumed game publication is eligible for drawing.</summary>
    internal bool HasGameSnapshot =>
        this.hasSnapshot && !this.RenderingSuspended && Volatile.Read(ref this.gameTextureId) != 0;

    private bool RenderingSuspended => this.IsRenderingTerminated || this.IsResizeInProgress;

    /// <summary>Compares COM identities for diagnostics. A different forwarder can still share the renderer's device.</summary>
    /// <param name="forwarder">The kernel's borrowed D3D11 forwarder, if available.</param>
    /// <returns>The identity comparison, independent of target and plugin texture ownership.</returns>
    internal string CompareForwarderIdentity(nint forwarder) =>
        AreIUnknownEqual(this.Device, (IUnknown*)forwarder) switch
        {
            true => "same",
            false => "different",
            null => "unknown",
        };

    /// <summary>Compares the active game target without touching a previously borrowed texture.</summary>
    /// <param name="swapChain">The current game chain.</param>
    /// <param name="gameTexture">The current game texture.</param>
    /// <returns>Whether both pointers match the last validated target.</returns>
    internal bool MatchesGameTarget(IDXGISwapChain* swapChain, ID3D11Texture2D* gameTexture) =>
        gameTexture != null && this.SwapChain == swapChain && Volatile.Read(ref this.gameTextureId) == (nint)gameTexture;

    /// <summary>Revokes eligibility even on a resize reentered by a snapshot reader or writer.</summary>
    internal void InvalidateGameTarget()
    {
        Volatile.Write(ref this.gameTextureId, 0);
        Interlocked.Increment(ref this.resizeGeneration);
    }

    /// <summary>Checks for a new texture even when the allocator reuses its address after resize.</summary>
    /// <returns>True only after a confirmed marker on a previous texture is absent on this one.</returns>
    internal bool ObserveGameTextureReplacement()
    {
        var generation = Volatile.Read(ref this.resizeGeneration);
        if (this.markedGeneration == generation || this.RenderingSuspended || this.IsSnapshotLockHeld)
            return false;

        using var reader = new SnapshotLock(this, write: false);
        if (this.RenderingSuspended || generation != Volatile.Read(ref this.resizeGeneration))
            return false;

        using var texture = this.AcquireGameTexture();
        if (texture.IsEmpty())
            return false;

        // A resize-flagged event or a successful kernel return can describe the old buffer.
        // Private data is scoped to this backend and holds no reference across ResizeBuffers.
        if (this.targetMarker == Guid.Empty)
            this.targetMarker = Guid.NewGuid();

        var key = this.targetMarker;
        uint size = sizeof(uint);
        uint value = 1;
        var replaced = this.markedTexture && texture.Get()->GetPrivateData(&key, &size, &value) == DXGI.DXGI_ERROR_NOT_FOUND;
        this.markedTexture = texture.Get()->SetPrivateData(&key, sizeof(uint), &value).SUCCEEDED;
        this.markedGeneration = generation;
        return replaced && this.markedTexture && !this.RenderingSuspended && generation == Volatile.Read(ref this.resizeGeneration);
    }

    /// <summary>Validates a replacement on the published device, including a surviving buffer after failed resize.</summary>
    /// <param name="swapChain">The chain observed by the caller.</param>
    /// <param name="gameTexture">The texture observed by the caller.</param>
    /// <returns>Whether this backend can use the live target.</returns>
    internal bool TryUpdateGameTarget(IDXGISwapChain* swapChain, ID3D11Texture2D* gameTexture)
    {
        if (this.getGameTarget is null || this.IsRenderingTerminated)
            return false;

        if (this.MatchesGameTarget(swapChain, gameTexture))
            return true;

        this.InvalidateGameTarget();
        if (swapChain is null || gameTexture is null || this.IsSnapshotLockHeld)
            return false;

        using var device = new DeviceLock(this);
        using var writer = new SnapshotLock(this, write: true);
        this.hasSnapshot = false;
        var generation = Volatile.Read(ref this.resizeGeneration);
        var live = this.getGameTarget();
        if (live.Chain != (nint)swapChain || live.Texture != (nint)gameTexture)
            return false;

        using var chain = new ComPtr<IDXGISwapChain>((IDXGISwapChain*)live.Chain);
        DXGI_SWAP_CHAIN_DESC chainDesc;
        if (chain.Get()->GetDesc(&chainDesc).FAILED)
        {
            this.ObserveDevice(FrameTimingRecorder.Instance.Details?.Gpu, RendererDeviceCheck.FailureCheck);
            return false;
        }

        if (chainDesc.OutputWindow != this.WindowHandle)
            return false;

        // A wrapper can reenter during GetDesc. Reject the earlier borrow before taking a reference.
        if (live != this.getGameTarget() || generation != Volatile.Read(ref this.resizeGeneration))
            return false;

        using var texture = new ComPtr<ID3D11Texture2D>((ID3D11Texture2D*)live.Texture);
        if (!TryDescribeGameTexture(texture, out var desc))
            return false;

        using var owner = default(ComPtr<ID3D11Device>);
        texture.Get()->GetDevice(owner.GetAddressOf());
        if (owner.IsEmpty())
            return false;

        // A proxy can expose a different IUnknown even for a usable resource. A failed
        // view alone is ambiguous too (WARP can return E_OUTOFMEMORY for a foreign texture).
        if (!TryCreateGameView(this.Device, texture, out var status))
        {
            if (this.ObserveDevice(FrameTimingRecorder.Instance.Details?.Gpu, RendererDeviceCheck.FailureCheck) >= 0 &&
                status.FAILED && owner.Get() != this.Device && AreIUnknownEqual(owner.Get(), this.Device) == false &&
                TryCreateGameView(owner, texture, out _) && this.HasIndependentDevice(owner) &&
                live == this.getGameTarget() && generation == Volatile.Read(ref this.resizeGeneration))
            {
                this.targetIncompatible = true;
                this.RenderingTerminated?.Invoke();
            }

            return false;
        }

        if (live != this.getGameTarget() || generation != Volatile.Read(ref this.resizeGeneration))
            return false;

        this.imguiRenderer.OnPostResize(chain, desc);
        if (this.SwapChain != chain.Get())
        {
            this.swapChain.Reset();
            this.swapChain = new(chain.Get());
        }

        if (generation != Volatile.Read(ref this.resizeGeneration))
            return false;

        this.targetWidth = (int)desc.Width;
        this.targetHeight = (int)desc.Height;
        this.gameFormat = desc.Format;
        Volatile.Write(ref this.gameTextureId, live.Texture);
        return true;
    }

    private static bool TryDescribeGameTexture(ID3D11Texture2D* texture, out D3D11_TEXTURE2D_DESC descriptor)
    {
        D3D11_TEXTURE2D_DESC desc;
        texture->GetDesc(&desc);
        descriptor = desc;
        return desc.Width != 0 && desc.Height != 0 && desc.MipLevels == 1 && desc.ArraySize == 1 &&
               desc.SampleDesc.Count == 1 && desc.Format != DXGI_FORMAT.DXGI_FORMAT_UNKNOWN &&
               (desc.BindFlags & (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET) != 0;
    }

    private static bool TryCreateGameView(ID3D11Device* device, ID3D11Texture2D* texture, out HRESULT status)
    {
        using var view = default(ComPtr<ID3D11RenderTargetView>);
        status = device->CreateRenderTargetView((ID3D11Resource*)texture, null, view.GetAddressOf());
        return status.SUCCEEDED && !view.IsEmpty();
    }

    private bool HasIndependentDevice(ID3D11Device* owner)
    {
        using var context = default(ComPtr<ID3D11DeviceContext>);
        owner->GetImmediateContext(context.GetAddressOf());
        if (AreIUnknownEqual(context.Get(), this.DeviceContext) != false ||
            owner->GetDeviceRemovedReason().FAILED)
            return false;

        // When both identities differ, test whether the two interfaces still share the
        // underlying device's private data. Probe only the exceptional replacement path.
        var key = Guid.NewGuid();
        uint marker = 1;
        if (this.Device->SetPrivateData(&key, sizeof(uint), &marker).FAILED)
            return false;

        try
        {
            uint size = sizeof(uint);
            uint value;
            if (this.Device->GetPrivateData(&key, &size, &value).FAILED || size != sizeof(uint) || value != marker)
                return false;

            return owner->GetPrivateData(&key, &size, &value) == DXGI.DXGI_ERROR_NOT_FOUND;
        }
        finally
        {
            this.Device->SetPrivateData(&key, 0, null);
        }
    }

    private ComPtr<IDXGISwapChain> AcquireWindowChain()
    {
        if (!this.IsGameBackend || this.IsSnapshotLockHeld)
            return new(this.SwapChain);

        using var reader = new SnapshotLock(this, write: false);
        return this.RenderingSuspended ? default : new(this.SwapChain);
    }

    private ComPtr<ID3D11Texture2D> AcquireGameTexture()
    {
        var live = this.getGameTarget!();
        if (!this.MatchesGameTarget((IDXGISwapChain*)live.Chain, (ID3D11Texture2D*)live.Texture))
        {
            this.InvalidateGameTarget();
            return default;
        }

        return new((ID3D11Texture2D*)live.Texture);
    }
}
