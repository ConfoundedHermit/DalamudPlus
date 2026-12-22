using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Interface.Internal;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using ReadbackImage = (Dalamud.Interface.Textures.RawImageSpecification Specification, byte[] RawData);

namespace Dalamud.Interface.Textures.Internal;

/// <summary>Service responsible for loading and disposing ImGui texture wraps.</summary>
internal sealed partial class TextureManager
{
    // Charge every retained mip and array slice, including padding estimates for small textures.
    // Restrict the arithmetic to D3D11 texture limits and known single-plane layouts.
    private static long EstimateTextureBytes(in D3D11_TEXTURE2D_DESC desc)
    {
        if (desc.Width is 0 or > 16384 || desc.Height is 0 or > 16384 || desc.ArraySize is 0 or > 2048 ||
            desc.MipLevels is 0 or > 15 || desc.SampleDesc.Count != 1 || desc.SampleDesc.Quality != 0 ||
            !RawImageSpecification.GetFormatInfo(desc.Format, out var bits, out var compressed))
            return 0;

        checked
        {
            var total = 0L;
            for (var mip = 0; mip < desc.MipLevels; mip++)
            {
                var width = Math.Max(1L, desc.Width >> mip);
                var height = Math.Max(1L, desc.Height >> mip);
                var row = compressed ? ((width + 3) / 4) * 2 * bits : ((width * bits) + 7) / 8;
                var rows = compressed ? (height + 3) / 4 : height;
                var bytes = ((row + 255) & ~255L) * rows;
                total += (bytes + 4095) & ~4095L;
            }

            return total * desc.ArraySize;
        }
    }

    // Called by the original before-render callback with the device guard held. The phase already
    // froze its optional batch, so even an immediately ready copy cannot be mapped in this drain.
    private unsafe Task<ReadbackImage>? TryStageReadback(
        WrapAux source, ComPtr<ID3D11Texture2D> texture, D3D11_TEXTURE2D_DESC desc, ComPtr<ID3D11Multithread> multithread,
        DetailScope submission, CancellationToken token)
    {
        var sourceBytes = EstimateTextureBytes(source.Desc);
        var convertedBytes = texture.Get() == source.TexPtr ? 0 : EstimateTextureBytes(desc);
        var stagingBytes = EstimateTextureBytes(desc with { MipLevels = 1, ArraySize = 1 });
        if (sourceBytes == 0 || stagingBytes == 0 || (texture.Get() != source.TexPtr && convertedBytes == 0))
            return null;

        var cost = new OptionalRenderQueue.Cost(checked(sourceBytes + convertedBytes + stagingBytes), stagingBytes, Poll: true);
        this.interfaceManager.OptionalRenderQueue.TryEnqueue<ReadbackImage>(
            OptionalRenderQueue.Phase.Before, cost, Prepare, out var task, token);
        return task;

        StagedReadback Prepare()
        {
            using var staging = default(ComPtr<ID3D11Texture2D>);
            try
            {
                token.ThrowIfCancellationRequested();
                CopyToStaging(source.DevPtr, source.CtxPtr, (ID3D11Resource*)texture.Get(), desc, true, staging.GetAddressOf());
                return new(this, source, multithread, staging, desc, submission.Id, submission.CaptureId, token);
            }
            catch (Exception error)
            {
                this.CheckDeviceFailure(error);
                throw;
            }
        }
    }

    private sealed unsafe class StagedReadback(
        TextureManager owner, WrapAux source, ComPtr<ID3D11Multithread> multithread, ComPtr<ID3D11Texture2D> staging,
        D3D11_TEXTURE2D_DESC desc, long submission, long capture, CancellationToken token) : OptionalRenderQueue.IJob<ReadbackImage>
    {
        private ComPtr<ID3D11Device> device = source.NewDevRef();
        private ComPtr<ID3D11DeviceContext> context = source.NewCtxRef();
        private ComPtr<ID3D11Multithread> gate = new(multithread);
        private ComPtr<ID3D11Texture2D> image = new(staging);

        public bool TryExecute(out ReadbackImage result)
        {
            using var operation = owner.EnterRenderOperation(token);
            try
            {
                using var readback = FrameTimingDetail.Begin(
                    DetailPhase.ReadbackTexture, DetailGroup.Readback, link: submission, linkCapture: capture);
                using var guard = new D3D11GraphicsContext.DeviceGuard(this.gate.Get());
                owner.ApplyTextureDeviceProtection(this.device.Get(), this.gate.Get());
                var ready = TryReadImage(this.context.Get(), (ID3D11Resource*)this.image.Get(), desc, 0, true, token, out result);
                readback.End(ready ? DetailResult.Completed : DetailResult.Contended, count: ready ? 1 : 0);
                return ready;
            }
            catch (Exception error)
            {
                owner.CheckDeviceFailure(error);
                throw;
            }
        }

        public void Dispose()
        {
            this.image.Reset();
            this.gate.Reset();
            this.context.Reset();
            this.device.Reset();
        }
    }
}
