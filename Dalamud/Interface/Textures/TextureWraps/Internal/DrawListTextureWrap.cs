using System.Numerics;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Services;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Textures.TextureWraps.Internal;

/// <inheritdoc cref="IDrawListTextureWrap"/>
internal sealed unsafe partial class DrawListTextureWrap : IDrawListTextureWrap, IDeferredDisposable
{
    private readonly TextureManager textureManager;
    private readonly IDalamudTextureWrap emptyTexture;
    private readonly LocalPlugin? plugin;
    private readonly string debugName;

    private readonly DrawLifetime lifetime;
    private readonly D3D11GraphicsContext graphics;
    private readonly Lock viewLock = new();

    private ComPtr<ID3D11Texture2D> tex;
    private ComPtr<ID3D11ShaderResourceView> srv;
    private ComPtr<ID3D11RenderTargetView> rtv;

    private ComPtr<ID3D11Texture2D> texPremultiplied;
    private ComPtr<ID3D11ShaderResourceView> srvPremultiplied;
    private ComPtr<ID3D11RenderTargetView> rtvPremultiplied;

    private int width;
    private int height;
    private DXGI_FORMAT format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM;

    /// <summary>Initializes a new instance of the <see cref="DrawListTextureWrap"/> class.</summary>
    /// <param name="device">Pointer to a D3D11 device. Ownership is taken.</param>
    /// <param name="textureManager">Instance of the <see cref="ITextureProvider"/> class.</param>
    /// <param name="emptyTexture">Texture to use, if <see cref="Width"/> or <see cref="Height"/> is <c>0</c>.</param>
    /// <param name="plugin">Plugin that holds responsible for this texture.</param>
    /// <param name="debugName">Name for debug display purposes.</param>
    public DrawListTextureWrap(
        ComPtr<ID3D11Device> device,
        TextureManager textureManager,
        IDalamudTextureWrap emptyTexture,
        LocalPlugin? plugin,
        string debugName)
    {
        this.textureManager = textureManager;
        this.emptyTexture = emptyTexture;
        this.plugin = plugin;
        this.debugName = debugName;

        if (device.IsEmpty())
            throw new ArgumentNullException(nameof(device));

        using (device)
        {
            this.lifetime = new(this.ReleaseUnmanagedResources);
            using var initial = new ComPtr<ID3D11ShaderResourceView>((ID3D11ShaderResourceView*)emptyTexture.Handle.Handle);
            this.graphics = new(device.Get());
            initial.Swap(ref this.srv);
        }
    }

    /// <summary>Finalizes an instance of the <see cref="DrawListTextureWrap"/> class.</summary>
    ~DrawListTextureWrap() => this.ReleaseUnmanagedResources();

    /// <inheritdoc/>
    public ImTextureID Handle => new(this.srv.Get());

