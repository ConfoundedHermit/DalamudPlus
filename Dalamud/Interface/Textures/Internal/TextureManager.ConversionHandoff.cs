using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Textures.Internal;

/// <summary>Service responsible for loading and disposing ImGui texture wraps.</summary>
internal sealed partial class TextureManager
{
    private unsafe Task<ComPtr<ID3D11Texture2D>>? TryTransferConversion(
        WrapAux source, TextureModificationArgs args, CancellationToken token, Task completion)
    {
        // The game route owns the optional phases. Array views can require a separate intermediate image.
        if (this.interfaceManager.Backend is not Dx11Win32Backend { IsGameBackend: true } ||
            this.interfaceManager.IsCurrentThreadInPresent || source.Desc.ArraySize != 1)
            return null;

        D3D11_SHADER_RESOURCE_VIEW_DESC view;
        source.SrvPtr->GetDesc(&view);
        if (view.ViewDimension != D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D)
            return null;

        var sourceBytes = EstimateTextureBytes(source.Desc);
        var targetBytes = EstimateTextureBytes(DescribeConversionTarget(source.Desc, args));
        if (sourceBytes == 0 || targetBytes == 0)
            return null;

        var bytes = checked(sourceBytes + targetBytes);
        var operations = args.MakeOpaque && !this.SimpleDrawer.HasOpaqueShader ? 2 : 1;
        var cost = new OptionalRenderQueue.Cost(bytes, bytes, operations);
        this.interfaceManager.OptionalRenderQueue.TryEnqueue<ComPtr<ID3D11Texture2D>>(
            OptionalRenderQueue.Phase.Before, cost, () => new PreparedConversion(this, source, args, token),
            out var task, token, retainUntil: completion);
        return task;
    }

    // The queue owns the target. The loader retains the input and linked token through result-view creation.
    private sealed class PreparedConversion(
        TextureManager owner, WrapAux source, TextureModificationArgs args, CancellationToken token)
        : OptionalRenderQueue.IJob<ComPtr<ID3D11Texture2D>>
    {
        private ComPtr<ID3D11Texture2D> target = owner.CreateConversionTarget(source, args, token);

        public bool TryExecute(out ComPtr<ID3D11Texture2D> result)
        {
            using var operation = owner.EnterRenderOperation(token);
            try
            {
                owner.CopyOrDrawSourceTextureToTarget(source, args, owner.SimpleDrawer, this.target);
                result = new(this.target);
                return true;
            }
            catch (Exception error)
            {
                owner.CheckDeviceFailure(error);
                throw;
            }
        }

        public void Dispose() => this.target.Reset();
    }
}
