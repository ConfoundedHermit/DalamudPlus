using Dalamud.Interface.Textures;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.ImGuiBackend.Renderers;

/// <summary>Owns intermediate textures shared by blur commands on this device.</summary>
internal unsafe partial class Dx11Renderer
{
    // A 4K and a 1440p RGBA8 set fit together. Count surface bytes before driver overhead.
    private const long BlurScratchBudget = 64 * 1024 * 1024;

    private BlurScratch? blurScratch;
    private BlurScratch? spareBlurScratch;
    private bool singleBlurScratch;
    private (int Width, int Height)? closedViewportSize;

    /// <summary>Releases both sets under graphics exclusion on resize, suspension or teardown.</summary>
    internal void ReleaseBlurScratch() => this.ReleaseBlurScratch(null);

    /// <summary>Releases unused scratch after platform updates under the device and snapshot writer guards.</summary>
    internal void ReleaseClosedViewportScratch()
    {
        if (this.closedViewportSize is not { } size)
            return;

        this.closedViewportSize = null;
        this.ReleaseBlurScratch(size == default ? null : size);
    }

    // ImGui can destroy a viewport during NewFrame, before graphics exclusion. Only the UI
    // owner touches this pending size. Multiple distinct sizes request a full trim.
    private void NoteClosedViewport((int Width, int Height) size) =>
        this.closedViewportSize = this.closedViewportSize is { } prior && prior != size ? (0, 0) : size;

    // Graphics ownership spans the whole command. All scratch bindings are removed before
    // another command or callback can select a set, including on unwind via the state backup.
    private BlurScratch GetBlurScratch(int width, int height, DXGI_FORMAT format)
    {
        if (this.blurScratch?.Matches(width, height, format) == true)
            return this.blurScratch;

        if (this.spareBlurScratch?.Matches(width, height, format) == true)
        {
            (this.blurScratch, this.spareBlurScratch) = (this.spareBlurScratch, this.blurScratch);
            return this.blurScratch;
        }

        // Evict the older set first. An unknown or oversized set can still be used alone.
        var bytes = BlurScratch.GetByteSize(width, height, format);
        var candidate = this.spareBlurScratch;
        this.spareBlurScratch = null;
        candidate?.Dispose();
        if (this.blurScratch is { } recent && (this.singleBlurScratch || recent.Bytes > BlurScratchBudget - bytes))
        {
            this.blurScratch = null;
            recent.Dispose();
            candidate = recent;
        }

        candidate ??= new BlurScratch();
        try
        {
            candidate.Create(this.device, width, height, format, bytes);
        }
        catch (OutOfMemoryException) when (this.blurScratch != null)
        {
            // Optional retention must not crowd out a required set. Retry once without it
            // and avoid repeating the failed allocation on every switch until resize.
            this.ReleaseBlurScratch();
            this.singleBlurScratch = true;
            candidate.Create(this.device, width, height, format, bytes);
        }

        this.spareBlurScratch = this.blurScratch;
        this.blurScratch = candidate;
        return candidate;
    }

    private void ReleaseBlurScratch((int Width, int Height)? size)
    {
        if (this.spareBlurScratch is { } spare && (size == null || spare.Size == size))
        {
            this.spareBlurScratch = null;
            spare.Dispose();
        }

        if (this.blurScratch is { } recent && (size == null || recent.Size == size))
        {
            this.blurScratch = this.spareBlurScratch;
            this.spareBlurScratch = null;
            recent.Dispose();
        }
    }

    private struct BlurSurface : IDisposable
    {
        public ComPtr<ID3D11Texture2D> Texture;
        public ComPtr<ID3D11ShaderResourceView> Srv;
        public ComPtr<ID3D11RenderTargetView> Rtv;

        public void Create(ID3D11Device* device, int width, int height, DXGI_FORMAT format, int scale)
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)Math.Max(1, width / scale),
                Height = (uint)Math.Max(1, height / scale),
                MipLevels = 1,
                ArraySize = 1,
                Format = format,
                SampleDesc = new(1, 0),
                BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE |
                                   (scale == 1 ? 0 : D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET)),
            };

            fixed (ID3D11Texture2D** texture = &this.Texture.GetPinnableReference())
                device->CreateTexture2D(&desc, null, texture).ThrowOnError();
            var resource = (ID3D11Resource*)this.Texture.Get();
            fixed (ID3D11ShaderResourceView** srv = &this.Srv.GetPinnableReference())
                device->CreateShaderResourceView(resource, null, srv).ThrowOnError();
            if (scale == 1)
                return;

            fixed (ID3D11RenderTargetView** rtv = &this.Rtv.GetPinnableReference())
                device->CreateRenderTargetView(resource, null, rtv).ThrowOnError();
        }

        public void Dispose()
        {
            this.Rtv.Reset();
            this.Srv.Reset();
            this.Texture.Reset();
        }
    }

    private sealed class BlurScratch : IDisposable
    {
        private BlurSurface capture;
        private BlurSurface half;
        private BlurSurface quarter;
        private BlurSurface eighth;
        private DXGI_FORMAT format;

        // Creation and disposal must update the COM pointers in place.
        public ref BlurSurface Capture => ref this.capture;

        public ref BlurSurface Half => ref this.half;

        public ref BlurSurface Quarter => ref this.quarter;

        public ref BlurSurface Eighth => ref this.eighth;

        public (int Width, int Height) Size { get; private set; }

        public long Bytes { get; private set; }

        public static long GetByteSize(int width, int height, DXGI_FORMAT format)
        {
            if (width <= 0 || height <= 0 || width > D3D11.D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION ||
                height > D3D11.D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION ||
                !RawImageSpecification.GetFormatInfo(format, out var bits, out var compressed) || compressed || bits % 8 != 0)
                return long.MaxValue;

            checked
            {
                var pixels = (long)width * height;
                for (var scale = 2; scale <= 8; scale *= 2)
                    pixels += (long)Math.Max(1, width / scale) * Math.Max(1, height / scale);
                return pixels * (bits / 8);
            }
        }

        public bool Matches(int width, int height, DXGI_FORMAT format) =>
            this.Size == (width, height) && this.format == format;

        public void Create(ID3D11Device* device, int width, int height, DXGI_FORMAT format, long bytes)
        {
            try
            {
                this.Capture.Create(device, width, height, format, 1);
                this.Half.Create(device, width, height, format, 2);
                this.Quarter.Create(device, width, height, format, 4);
                this.Eighth.Create(device, width, height, format, 8);
            }
            catch
            {
                this.Dispose();
                throw;
            }

            this.Size = (width, height);
            this.format = format;
            this.Bytes = bytes;
        }

        public void Dispose()
        {
            this.Capture.Dispose();
            this.Half.Dispose();
            this.Quarter.Dispose();
            this.Eighth.Dispose();
        }
    }
}