    /// <inheritdoc cref="IDrawListTextureWrap.Width"/>
    public int Width
    {
        get => this.width;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value, nameof(value));
            this.Resize(value, this.height, this.format);
        }
    }

    /// <inheritdoc cref="IDrawListTextureWrap.Height"/>
    public int Height
    {
        get => this.height;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value, nameof(value));
            this.Resize(this.width, value, this.format).ThrowOnError();
        }
    }

    /// <inheritdoc cref="IDrawListTextureWrap.Size"/>
    public Vector2 Size
    {
        get => new(this.width, this.height);
        set
        {
            if (value.X is <= 0 or float.NaN)
                throw new ArgumentOutOfRangeException(nameof(value), value, "X component is invalid.");
            if (value.Y is <= 0 or float.NaN)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Y component is invalid.");
            this.Resize((int)MathF.Ceiling(value.X), (int)MathF.Ceiling(value.Y), this.format).ThrowOnError();
        }
    }

    /// <inheritdoc/>
    public Vector4 ClearColor { get; set; }

    /// <summary>Gets or sets the <see cref="DXGI_FORMAT"/>.</summary>
    public int DxgiFormat
    {
        get => (int)this.format;
        set
        {
            if (!this.textureManager.IsDxgiFormatSupportedForCreateFromExistingTextureAsync((DXGI_FORMAT)value))
            {
                throw new ArgumentException(
                    "Specified format is not a supported rendering target format.",
                    nameof(value));
            }

            this.Resize(this.width, this.Height, (DXGI_FORMAT)value).ThrowOnError();
        }
    }

    /// <inheritdoc/>
    public IDalamudTextureWrap CreateWrapSharingLowLevelResource()
    {
        using var target = this.lifetime.Enter();
        ObjectDisposedException.ThrowIf(!target.Admitted, this);
        lock (this.viewLock)
            return new UnknownTextureWrap((IUnknown*)this.srv.Get(), this.width, this.height, true);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Service<InterfaceManager>.GetNullable(ExceptionPropagationMode.None) is { } im)
            im.EnqueueDeferredDispose(this);
        else
            this.RealDispose();
    }

    /// <inheritdoc/>
    public void RealDispose()
    {
        _ = this.lifetime.Stop();
#pragma warning disable CA1816
        GC.SuppressFinalize(this);
#pragma warning restore CA1816
    }

    /// <inheritdoc/>
    public void Draw(ImDrawListPtr drawListPtr, Vector2 displayPos, Vector2 scale)
    {
        ThreadSafety.AssertMainThread();
        if (drawListPtr.IsNull)
        {
            this.Draw(default(ImDrawDataPtr));
            return;
        }

        var data = new ImDrawData
        {
            Valid = 1,
            CmdListsCount = 1,
            TotalIdxCount = drawListPtr.IdxBuffer.Size,
            TotalVtxCount = drawListPtr.VtxBuffer.Size,
            CmdLists = (ImDrawList**)(&drawListPtr),
            DisplayPos = displayPos,
            FramebufferScale = scale,
        };
        this.DrawCore(new(&data), useTargetSize: true);
    }

    /// <inheritdoc/>
    public void Draw(scoped in ImDrawData drawData)
    {
        fixed (ImDrawData* pDrawData = &drawData)
            this.Draw(new(pDrawData));
    }

    /// <inheritdoc/>
    public void Draw(ImDrawDataPtr drawData) => this.DrawCore(drawData, useTargetSize: false);

    private void DrawCore(ImDrawDataPtr drawData, bool useTargetSize)
    {
        ThreadSafety.AssertMainThread();

        // Managed framework callbacks run outside native-update exclusion. Serialize clearing, drawing,
        // and state restoration with presentation work.
        using var drawScope = ThreadSafety.EnterFramework();
        using var target = this.lifetime.Enter();
        if (!target.Admitted)
            return;

        // A worker may resize between the indexed and conversion passes. Pin one generation
        // without holding the view lock across device entry or rendering.
        using var output = default(ComPtr<ID3D11RenderTargetView>);
        using var intermediate = default(ComPtr<ID3D11RenderTargetView>);
        using var source = default(ComPtr<ID3D11ShaderResourceView>);
        lock (this.viewLock)
        {
            if (this.rtv.IsEmpty())
                return;

            if (useTargetSize)
                drawData.DisplaySize = this.Size;

            this.rtv.CopyTo(output.GetAddressOf());
            if (!drawData.IsNull && drawData.Valid && drawData.CmdListsCount > 0 && drawData.TotalIdxCount > 0 &&
                drawData.TotalVtxCount > 0 && !drawData.CmdLists.IsNull && IsPositiveSize(drawData.DisplaySize) &&
                IsPositiveSize(drawData.FramebufferScale))
            {
                this.rtvPremultiplied.CopyTo(intermediate.GetAddressOf());
                this.srvPremultiplied.CopyTo(source.GetAddressOf());
            }
        }

        this.textureManager.CheckRenderDevice();
        var clearColor = this.ClearColor;
        if (intermediate.IsEmpty())
        {
            // No conversion pass follows. Clear the exposed straight-alpha target directly.
            using var guard = this.graphics.Lock();
            var backend = this.textureManager.CheckOffscreenDevice(this.graphics.Device);
            try
            {
                using var predicate = new D3D11PredicationScope(this.graphics.Context);
                this.graphics.Context->ClearRenderTargetView(output.Get(), (float*)&clearColor);
            }
            catch (Exception e)
            {
                backend?.CheckDeviceFailure(e.HResult);
                throw;
            }

            return;
        }

        // Never wait for service initialization inside framework or device exclusion.
        var renderer = Service<Renderer>.GetNullable();
        if (renderer is null)
            return;

        renderer.Draw(this, drawData, clearColor, intermediate.Get(), source.Get(), output.Get());

        static bool IsPositiveSize(Vector2 size) =>
            size is { X: > 0 and < float.PositiveInfinity, Y: > 0 and < float.PositiveInfinity };
    }

    private void ReleaseUnmanagedResources()
    {
        this.srv.Reset();
        this.tex.Reset();
        this.rtv.Reset();
        this.srvPremultiplied.Reset();
        this.texPremultiplied.Reset();
        this.rtvPremultiplied.Reset();
        this.graphics?.Dispose();
    }

    /// <summary>Resizes the render targets, or selects the empty texture if either dimension is zero.</summary>
    /// <param name="newWidth">New texture width.</param>
    /// <param name="newHeight">New texture height.</param>
    /// <param name="newFormat">New format.</param>
    /// <returns><see cref="S.S_OK"/> if new render targets were installed; <see cref="S.S_FALSE"/> if the empty texture
    /// was selected or the dimensions were unchanged; otherwise, a failing <see cref="HRESULT"/>.</returns>
    private HRESULT Resize(int newWidth, int newHeight, DXGI_FORMAT newFormat)
    {
        using var target = this.lifetime.Enter();
        ObjectDisposedException.ThrowIf(!target.Admitted, this);

        if (newWidth < 0 || newHeight < 0)
            return E.E_INVALIDARG;

        var empty = newWidth == 0 || newHeight == 0;
        if (empty)
        {
            // Empty dimensions alone don't guarantee that the placeholder is installed.
            lock (this.viewLock)
            {
                if (this.width == newWidth && this.height == newHeight &&
                    this.tex.IsEmpty() && this.rtv.IsEmpty() &&
                    this.texPremultiplied.IsEmpty() && this.srvPremultiplied.IsEmpty() && this.rtvPremultiplied.IsEmpty() &&
                    !this.srv.IsEmpty() && this.Handle == this.emptyTexture.Handle)
                    return S.S_FALSE;
            }
        }
        else if (this.width == newWidth && this.height == newHeight)
        {
            return S.S_FALSE;
        }

        // Allocate both alpha variants before replacing any current resources.
        using var tmptex = default(ComPtr<ID3D11Texture2D>);
        using var tmpsrv = empty
                               ? new ComPtr<ID3D11ShaderResourceView>((ID3D11ShaderResourceView*)this.emptyTexture.Handle.Handle)
                               : default;
        using var tmprtv = default(ComPtr<ID3D11RenderTargetView>);
        using var tmptexPremultiplied = default(ComPtr<ID3D11Texture2D>);
        using var tmpsrvPremultiplied = default(ComPtr<ID3D11ShaderResourceView>);
        using var tmprtvPremultiplied = default(ComPtr<ID3D11RenderTargetView>);

        if (empty)
        {
            ReplaceTargets();
            return S.S_FALSE;
        }

        this.textureManager.CheckRenderDevice();

        var tmpTexDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)newWidth,
            Height = (uint)newHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = newFormat,
            SampleDesc = new(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE |
                               D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
            CPUAccessFlags = 0u,
            MiscFlags = 0u,
        };
        var hr = this.graphics.Device->CreateTexture2D(&tmpTexDesc, null, tmptex.GetAddressOf());
        if (hr.FAILED)
            return hr;

        var tmpres = (ID3D11Resource*)tmptex.Get();
        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC(tmptex, D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D);
        hr = this.graphics.Device->CreateShaderResourceView(tmpres, &srvDesc, tmpsrv.GetAddressOf());
        if (hr.FAILED)
            return hr;

        var rtvDesc = new D3D11_RENDER_TARGET_VIEW_DESC(tmptex, D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D);
        hr = this.graphics.Device->CreateRenderTargetView(tmpres, &rtvDesc, tmprtv.GetAddressOf());
        if (hr.FAILED)
            return hr;

        hr = this.graphics.Device->CreateTexture2D(&tmpTexDesc, null, tmptexPremultiplied.GetAddressOf());
        if (hr.FAILED)
            return hr;

        tmpres = (ID3D11Resource*)tmptexPremultiplied.Get();
        srvDesc = new(tmptexPremultiplied, D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D);
        hr = this.graphics.Device->CreateShaderResourceView(tmpres, &srvDesc, tmpsrvPremultiplied.GetAddressOf());
        if (hr.FAILED)
            return hr;

        rtvDesc = new(tmptexPremultiplied, D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D);
        hr = this.graphics.Device->CreateRenderTargetView(tmpres, &rtvDesc, tmprtvPremultiplied.GetAddressOf());
        if (hr.FAILED)
            return hr;

        ReplaceTargets();
        this.textureManager.BlameSetName(this, this.debugName);
        this.textureManager.Blame(this, this.plugin);
        return S.S_OK;

        void ReplaceTargets()
        {
            lock (this.viewLock)
            {
                tmptex.Swap(ref this.tex);
                tmpsrv.Swap(ref this.srv);
                tmprtv.Swap(ref this.rtv);
                tmptexPremultiplied.Swap(ref this.texPremultiplied);
                tmpsrvPremultiplied.Swap(ref this.srvPremultiplied);
                tmprtvPremultiplied.Swap(ref this.rtvPremultiplied);
                this.width = newWidth;
                this.height = newHeight;
                if (!empty)
                    this.format = newFormat;
            }

            // Live draw commands and replayable snapshots may still borrow the old targets.
            var retiredTex = tmptex;
            var retiredSrv = tmpsrv;
            var retiredRtv = tmprtv;
            var retiredTexPremultiplied = tmptexPremultiplied;
            var retiredSrvPremultiplied = tmpsrvPremultiplied;
            var retiredRtvPremultiplied = tmprtvPremultiplied;
            if (Service<InterfaceManager>.GetNullable(ExceptionPropagationMode.None) is { } im)
            {
                tmptex.Detach();
                tmpsrv.Detach();
                tmprtv.Detach();
                tmptexPremultiplied.Detach();
                tmpsrvPremultiplied.Detach();
                tmprtvPremultiplied.Detach();
                im.DeferUntilFrameRetired(() =>
                {
                    retiredSrv.Dispose();
                    retiredRtv.Dispose();
                    retiredTex.Dispose();
                    retiredSrvPremultiplied.Dispose();
                    retiredRtvPremultiplied.Dispose();
                    retiredTexPremultiplied.Dispose();
                });
            }
        }
    }
}
