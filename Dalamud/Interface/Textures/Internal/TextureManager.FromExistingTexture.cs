using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Dalamud.Utility.TerraFxCom;
using Dalamud.Utility.Timing;

using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using ReadbackImage = (Dalamud.Interface.Textures.RawImageSpecification Specification, byte[] RawData);

namespace Dalamud.Interface.Textures.Internal;

/// <summary>Service responsible for loading and disposing ImGui texture wraps.</summary>
internal sealed partial class TextureManager
{
    /// <inheritdoc/>
    unsafe nint ITextureProvider.ConvertToKernelTexture(IDalamudTextureWrap wrap, bool leaveWrapOpen) =>
        (nint)this.ConvertToKernelTexture(wrap, leaveWrapOpen);

    /// <inheritdoc cref="ITextureProvider.ConvertToKernelTexture"/>
    public unsafe Texture* ConvertToKernelTexture(IDalamudTextureWrap wrap, bool leaveWrapOpen = false)
    {
        const TextureFlags unknownForceAcceptFlag = (TextureFlags)0x1000;
        // CreateTexture2D:
        //   if ((flags & 0x1800) || someFunction(gtex, 0)) {
        //     someFunction2(gtex Notifier part);
        //     return gtex;
        //   }
        // 0x800: Immutable; might be incorrect
        // What does 0x1000 do? idk but:
        //   1. skips `someFunction`
        //   2. `someFunction2` does not touch `flags`
        // so the value of `flags` does not matter, for now (7.50hf1)

        using var wrapAux = new WrapAux(wrap, leaveWrapOpen);
        this.CheckRenderDevice();

        var flags = TextureFlags.TextureType2D | unknownForceAcceptFlag | TextureFlags.UserManaged;
        if (wrapAux.Desc.Usage == D3D11_USAGE.D3D11_USAGE_IMMUTABLE)
            flags |= TextureFlags.Immutable;
        if (wrapAux.Desc.Usage == D3D11_USAGE.D3D11_USAGE_DYNAMIC)
            flags |= TextureFlags.ReadWrite;
        if ((wrapAux.Desc.CPUAccessFlags & (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ) != 0)
            flags |= TextureFlags.CpuRead;
        if ((wrapAux.Desc.BindFlags & (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET) != 0)
            flags |= TextureFlags.TextureRenderTarget;
        if ((wrapAux.Desc.BindFlags & (uint)D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL) != 0)
            flags |= TextureFlags.TextureDepthStencil;
        if (wrapAux.Desc.ArraySize != 1)
            throw new NotSupportedException("TextureArray2D is currently not supported.");

        var gtex = Texture.CreateTexture2D(
            (int)wrapAux.Desc.Width,
            (int)wrapAux.Desc.Height,
            (byte)wrapAux.Desc.MipLevels,
            0, // instructs the game to skip preprocessing it seems
            flags,
            0);

        if (gtex is null)
            throw new($"{nameof(Texture.CreateTexture2D)} failed");

        gtex->Flags &= ~unknownForceAcceptFlag;

        // Kernel::Texture owns these resources. We're passing the ownership to them.
        wrapAux.TexPtr->AddRef();
        wrapAux.SrvPtr->AddRef();

        // Not sure this is needed
        gtex->TextureFormat = wrapAux.Desc.Format switch
        {
            DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT => TextureFormat.R32G32B32A32_FLOAT,
            DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT => TextureFormat.R16G16B16A16_FLOAT,
            DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT => TextureFormat.R32G32_FLOAT,
            DXGI_FORMAT.DXGI_FORMAT_R16G16_FLOAT => TextureFormat.R16G16_FLOAT,
            DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT => TextureFormat.R32_FLOAT,
            DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS => TextureFormat.D24_UNORM_S8_UINT,
            DXGI_FORMAT.DXGI_FORMAT_R16_TYPELESS => TextureFormat.D16_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_A8_UNORM => TextureFormat.A8_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_BC1_UNORM => TextureFormat.BC1_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_BC2_UNORM => TextureFormat.BC2_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_BC3_UNORM => TextureFormat.BC3_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_BC5_UNORM => TextureFormat.BC5_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_B4G4R4A4_UNORM => TextureFormat.B4G4R4A4_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_B5G5R5A1_UNORM => TextureFormat.B5G5R5A1_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM => TextureFormat.B8G8R8A8_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM => TextureFormat.B8G8R8X8_UNORM,
            DXGI_FORMAT.DXGI_FORMAT_BC7_UNORM => TextureFormat.BC7_UNORM,
            _ => 0,
        };

        gtex->D3D11Texture2D = wrapAux.TexPtr;
        gtex->D3D11ShaderResourceView = wrapAux.SrvPtr;
        return gtex;
    }

    /// <inheritdoc/>
    bool ITextureProvider.IsDxgiFormatSupportedForCreateFromExistingTextureAsync(int dxgiFormat) =>
        this.IsDxgiFormatSupportedForCreateFromExistingTextureAsync((DXGI_FORMAT)dxgiFormat);

    /// <inheritdoc cref="ITextureProvider.IsDxgiFormatSupportedForCreateFromExistingTextureAsync"/>
    public unsafe bool IsDxgiFormatSupportedForCreateFromExistingTextureAsync(DXGI_FORMAT dxgiFormat)
    {
        switch (dxgiFormat)
        {
            // https://learn.microsoft.com/en-us/windows/win32/api/dxgiformat/ne-dxgiformat-dxgi_format
            // Video formats requiring use of another DXGI_FORMAT when using with CreateRenderTarget
            case DXGI_FORMAT.DXGI_FORMAT_AYUV:
            case DXGI_FORMAT.DXGI_FORMAT_NV12:
            case DXGI_FORMAT.DXGI_FORMAT_P010:
            case DXGI_FORMAT.DXGI_FORMAT_P016:
            case DXGI_FORMAT.DXGI_FORMAT_NV11:
                return false;
        }

        D3D11_FORMAT_SUPPORT supported;
        if (this.device.Get()->CheckFormatSupport(dxgiFormat, (uint*)&supported).FAILED)
            return false;

        const D3D11_FORMAT_SUPPORT required =
            D3D11_FORMAT_SUPPORT.D3D11_FORMAT_SUPPORT_TEXTURE2D
            | D3D11_FORMAT_SUPPORT.D3D11_FORMAT_SUPPORT_RENDER_TARGET;
        return (supported & required) == required;
    }

    /// <inheritdoc/>
    public async Task<IDalamudTextureWrap> CreateFromExistingTextureAsync(
        IDalamudTextureWrap wrap,
        TextureModificationArgs args = default,
        bool leaveWrapOpen = false,
        string? debugName = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await this.CreateFromRetainedTextureAsync(
                wrap.CreateWrapSharingLowLevelResource(), args, debugName, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!leaveWrapOpen)
                ReleaseConversionInput(wrap);
        }
    }

    /// <inheritdoc/>
    Task<IDalamudTextureWrap> ITextureProvider.CreateFromImGuiViewportAsync(
        ImGuiViewportTextureArgs args,
        string? debugName,
        CancellationToken cancellationToken) =>
        this.CreateFromImGuiViewportAsync(args, null, debugName, cancellationToken);

    /// <inheritdoc cref="ITextureProvider.CreateFromImGuiViewportAsync"/>
    public Task<IDalamudTextureWrap> CreateFromImGuiViewportAsync(
        ImGuiViewportTextureArgs args,
        LocalPlugin? ownerPlugin,
        string? debugName = null,
        CancellationToken cancellationToken = default)
    {
        args.ThrowOnInvalidValues();
        if (!cancellationToken.IsCancellationRequested && GetRenderDeviceError(this.interfaceManager.Backend) is { } error)
            return Task.FromException<IDalamudTextureWrap>(error);

        var t = new ViewportTextureWrap(
            args, debugName, ownerPlugin, cancellationToken, this.interfaceManager.RenderQueueShutdown);
        t.QueueUpdate();
        return t.FirstUpdateTask;
    }

    /// <inheritdoc/>
    public async Task<(RawImageSpecification Specification, byte[] RawData)> GetRawImageAsync(
        IDalamudTextureWrap wrap,
        TextureModificationArgs args = default,
        bool leaveWrapOpen = false,
        CancellationToken cancellationToken = default)
    {
        using var original = leaveWrapOpen ? null : wrap;
        cancellationToken.ThrowIfCancellationRequested();
        using var retained = wrap.CreateWrapSharingLowLevelResource();
        return await this.GetRetainedRawImageAsync(retained, args, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<(int MipLevels, (RawImageSpecification Specification, byte[] RawData)[] Images)>
        GetAllRawImagesAsync(
            IDalamudTextureWrap wrap, bool leaveWrapOpen = false, CancellationToken cancellationToken = default)
    {
        using var original = leaveWrapOpen ? null : wrap;
        cancellationToken.ThrowIfCancellationRequested();
        using var retained = wrap.CreateWrapSharingLowLevelResource();
        return await this.GetAllRetainedRawImagesAsync(retained, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Preserves the texture request's outcome if plugin cleanup fails, as the loader does for its inputs.</summary>
    /// <param name="input">The owned input.</param>
    internal static void ReleaseConversionInput(IDisposable input)
    {
        try
        {
            input.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to dispose a texture conversion input");
        }
    }

    /// <summary>Checks whether copying the entire resource preserves the conversion shader's result.</summary>
    /// <param name="args">The requested conversion.</param>
    /// <param name="source">The retained source texture.</param>
    /// <param name="view">The view the shader would sample.</param>
    /// <param name="target">The independently allocated conversion target.</param>
    /// <returns>Whether the conversion can use a direct copy.</returns>
    internal static bool CanCopyTextureDirectly(
        TextureModificationArgs args,
        in D3D11_TEXTURE2D_DESC source,
        in D3D11_SHADER_RESOURCE_VIEW_DESC view,
        in D3D11_TEXTURE2D_DESC target)
    {
        return args.IsCompleteSourceCopy(source)
               && IsSingleRgba8Image(source)
               && view.ViewDimension == D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D
               && view.Format == source.Format
               && view.Texture2D.MostDetailedMip == 0
               && view.Texture2D.MipLevels == 1
               && IsSingleRgba8Image(target)
               && target.Width == source.Width
               && target.Height == source.Height
               && target.Usage == D3D11_USAGE.D3D11_USAGE_DEFAULT;

        static bool IsSingleRgba8Image(in D3D11_TEXTURE2D_DESC desc) =>
            desc.Format == DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM
            && desc.MipLevels == 1 && desc.ArraySize == 1
            && desc.SampleDesc.Count == 1 && desc.SampleDesc.Quality == 0;
    }

    /// <summary>Converts a retained source, transferring ownership to the loader even on rejection.</summary>
    /// <param name="retained">The independent source reference.</param>
    /// <param name="args">The requested conversion.</param>
    /// <param name="debugName">The converted texture's name.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The converted texture.</returns>
    internal Task<IDalamudTextureWrap> CreateFromRetainedTextureAsync(
        IDalamudTextureWrap retained,
        TextureModificationArgs args,
        string? debugName,
        CancellationToken cancellationToken)
    {
        if (this.dynamicPriorityTextureLoader is not { } loader)
        {
            ReleaseConversionInput(retained);
            return Task.FromException<IDalamudTextureWrap>(new ObjectDisposedException(nameof(TextureManager)));
        }

        return loader.LoadWithHandoffAsync<IDalamudTextureWrap>(
            null, (token, completion) => this.PrepareConversion(retained, args, debugName, token, completion),
            cancellationToken, retained);
    }

    /// <summary>Reads the first image while the caller holds the source reference.</summary>
    /// <param name="retained">A stable source borrowed until completion.</param>
    /// <param name="args">The requested conversion.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The first image.</returns>
    internal async Task<(RawImageSpecification Specification, byte[] RawData)> GetRetainedRawImageAsync(
        IDalamudTextureWrap retained, TextureModificationArgs args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var source = new WrapAux(retained, true);
        return await this.GetRawImageAsync(source, args, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads all images while the caller holds the source reference.</summary>
    /// <param name="retained">A stable source borrowed until completion.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The mip count and all images in subresource order.</returns>
    internal async Task<(int MipLevels, (RawImageSpecification Specification, byte[] RawData)[] Images)>
        GetAllRetainedRawImagesAsync(IDalamudTextureWrap retained, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var source = new WrapAux(retained, true);
        CheckSampleCount(source.Desc);
        return await this.RunDuringPresent(
            () =>
            {
                var desc = source.Desc;
                var images = new (RawImageSpecification Specification, byte[] RawData)[desc.ArraySize * desc.MipLevels];
                using var texture = source.NewTexRef();
                this.ReadImages(source, texture, images, cancellationToken);
                return ((int)desc.MipLevels, images);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static void CheckSampleCount(in D3D11_TEXTURE2D_DESC desc)
    {
        if (desc.SampleDesc.Count != 1)
            throw new NotSupportedException("Texture conversion and readback require a single-sample texture.");
    }

    private static unsafe void CopyToStaging(
        ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Resource* resource, D3D11_TEXTURE2D_DESC desc,
        bool single, ID3D11Texture2D** staging)
    {
        var stagingDesc = desc with
        {
            MipLevels = single ? 1u : desc.MipLevels,
            ArraySize = single ? 1u : desc.ArraySize,
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            MiscFlags = 0,
        };
        device->CreateTexture2D(&stagingDesc, null, staging).ThrowOnError();
        using var predicate = new D3D11PredicationScope(context);
        var target = (ID3D11Resource*)*staging;
        if (single)
            context->CopySubresourceRegion(target, 0, 0, 0, 0, resource, 0, null);
        else
            context->CopyResource(target, resource);
    }

    private static unsafe bool TryReadImage(
        ID3D11DeviceContext* context, ID3D11Resource* resource, in D3D11_TEXTURE2D_DESC desc, int index,
        bool poll, CancellationToken cancellationToken, out ReadbackImage image)
    {
        cancellationToken.ThrowIfCancellationRequested();
        D3D11_MAPPED_SUBRESOURCE mapped;
        using var map = FrameTimingDetail.Begin(DetailPhase.ReadbackMap, DetailGroup.Readback, ordinal: index);
        var flags = poll ? (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT : 0;
        var status = context->Map(resource, (uint)index, D3D11_MAP.D3D11_MAP_READ, flags, &mapped);
        if (poll && status == DXGI.DXGI_ERROR_WAS_STILL_DRAWING)
        {
            map.End(DetailResult.Contended, value: status);
            image = default;
            return false;
        }

        status.ThrowOnError();
        try
        {
            map.End();
            cancellationToken.ThrowIfCancellationRequested();
            using var copy = FrameTimingDetail.Begin(DetailPhase.ReadbackCopy, DetailGroup.Readback, ordinal: index);
            var mip = index % (int)desc.MipLevels;
            var specs = new RawImageSpecification(
                Math.Max((int)desc.Width >> mip, 1),
                Math.Max((int)desc.Height >> mip, 1),
                (int)desc.Format,
                checked((int)mapped.RowPitch));
            var bytes = new ReadOnlySpan<byte>(mapped.pData, checked((int)mapped.DepthPitch)).ToArray();
            image = (specs, bytes);
            copy.End(count: bytes.Length);
            return true;
        }
        finally
        {
            using var unmap = FrameTimingDetail.Begin(DetailPhase.ReadbackUnmap, DetailGroup.Readback, ordinal: index);
            context->Unmap(resource, (uint)index);
            unmap.End();
        }
    }

    private static D3D11_TEXTURE2D_DESC DescribeConversionTarget(in D3D11_TEXTURE2D_DESC source, TextureModificationArgs args) =>
        new()
        {
            Width = args.NewWidth == 0
                        ? (uint)MathF.Round((args.Uv1Effective.X - args.Uv0.X) * source.Width)
                        : (uint)args.NewWidth,
            Height = args.NewHeight == 0
                         ? (uint)MathF.Round((args.Uv1Effective.Y - args.Uv0.Y) * source.Height)
                         : (uint)args.NewHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = args.Format == DXGI_FORMAT.DXGI_FORMAT_UNKNOWN ? source.Format : args.Format,
            SampleDesc = new(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
        };

    private DynamicPriorityQueueLoader.LoadResult<IDalamudTextureWrap> PrepareConversion(
        IDalamudTextureWrap retained, TextureModificationArgs args, string? debugName, CancellationToken token, Task completion)
    {
        token.ThrowIfCancellationRequested();
        args.ThrowOnInvalidValues();
        var source = new WrapAux(retained, true);
        try
        {
            CheckSampleCount(source.Desc);
            var transfer = this.TryTransferConversion(source, args, token, completion);
            var texture = transfer ?? this.NoThrottleCreateFromExistingTextureAsync(source, args, token);
            return new(this.FinishConversionAsync(source, args, debugName, token, texture), transfer != null);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private async Task<IDalamudTextureWrap> FinishConversionAsync(
        WrapAux source, TextureModificationArgs args, string? debugName, CancellationToken token, Task<ComPtr<ID3D11Texture2D>> texture)
    {
        // Both dispatch paths borrow the same source until the graphics callback has returned.
        using var owned = source;
        using var tex = await texture.ConfigureAwait(false);
        using var operation = this.EnterRenderOperation(token);
        using var device = source.NewDevRef();
        var desc = tex.GetDesc();
        unsafe
        {
            using var srv = device.CreateShaderResourceView(
                tex, new(tex.Get(), D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D));
            var name = debugName ??
                       $"{nameof(this.CreateFromExistingTextureAsync)}({desc.Width}x{desc.Height}, {args})";
            var result = new UnknownTextureWrap((IUnknown*)srv.Get(), (int)desc.Width, (int)desc.Height, true);
            try
            {
                return this.BlameSetName(result, name);
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
    }

    private unsafe Task<ReadbackImage>? ReadImages(
        in WrapAux source,
        ComPtr<ID3D11Texture2D> texture,
        Span<ReadbackImage> images,
        CancellationToken cancellationToken,
        bool allowPolling = false)
    {
        using var readback = FrameTimingDetail.Begin(DetailPhase.ReadbackTexture, DetailGroup.Readback);
        using var device = source.NewDevRef();
        using var context = source.NewCtxRef();
        using var multithread = default(ComPtr<ID3D11Multithread>);
        _ = context.As(&multithread);
        using var guard = new D3D11GraphicsContext.DeviceGuard(multithread.Get());
        cancellationToken.ThrowIfCancellationRequested();
        var backend = this.ApplyTextureDeviceProtection(device.Get(), multithread.Get());

        var desc = texture.GetDesc();
        using var staging = default(ComPtr<ID3D11Texture2D>);
        var resource = (ID3D11Resource*)texture.Get();
        if ((desc.CPUAccessFlags & (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ) == 0)
        {
            // Only the presenting device is guaranteed to make progress without forcing a flush.
            if (allowPolling && (backend != null || device.Get() == this.device.Get()))
            {
                if (this.TryStageReadback(source, texture, desc, multithread, readback, cancellationToken) is { } pending)
                {
                    // No poll can finish in this phase. An already settled task failed or was canceled during preparation.
                    readback.End(pending.IsCompleted ? DetailResult.Failed : DetailResult.Created);
                    return pending;
                }

                // Rejection can also mean cancellation or terminal shutdown. Only live requests fall back.
                cancellationToken.ThrowIfCancellationRequested();
                this.CheckRenderDevice();
                this.interfaceManager.RenderQueueShutdown.ThrowIfCancellationRequested();
            }

            CopyToStaging(device.Get(), context.Get(), resource, desc, images.Length == 1, staging.GetAddressOf());
            resource = (ID3D11Resource*)staging.Get();
        }

        for (var i = 0; i < images.Length; ++i)
            TryReadImage(context.Get(), resource, desc, i, false, cancellationToken, out images[i]);

        readback.End(count: images.Length);
        return null;
    }

    private unsafe void CopyOrDrawSourceTextureToTarget(
        in WrapAux source,
        TextureModificationArgs args,
        SimpleDrawerImpl simpleDrawer,
        ComPtr<ID3D11Texture2D> target)
    {
        var graphics = simpleDrawer.GetGraphicsContext(source.DevPtr, source.CtxPtr);
        using var deviceGuard = graphics.Lock();
        this.ApplyTextureDeviceProtection(graphics.Device);

        D3D11_SHADER_RESOURCE_VIEW_DESC view;
        source.SrvPtr->GetDesc(&view);
        var targetDesc = target.GetDesc();
        if (CanCopyTextureDirectly(args, source.Desc, view, targetDesc))
        {
            using var predicate = new D3D11PredicationScope(graphics.Context);
            graphics.Context->CopyResource((ID3D11Resource*)target.Get(), source.ResPtr);
            return;
        }

        using var rtv = default(ComPtr<ID3D11RenderTargetView>);
        var rtvDesc = new D3D11_RENDER_TARGET_VIEW_DESC(D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D, targetDesc.Format);
        graphics.Device->CreateRenderTargetView((ID3D11Resource*)target.Get(), &rtvDesc, rtv.GetAddressOf()).ThrowOnError();

        // The conversion shader accepts a Texture2D. An array view (even of one slice) cannot be bound to it.
        using var image = default(ComPtr<ID3D11Texture2D>);
        using var imageView = default(ComPtr<ID3D11ShaderResourceView>);
        if (view.ViewDimension != D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D)
        {
            var desc = source.Desc with
            {
                MipLevels = 1,
                ArraySize = 1,
                Format = view.Format,
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = 0,
                MiscFlags = 0,
            };
            graphics.Device->CreateTexture2D(&desc, null, image.GetAddressOf()).ThrowOnError();
            graphics.Device->CreateShaderResourceView(
                (ID3D11Resource*)image.Get(), null, imageView.GetAddressOf()).ThrowOnError();
        }
        else if (view.Texture2D.MostDetailedMip != 0)
        {
            // The sampler uses LOD 0 relative to the view. Match direct readback even
            // when the supplied view starts at a less detailed mip of the texture.
            view.Texture2D.MostDetailedMip = 0;
            view.Texture2D.MipLevels = 1;
            graphics.Device->CreateShaderResourceView(source.ResPtr, &view, imageView.GetAddressOf()).ThrowOnError();
        }

        using var backup = graphics.Backup();
        if (!image.IsEmpty())
            graphics.Context->CopySubresourceRegion((ID3D11Resource*)image.Get(), 0, 0, 0, 0, source.ResPtr, 0, null);

        graphics.Context->OMSetRenderTargets(1u, rtv.GetAddressOf(), null);
        var srv = imageView.IsEmpty() ? source.SrvPtr : imageView.Get();
        var status = simpleDrawer.Draw(graphics.Context, srv, args, out var needsAlphaPass);
        if (status.FAILED)
            throw new InvalidOperationException("Could not draw the source texture for conversion.") { HResult = status };
        if (needsAlphaPass && !simpleDrawer.StripAlpha(graphics.Context))
            throw new InvalidOperationException("Could not make the converted texture opaque.");
    }

    private async Task<(RawImageSpecification Specification, byte[] RawData)> GetRawImageAsync(
        WrapAux wrapAux,
        TextureModificationArgs args = default,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckSampleCount(wrapAux.Desc);
        using var texture = args.IsCompleteSourceCopy(wrapAux.Desc)
            ? wrapAux.NewTexRef()
            : await this.NoThrottleCreateFromExistingTextureAsync(wrapAux, args, cancellationToken).ConfigureAwait(false);

        var allowPolling = !this.interfaceManager.IsCurrentThreadInPresent;
        Task<ReadbackImage>? pending = null;
        var immediate = await this.RunDuringPresent(
            () =>
            {
                ReadbackImage image = default;
                pending = this.ReadImages(wrapAux, texture, new(ref image), cancellationToken, allowPolling);
                return image;
            },
            cancellationToken).ConfigureAwait(false);
        return pending == null ? immediate : await pending.ConfigureAwait(false);
    }

    private async Task<ComPtr<ID3D11Texture2D>> NoThrottleCreateFromExistingTextureAsync(
        WrapAux source,
        TextureModificationArgs args,
        CancellationToken cancellationToken)
    {
        args.ThrowOnInvalidValues();
        CheckSampleCount(source.Desc);
        using var target = this.CreateConversionTarget(source, args, cancellationToken);
        await this.RunDuringPresent(
            () => this.CopyOrDrawSourceTextureToTarget(source, args, this.SimpleDrawer, target),
            cancellationToken).ConfigureAwait(false);
        return new(target);
    }

    private unsafe ComPtr<ID3D11Texture2D> CreateConversionTarget(
        in WrapAux source, TextureModificationArgs args, CancellationToken cancellationToken)
    {
        // Validate and allocate on the requesting worker. Never keep admission across the wait for a frame.
        using var operation = this.EnterRenderOperation(cancellationToken);
        this.SimpleDrawer.GetGraphicsContext(source.DevPtr, source.CtxPtr);
        using var device = source.NewDevRef();
        return device.CreateTexture2D(DescribeConversionTarget(source.Desc, args));
    }

    /// <summary>Auxiliary data from <see cref="IDalamudTextureWrap"/>.</summary>
    private unsafe struct WrapAux : IDisposable
    {
        public readonly D3D11_TEXTURE2D_DESC Desc;

        private IDalamudTextureWrap? wrapToClose;

        private ComPtr<ID3D11ShaderResourceView> srv;
        private ComPtr<ID3D11Resource> res;
        private ComPtr<ID3D11Texture2D> tex;
        private ComPtr<ID3D11Device> device;
        private ComPtr<ID3D11DeviceContext> context;

        public WrapAux(IDalamudTextureWrap wrap, bool leaveWrapOpen)
        {
            this.wrapToClose = leaveWrapOpen ? null : wrap;

            using var unk = new ComPtr<IUnknown>((IUnknown*)wrap.Handle.Handle);
            ObjectDisposedException.ThrowIf(unk.IsEmpty(), wrap);

            using var srvTemp = default(ComPtr<ID3D11ShaderResourceView>);
            unk.As(&srvTemp).ThrowOnError();

            using var resTemp = default(ComPtr<ID3D11Resource>);
            srvTemp.Get()->GetResource(resTemp.GetAddressOf());
            if (resTemp.IsEmpty())
                throw new InvalidOperationException("The texture view has no resource.");

            using var texTemp = default(ComPtr<ID3D11Texture2D>);
            resTemp.As(&texTemp).ThrowOnError();

            using var deviceTemp = default(ComPtr<ID3D11Device>);
            texTemp.Get()->GetDevice(deviceTemp.GetAddressOf());
            if (deviceTemp.IsEmpty())
                throw new InvalidOperationException("The texture has no owning device.");

            using var contextTemp = default(ComPtr<ID3D11DeviceContext>);
            deviceTemp.Get()->GetImmediateContext(contextTemp.GetAddressOf());
            if (contextTemp.IsEmpty())
                throw new InvalidOperationException("The texture device has no immediate context.");

            fixed (D3D11_TEXTURE2D_DESC* pDesc = &this.Desc)
                texTemp.Get()->GetDesc(pDesc);

            srvTemp.Swap(ref this.srv);
            resTemp.Swap(ref this.res);
            texTemp.Swap(ref this.tex);
            deviceTemp.Swap(ref this.device);
            contextTemp.Swap(ref this.context);
        }

        public ID3D11ShaderResourceView* SrvPtr
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => this.srv.Get();
        }

        public ID3D11Resource* ResPtr
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => this.res.Get();
        }

        public ID3D11Texture2D* TexPtr
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => this.tex.Get();
        }

        public ID3D11Device* DevPtr
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => this.device.Get();
        }

        public ID3D11DeviceContext* CtxPtr
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => this.context.Get();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ComPtr<ID3D11Texture2D> NewTexRef() => new(this.tex);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ComPtr<ID3D11Device> NewDevRef() => new(this.device);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ComPtr<ID3D11DeviceContext> NewCtxRef() => new(this.context);

        public void Dispose()
        {
            this.srv.Reset();
            this.res.Reset();
            this.tex.Reset();
            this.device.Reset();
            this.context.Reset();
            Interlocked.Exchange(ref this.wrapToClose, null)?.Dispose();
        }
    }
}
