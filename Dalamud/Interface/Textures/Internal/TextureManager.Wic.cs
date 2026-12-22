using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Textures.Internal.SharedImmediateTextures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Dalamud.Utility.TerraFxCom;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Interface.Textures.Internal;

/// <summary>Service responsible for loading and disposing ImGui texture wraps.</summary>
[SuppressMessage(
    "StyleCop.CSharp.LayoutRules",
    "SA1519:Braces should not be omitted from multi-line child statement",
    Justification = "Multiple fixed blocks")]
internal sealed partial class TextureManager
{
    /// <inheritdoc/>
    public async Task SaveToStreamAsync(
        IDalamudTextureWrap? wrap,
        Guid containerGuid,
        Stream? stream,
        IReadOnlyDictionary<string, object>? props = null,
        bool leaveWrapOpen = false,
        bool leaveStreamOpen = false,
        CancellationToken cancellationToken = default)
    {
        using var ownedStream = leaveStreamOpen ? null : stream;
        using var ownedWrap = leaveWrapOpen ? null : wrap;
        ArgumentNullException.ThrowIfNull(wrap);
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();
        using var retained = wrap.CreateWrapSharingLowLevelResource();
        await this.SaveRetainedToStreamAsync(retained, containerGuid, stream, props, cancellationToken)
                  .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task SaveToFileAsync(
        IDalamudTextureWrap? wrap,
        Guid containerGuid,
        string? path,
        IReadOnlyDictionary<string, object>? props = null,
        bool leaveWrapOpen = false,
        CancellationToken cancellationToken = default)
    {
        using var ownedWrap = leaveWrapOpen ? null : wrap;
        ArgumentNullException.ThrowIfNull(wrap);
        ArgumentNullException.ThrowIfNull(path);
        cancellationToken.ThrowIfCancellationRequested();
        using var retained = wrap.CreateWrapSharingLowLevelResource();
        await this.SaveRetainedToFileAsync(retained, containerGuid, path, props, cancellationToken)
                  .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    IEnumerable<IBitmapCodecInfo> ITextureProvider.GetSupportedImageDecoderInfos() =>
        this.Wic.GetSupportedDecoderInfos();

    /// <inheritdoc/>
    IEnumerable<IBitmapCodecInfo> ITextureReadbackProvider.GetSupportedImageEncoderInfos() =>
        this.Wic.GetSupportedEncoderInfos();

    /// <summary>Encodes a retained view. The caller owns both the view and the stream.</summary>
    /// <inheritdoc cref="SaveToStreamAsync"/>
    internal async Task SaveRetainedToStreamAsync(
        IDalamudTextureWrap wrap,
        Guid containerGuid,
        Stream stream,
        IReadOnlyDictionary<string, object>? props,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var (specs, bytes) = await this.ReadForExportAsync(wrap, cancellationToken).ConfigureAwait(false);
        await Task.Run(
            () => this.EncodeImage(stream, specs, bytes, containerGuid, props, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes a retained view to disk. The caller owns the view.</summary>
    /// <inheritdoc cref="SaveToFileAsync"/>
    internal async Task SaveRetainedToFileAsync(
        IDalamudTextureWrap wrap,
        Guid containerGuid,
        string path,
        IReadOnlyDictionary<string, object>? props,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        var (specs, bytes) = await this.ReadForExportAsync(wrap, cancellationToken).ConfigureAwait(false);
        await Task.Run(
            () => WriteImageFile(
                path,
                stream => this.EncodeImage(stream, specs, bytes, containerGuid, props, cancellationToken),
                File.Replace,
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a texture from the given bytes of an image file. Skips the load throttler; intended to be used
    /// from implementation of <see cref="SharedImmediateTexture"/>s.</summary>
    /// <param name="bytes">The data.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The loaded texture.</returns>
    internal IDalamudTextureWrap NoThrottleCreateFromImage(
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(this.disposeCts.IsCancellationRequested, this);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var handle = bytes.Pin();
            using var stream = this.Wic.CreateIStreamViewOfMemory(handle, bytes.Length);
            return this.Wic.NoThrottleCreateFromWicStream(stream, cancellationToken);
        }
        catch (Exception e1)
        {
            try
            {
                return this.NoThrottleCreateFromTexFile(bytes.Span);
            }
            catch (Exception e2)
            {
                throw new AggregateException(e1, e2);
            }
        }
    }

    /// <summary>Creates a texture from the given path to an image file. Skips the load throttler; intended to be used
    /// from implementation of <see cref="SharedImmediateTexture"/>s.</summary>
    /// <param name="path">The path of the file..</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The loaded texture.</returns>
    internal async Task<IDalamudTextureWrap> NoThrottleCreateFromFileAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(this.disposeCts.IsCancellationRequested, this);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var stream = TerraFxComInterfaceExtensions.CreateIStreamFromFile(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            return this.Wic.NoThrottleCreateFromWicStream(stream, cancellationToken);
        }
        catch (Exception e1)
        {
            try
            {
                return this.NoThrottleCreateFromTexFile(await File.ReadAllBytesAsync(path, cancellationToken));
            }
            catch (Exception e2)
            {
                throw new AggregateException(e1, e2);
            }
        }
    }

    private static void WriteImageFile(
        string path, Action<Stream> encode, Action<string, string, string> replace, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        var ownsTemporary = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                encode(stream);
            }

            // ReplaceFile can remove the original on ERROR_UNABLE_TO_MOVE_REPLACEMENT without a backup.
            var backup = File.Exists(destination) ? Util.GetReplaceableFileName(temporary) : null;
            cancellationToken.ThrowIfCancellationRequested();
            if (backup is null)
            {
                File.Move(temporary, destination);
                ownsTemporary = false;
                return;
            }

            const int renamedOriginal = unchecked((int)(0x80070000u | TerraFX.Interop.Windows.ERROR.ERROR_UNABLE_TO_MOVE_REPLACEMENT_2));
            try
            {
                replace(temporary, destination, backup);
            }
            catch (IOException ex) when (ex.HResult == renamedOriginal)
            {
                // The original was renamed. Leave the backup intact if another file appeared at the destination.
                File.Move(backup, destination);
                throw;
            }

            ownsTemporary = false;
            try
            {
                File.Delete(backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Could not remove the backup after saving an image");
            }
        }
        finally
        {
            if (ownsTemporary)
                File.Delete(temporary);
        }
    }

    private async Task<(RawImageSpecification Specs, byte[] Bytes)> ReadForExportAsync(
        IDalamudTextureWrap wrap, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var source = new WrapAux(wrap, true);
        var format = WicManager.GetCorrespondingWicPixelFormat(source.Desc.Format, out _, out _)
                         ? source.Desc.Format
                         : DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
        return await this.GetRawImageAsync(source, new() { Format = format }, cancellationToken).ConfigureAwait(false);
    }

    private void EncodeImage(
        Stream stream,
        RawImageSpecification specs,
        byte[] bytes,
        Guid containerGuid,
        IReadOnlyDictionary<string, object>? props,
        CancellationToken cancellationToken)
    {
        using var istream = ManagedIStream.Create(stream, true);
        this.Wic.SaveToStreamUsingWic(specs, bytes, containerGuid, istream, props, cancellationToken);
    }

    /// <summary>A part of texture manager that uses Windows Imaging Component under the hood.</summary>
    internal sealed class WicManager : IDisposable
    {
        private readonly TextureManager textureManager;
        private readonly Lock factoryLock = new();
        private ComPtr<IWICImagingFactory> wicFactory;
        private ComPtr<IWICImagingFactory2> wicFactory2;

        /// <summary>Initializes a new instance of the <see cref="WicManager"/> class.</summary>
        /// <param name="textureManager">An instance of <see cref="Interface.Textures.Internal.TextureManager"/>.</param>
        public WicManager(TextureManager textureManager)
        {
            this.textureManager = textureManager;
            unsafe
            {
                fixed (Guid* pclsidWicImagingFactory = &CLSID.CLSID_WICImagingFactory)
                fixed (Guid* piidWicImagingFactory = &IID.IID_IWICImagingFactory)
                fixed (Guid* pclsidWicImagingFactory2 = &CLSID.CLSID_WICImagingFactory2)
                fixed (Guid* piidWicImagingFactory2 = &IID.IID_IWICImagingFactory2)
                fixed (IWICImagingFactory** ppWicFactory = &this.wicFactory.GetPinnableReference())
                fixed (IWICImagingFactory2** ppWicFactory2 = &this.wicFactory2.GetPinnableReference())
                {
                    if (CoCreateInstance(
                            pclsidWicImagingFactory2,
                            null,
                            (uint)CLSCTX.CLSCTX_INPROC_SERVER,
                            piidWicImagingFactory2,
                            (void**)ppWicFactory2).SUCCEEDED)
                    {
                        this.wicFactory2.As(ref this.wicFactory).ThrowOnError();
                    }
                    else
                    {
                        CoCreateInstance(
                            pclsidWicImagingFactory,
                            null,
                            (uint)CLSCTX.CLSCTX_INPROC_SERVER,
                            piidWicImagingFactory,
                            (void**)ppWicFactory).ThrowOnError();
                    }
                }
            }
        }

        /// <summary>
        /// Finalizes an instance of the <see cref="WicManager"/> class.
        /// </summary>
        ~WicManager() => this.ReleaseUnmanagedResource();

        /// <summary>
        /// Gets the corresponding <see cref="DXGI_FORMAT"/> from a <see cref="Guid"/> containing a WIC pixel format.
        /// </summary>
        /// <param name="fmt">The WIC pixel format.</param>
        /// <returns>The corresponding <see cref="DXGI_FORMAT"/>, or <see cref="DXGI_FORMAT.DXGI_FORMAT_UNKNOWN"/> if
        /// unavailable.</returns>
        public static DXGI_FORMAT GetCorrespondingDxgiFormat(Guid fmt) => 0 switch
        {
            // See https://github.com/microsoft/DirectXTex/wiki/WIC-I-O-Functions#savetowicmemory-savetowicfile
            _ when fmt == GUID.GUID_WICPixelFormat128bppRGBAFloat => DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
            _ when fmt == GUID.GUID_WICPixelFormat64bppRGBAHalf => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
            _ when fmt == GUID.GUID_WICPixelFormat64bppRGBA => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat32bppRGBA1010102XR => DXGI_FORMAT
                .DXGI_FORMAT_R10G10B10_XR_BIAS_A2_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat32bppRGBA1010102 => DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat16bppBGRA5551 => DXGI_FORMAT.DXGI_FORMAT_B5G5R5A1_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat16bppBGR565 => DXGI_FORMAT.DXGI_FORMAT_B5G6R5_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat32bppGrayFloat => DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT,
            _ when fmt == GUID.GUID_WICPixelFormat16bppGrayHalf => DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT,
            _ when fmt == GUID.GUID_WICPixelFormat16bppGray => DXGI_FORMAT.DXGI_FORMAT_R16_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat8bppGray => DXGI_FORMAT.DXGI_FORMAT_R8_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat8bppAlpha => DXGI_FORMAT.DXGI_FORMAT_A8_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat32bppRGBA => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat32bppBGRA => DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            _ when fmt == GUID.GUID_WICPixelFormat32bppBGR => DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM,
            _ => DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
        };

        /// <summary>
        /// Gets the corresponding <see cref="Guid"/> containing a WIC pixel format from a <see cref="DXGI_FORMAT"/>.
        /// </summary>
        /// <param name="dxgiPixelFormat">The DXGI pixel format.</param>
        /// <param name="wicPixelFormat">The corresponding <see cref="Guid"/>.</param>
        /// <param name="srgb">Whether the image is in SRGB.</param>
        /// <returns><c>true</c> if a corresponding pixel format exists.</returns>
        public static bool GetCorrespondingWicPixelFormat(
            DXGI_FORMAT dxgiPixelFormat,
            out Guid wicPixelFormat,
            out bool srgb)
        {
            wicPixelFormat = dxgiPixelFormat switch
            {
                // See https://github.com/microsoft/DirectXTex/wiki/WIC-I-O-Functions#savetowicmemory-savetowicfile
                DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT => GUID.GUID_WICPixelFormat128bppRGBAFloat,
                DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT => GUID.GUID_WICPixelFormat96bppRGBFloat,
                DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT => GUID.GUID_WICPixelFormat64bppRGBAHalf,
                DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UNORM => GUID.GUID_WICPixelFormat64bppRGBA,
                DXGI_FORMAT.DXGI_FORMAT_R10G10B10_XR_BIAS_A2_UNORM => GUID.GUID_WICPixelFormat32bppRGBA1010102XR,
                DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM => GUID.GUID_WICPixelFormat32bppRGBA1010102,
                DXGI_FORMAT.DXGI_FORMAT_B5G5R5A1_UNORM => GUID.GUID_WICPixelFormat16bppBGRA5551,
                DXGI_FORMAT.DXGI_FORMAT_B5G6R5_UNORM => GUID.GUID_WICPixelFormat16bppBGR565,
                DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT => GUID.GUID_WICPixelFormat32bppGrayFloat,
                DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT => GUID.GUID_WICPixelFormat16bppGrayHalf,
                DXGI_FORMAT.DXGI_FORMAT_R16_UNORM => GUID.GUID_WICPixelFormat16bppGray,
                DXGI_FORMAT.DXGI_FORMAT_R8_UNORM => GUID.GUID_WICPixelFormat8bppGray,
                DXGI_FORMAT.DXGI_FORMAT_A8_UNORM => GUID.GUID_WICPixelFormat8bppAlpha,
                DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM => GUID.GUID_WICPixelFormat32bppRGBA,
                DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB => GUID.GUID_WICPixelFormat32bppRGBA,
                DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM => GUID.GUID_WICPixelFormat32bppBGRA,
                DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB => GUID.GUID_WICPixelFormat32bppBGRA,
                DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM => GUID.GUID_WICPixelFormat32bppBGR,
                DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM_SRGB => GUID.GUID_WICPixelFormat32bppBGR,
                _ => Guid.Empty,
            };
            srgb = dxgiPixelFormat
                       is DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB
                       or DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM_SRGB
                       or DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
            return wicPixelFormat != Guid.Empty;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            this.ReleaseUnmanagedResource();
            GC.SuppressFinalize(this);
        }

        /// <summary>Creates a new instance of <see cref="IStream"/> from a <see cref="MemoryHandle"/>.</summary>
        /// <param name="handle">An instance of <see cref="MemoryHandle"/>.</param>
        /// <param name="length">The number of bytes in the memory.</param>
        /// <returns>The new instance of <see cref="IStream"/>.</returns>
        public unsafe ComPtr<IStream> CreateIStreamViewOfMemory(MemoryHandle handle, int length) =>
            this.CreateIStreamViewOfMemory((byte*)handle.Pointer, length);

        /// <summary>Creates a new instance of <see cref="IStream"/> from a fixed memory allocation.</summary>
        /// <param name="address">Address of the data.</param>
        /// <param name="length">The number of bytes in the memory.</param>
        /// <returns>The new instance of <see cref="IStream"/>.</returns>
        public unsafe ComPtr<IStream> CreateIStreamViewOfMemory(void* address, int length)
        {
            using var factory = this.AcquireFactory(out _);
            using var wicStream = default(ComPtr<IWICStream>);
            factory.Get()->CreateStream(wicStream.GetAddressOf()).ThrowOnError();
            wicStream.Get()->InitializeFromMemory((byte*)address, checked((uint)length)).ThrowOnError();

            var res = default(ComPtr<IStream>);
            wicStream.As(ref res).ThrowOnError();
            return res;
        }

        /// <summary>Creates a new instance of <see cref="IDalamudTextureWrap"/> from a <see cref="IStream"/>.</summary>
        /// <param name="stream">The stream that will NOT be closed after.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The newly loaded texture.</returns>
        public unsafe IDalamudTextureWrap NoThrottleCreateFromWicStream(
            ComPtr<IStream> stream,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var factory = this.AcquireFactory(out _);
            using var decoder = default(ComPtr<IWICBitmapDecoder>);
            factory.Get()->CreateDecoderFromStream(
                stream,
                null,
                WICDecodeOptions.WICDecodeMetadataCacheOnDemand,
                decoder.GetAddressOf()).ThrowOnError();

            cancellationToken.ThrowIfCancellationRequested();

            using var frame = default(ComPtr<IWICBitmapFrameDecode>);
            decoder.Get()->GetFrame(0, frame.GetAddressOf()).ThrowOnError();
            var pixelFormat = default(Guid);
            frame.Get()->GetPixelFormat(&pixelFormat).ThrowOnError();
            var dxgiFormat = GetCorrespondingDxgiFormat(pixelFormat);

            cancellationToken.ThrowIfCancellationRequested();

            using var bitmapSource = default(ComPtr<IWICBitmapSource>);
            if (dxgiFormat == DXGI_FORMAT.DXGI_FORMAT_UNKNOWN || !this.textureManager.IsDxgiFormatSupported(dxgiFormat))
            {
                dxgiFormat = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
                pixelFormat = GUID.GUID_WICPixelFormat32bppBGRA;
                WICConvertBitmapSource(&pixelFormat, (IWICBitmapSource*)frame.Get(), bitmapSource.GetAddressOf())
                    .ThrowOnError();
            }
            else
            {
                frame.As(&bitmapSource);
            }

            cancellationToken.ThrowIfCancellationRequested();

            using var bitmap = default(ComPtr<IWICBitmap>);
            using var bitmapLock = default(ComPtr<IWICBitmapLock>);
            WICRect rcLock;
            uint stride;
            uint cbBufferSize;
            byte* pbData;
            if (bitmapSource.As(&bitmap).FAILED)
            {
                bitmapSource.Get()->GetSize((uint*)&rcLock.Width, (uint*)&rcLock.Height).ThrowOnError();
                factory.Get()->CreateBitmap(
                    (uint)rcLock.Width,
                    (uint)rcLock.Height,
                    &pixelFormat,
                    WICBitmapCreateCacheOption.WICBitmapCacheOnDemand,
                    bitmap.GetAddressOf()).ThrowOnError();

                bitmap.Get()->Lock(
                        &rcLock,
                        (uint)WICBitmapLockFlags.WICBitmapLockWrite,
                        bitmapLock.ReleaseAndGetAddressOf())
                    .ThrowOnError();
                bitmapLock.Get()->GetStride(&stride).ThrowOnError();
                bitmapLock.Get()->GetDataPointer(&cbBufferSize, &pbData).ThrowOnError();
                bitmapSource.Get()->CopyPixels(null, stride, cbBufferSize, pbData).ThrowOnError();
            }

            cancellationToken.ThrowIfCancellationRequested();

            bitmap.Get()->Lock(
                    &rcLock,
                    (uint)WICBitmapLockFlags.WICBitmapLockRead,
                    bitmapLock.ReleaseAndGetAddressOf())
                .ThrowOnError();
            bitmapSource.Get()->GetSize((uint*)&rcLock.Width, (uint*)&rcLock.Height).ThrowOnError();
            bitmapLock.Get()->GetStride(&stride).ThrowOnError();
            bitmapLock.Get()->GetDataPointer(&cbBufferSize, &pbData).ThrowOnError();
            bitmapSource.Get()->CopyPixels(null, stride, cbBufferSize, pbData).ThrowOnError();
            return this.textureManager.NoThrottleCreateFromRaw(
                new(rcLock.Width, rcLock.Height, (int)dxgiFormat, (int)stride),
                new(pbData, (int)cbBufferSize));
        }

        /// <summary>Gets the supported bitmap codecs.</summary>
        /// <returns>The supported encoders.</returns>
        public IEnumerable<BitmapCodecInfo> GetSupportedEncoderInfos() =>
            this.GetSupportedCodecs(WICComponentType.WICEncoder);

        /// <summary>Gets the supported bitmap codecs.</summary>
        /// <returns>The supported decoders.</returns>
        public IEnumerable<BitmapCodecInfo> GetSupportedDecoderInfos() =>
            this.GetSupportedCodecs(WICComponentType.WICDecoder);

        /// <summary>Saves the given raw bitmap to a stream.</summary>
        /// <param name="specs">The raw bitmap specifications.</param>
        /// <param name="bytes">The raw bitmap bytes.</param>
        /// <param name="containerFormat">The container format from <see cref="GetSupportedEncoderInfos"/>.</param>
        /// <param name="stream">The stream to write to. The ownership is not transferred.</param>
        /// <param name="props">The encoder properties.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public unsafe void SaveToStreamUsingWic(
            RawImageSpecification specs,
            ReadOnlySpan<byte> bytes,
            Guid containerFormat,
            ComPtr<IStream> stream,
            IReadOnlyDictionary<string, object>? props = null,
            CancellationToken cancellationToken = default)
        {
            if (!GetCorrespondingWicPixelFormat(specs.Format, out var inPixelFormat, out var srgb))
                throw new NotSupportedException("DXGI_FORMAT from specs is not supported by WIC.");

            cancellationToken.ThrowIfCancellationRequested();
            using var factory = this.AcquireFactory(out var supportsWic2);
            using var encoder = default(ComPtr<IWICBitmapEncoder>);
            using var encoderFrame = default(ComPtr<IWICBitmapFrameEncode>);
            factory.Get()->CreateEncoder(&containerFormat, null, encoder.GetAddressOf()).ThrowOnError();
            cancellationToken.ThrowIfCancellationRequested();

            // See: DirectXTK/Src/ScreenGrab.cpp
            var outPixelFormat = specs.Format switch
            {
                DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT => GUID.GUID_WICPixelFormat128bppRGBAFloat,
                DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT => GUID.GUID_WICPixelFormat96bppRGBFloat,
                DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT => GUID.GUID_WICPixelFormat128bppRGBAFloat,
                DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UNORM => GUID.GUID_WICPixelFormat64bppBGRA,
                DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM => GUID.GUID_WICPixelFormat24bppBGR,
                DXGI_FORMAT.DXGI_FORMAT_B5G5R5A1_UNORM => GUID.GUID_WICPixelFormat16bppBGRA5551,
                DXGI_FORMAT.DXGI_FORMAT_B5G6R5_UNORM => GUID.GUID_WICPixelFormat16bppBGR565,
                DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT => GUID.GUID_WICPixelFormat8bppGray,
                DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT => GUID.GUID_WICPixelFormat8bppGray,
                DXGI_FORMAT.DXGI_FORMAT_R16_UNORM => GUID.GUID_WICPixelFormat8bppGray,
                DXGI_FORMAT.DXGI_FORMAT_R8_UNORM => GUID.GUID_WICPixelFormat8bppGray,
                DXGI_FORMAT.DXGI_FORMAT_A8_UNORM => GUID.GUID_WICPixelFormat8bppGray,
                _ => GUID.GUID_WICPixelFormat32bppBGRA,
            };

            var accepted = false;
            foreach (var pfi in new ComponentEnumerable<IWICPixelFormatInfo>(
                         factory,
                         WICComponentType.WICPixelFormat))
            {
                Guid tmp;
                if (pfi.Get()->GetFormatGUID(&tmp).FAILED)
                    continue;
                accepted = tmp == outPixelFormat;
                if (accepted)
                    break;
            }

            if (!accepted)
                outPixelFormat = GUID.GUID_WICPixelFormat32bppBGRA;

            encoder.Get()->Initialize(stream, WICBitmapEncoderCacheOption.WICBitmapEncoderNoCache)
                .ThrowOnError();
            cancellationToken.ThrowIfCancellationRequested();

            using var propertyBag = default(ComPtr<IPropertyBag2>);
            encoder.Get()->CreateNewFrame(encoderFrame.GetAddressOf(), propertyBag.GetAddressOf()).ThrowOnError();
            cancellationToken.ThrowIfCancellationRequested();

            // Opt-in to the WIC2 support for writing 32-bit Windows BMP files with an alpha channel
            if (containerFormat == GUID.GUID_ContainerFormatBmp && supportsWic2)
                propertyBag.Get()->Write("EnableV5Header32bppBGRA", true).ThrowOnError();

            if (props is not null)
            {
                foreach (var (name, untypedValue) in props)
                    propertyBag.Get()->Write(name, untypedValue).ThrowOnError();
            }

            encoderFrame.Get()->Initialize(propertyBag).ThrowOnError();
            cancellationToken.ThrowIfCancellationRequested();

            encoderFrame.Get()->SetPixelFormat(&outPixelFormat).ThrowOnError();
            encoderFrame.Get()->SetSize(checked((uint)specs.Width), checked((uint)specs.Height)).ThrowOnError();
            using (var metaWriter = default(ComPtr<IWICMetadataQueryWriter>))
            {
                if (encoderFrame.Get()->GetMetadataQueryWriter(metaWriter.GetAddressOf()).SUCCEEDED)
                {
                    if (containerFormat == GUID.GUID_ContainerFormatPng)
                    {
                        // Set sRGB chunk
                        if (srgb)
                        {
                            _ = metaWriter.Get()->SetMetadataByName("/sRGB/RenderingIntent", (byte)0);
                        }
                        else
                        {
                            // add gAMA chunk with gamma 1.0
                            // gama value * 100,000 -- i.e. gamma 1.0
                            _ = metaWriter.Get()->SetMetadataByName("/sRGB/RenderingIntent", 100000U);

                            // remove sRGB chunk which is added by default.
                            _ = metaWriter.Get()->RemoveMetadataByName("/sRGB/RenderingIntent");
                        }
                    }
                    else
                    {
                        // Set EXIF Colorspace of sRGB
                        _ = metaWriter.Get()->SetMetadataByName("System.Image.ColorSpace", (ushort)0);
                    }
                }
            }

            using var tempBitmap = default(ComPtr<IWICBitmap>);
            fixed (byte* pBytes = bytes)
            {
                factory.Get()->CreateBitmapFromMemory(
                    (uint)specs.Width,
                    (uint)specs.Height,
                    &inPixelFormat,
                    (uint)specs.Pitch,
                    checked((uint)bytes.Length),
                    pBytes,
                    tempBitmap.GetAddressOf()).ThrowOnError();
            }

            using var outBitmapSource = default(ComPtr<IWICBitmapSource>);
            if (inPixelFormat != outPixelFormat)
            {
                WICConvertBitmapSource(
                    &outPixelFormat,
                    (IWICBitmapSource*)tempBitmap.Get(),
                    outBitmapSource.GetAddressOf()).ThrowOnError();
            }
            else
            {
                tempBitmap.As(&outBitmapSource);
            }

            encoderFrame.Get()->SetSize(checked((uint)specs.Width), checked((uint)specs.Height)).ThrowOnError();
            encoderFrame.Get()->WriteSource(outBitmapSource.Get(), null).ThrowOnError();

            cancellationToken.ThrowIfCancellationRequested();

            encoderFrame.Get()->Commit().ThrowOnError();
            cancellationToken.ThrowIfCancellationRequested();

            encoder.Get()->Commit().ThrowOnError();
        }

        private IEnumerable<BitmapCodecInfo> GetSupportedCodecs(WICComponentType componentType)
        {
            // Acquire on the first MoveNext, then let the native enumerator own its lifetime.
            using var codecs = this.CreateCodecEnumerator(componentType);
            while (codecs.MoveNext())
                yield return new(codecs.Current);
        }

        private ManagedIEnumUnknownEnumerator<IWICBitmapCodecInfo> CreateCodecEnumerator(WICComponentType componentType)
        {
            using var factory = this.AcquireFactory(out _);
            return new ComponentEnumerable<IWICBitmapCodecInfo>(factory, componentType).GetEnumerator();
        }

        private ComPtr<IWICImagingFactory> AcquireFactory(out bool supportsWic2)
        {
            lock (this.factoryLock)
            {
                ObjectDisposedException.ThrowIf(
                    this.wicFactory.IsEmpty()
                    || this.textureManager.disposeCts.IsCancellationRequested
                    || ServiceManager.UnloadCancellationToken.IsCancellationRequested,
                    this);
                supportsWic2 = !this.wicFactory2.IsEmpty();
                return new(this.wicFactory);
            }
        }

        private void ReleaseUnmanagedResource()
        {
            ComPtr<IWICImagingFactory> factory;
            ComPtr<IWICImagingFactory2> factory2;
            lock (this.factoryLock)
            {
                factory = this.wicFactory;
                factory2 = this.wicFactory2;
                this.wicFactory = default;
                this.wicFactory2 = default;
            }

            factory.Dispose();
            factory2.Dispose();
        }

        private readonly struct ComponentEnumerable<T> : IEnumerable<ComPtr<T>>
            where T : unmanaged, IWICComponentInfo.Interface
        {
            private readonly ComPtr<IWICImagingFactory> factory;
            private readonly WICComponentType componentType;

            /// <summary>Initializes a new instance of the <see cref="ComponentEnumerable{T}"/> struct.</summary>
            /// <param name="factory">The WIC factory. Ownership is not transferred.</param>
            /// <param name="componentType">The component type to enumerate.</param>
            public ComponentEnumerable(ComPtr<IWICImagingFactory> factory, WICComponentType componentType)
            {
                this.factory = factory;
                this.componentType = componentType;
            }

            public unsafe ManagedIEnumUnknownEnumerator<T> GetEnumerator()
            {
                var enumUnknown = default(ComPtr<IEnumUnknown>);
                this.factory.Get()->CreateComponentEnumerator(
                    (uint)this.componentType,
                    (uint)WICComponentEnumerateOptions.WICComponentEnumerateDefault,
                    enumUnknown.GetAddressOf()).ThrowOnError();
                return new(enumUnknown);
            }

            IEnumerator<ComPtr<T>> IEnumerable<ComPtr<T>>.GetEnumerator() => this.GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
        }
    }
}
