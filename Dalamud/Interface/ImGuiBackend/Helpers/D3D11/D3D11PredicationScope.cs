using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.ImGuiBackend.Helpers.D3D11;

/// <summary>Suspends conditional rendering while the owning device guard is held.</summary>
internal unsafe struct D3D11PredicationScope : IDisposable
{
    private readonly BOOL value;
    private ID3D11DeviceContext* context;
    private ID3D11Predicate* predicate;

    /// <summary>Initializes a new instance of the <see cref="D3D11PredicationScope"/> struct.</summary>
    /// <param name="context">The borrowed immediate context.</param>
    /// <param name="restoreUnbound">Restore even a null predicate when callbacks can install one.</param>
    public D3D11PredicationScope(ID3D11DeviceContext* context, bool restoreUnbound = false)
    {
        ID3D11Predicate* saved;
        BOOL savedValue;
        context->GetPredication(&saved, &savedValue);
        if (saved is null && !restoreUnbound)
            return;

        this.context = context;
        this.predicate = saved;
        this.value = savedValue;
        if (saved is not null)
            context->SetPredication(null, false);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (this.context is null)
            return;

        this.context->SetPredication(this.predicate, this.value);
        if (this.predicate is not null)
            this.predicate->Release();
        this.context = null;
    }
}
