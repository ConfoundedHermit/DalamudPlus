using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.ImGuiBackend.Helpers.D3D11;

/// <summary>Owns the immediate context and the interfaces used to protect a texture operation.</summary>
internal sealed unsafe class D3D11GraphicsContext : IDisposable
{
    private readonly D3D_FEATURE_LEVEL featureLevel;
    private ComPtr<ID3D11Device> device;
    private ComPtr<ID3D11DeviceContext> context;
    private ComPtr<ID3D11DeviceContext1> rangeContext;
    private ComPtr<ID3D11Multithread> multithread;

    /// <summary>Initializes a new instance of the <see cref="D3D11GraphicsContext"/> class.</summary>
    /// <param name="device">The texture owner's device.</param>
    public D3D11GraphicsContext(ID3D11Device* device)
    {
        ArgumentNullException.ThrowIfNull(device);
        this.featureLevel = device->GetFeatureLevel();
        using var immediate = default(ComPtr<ID3D11DeviceContext>);
        device->GetImmediateContext(immediate.GetAddressOf());
        if (immediate.IsEmpty())
            throw new InvalidOperationException("The texture device has no immediate context.");

        this.rangeContext = GetRangeContext(device, immediate.Get());
        _ = immediate.As(ref this.multithread);
        immediate.Swap(ref this.context);
        this.device = new(device);
    }

    /// <summary>Gets the borrowed device.</summary>
    public ID3D11Device* Device => this.device.Get();

    /// <summary>Gets the borrowed immediate context.</summary>
    public ID3D11DeviceContext* Context => this.context.Get();

    /// <summary>Queries constant buffer offsetting support on this device and context pair.</summary>
    /// <param name="device">The context's device.</param>
    /// <param name="context">The context used for rendering.</param>
    /// <returns>An owned reference for range operations, or null for whole-buffer bindings.</returns>
    public static ComPtr<ID3D11DeviceContext1> GetRangeContext(ID3D11Device* device, ID3D11DeviceContext* context)
    {
        // Feature level alone doesn't tell us if the driver supports constant buffer ranges.
        var options = default(D3D11_FEATURE_DATA_D3D11_OPTIONS);
        var result = device->CheckFeatureSupport(
            D3D11_FEATURE.D3D11_FEATURE_D3D11_OPTIONS, &options, (uint)sizeof(D3D11_FEATURE_DATA_D3D11_OPTIONS));
        var ranges = default(ComPtr<ID3D11DeviceContext1>);
        if (result.SUCCEEDED && options.ConstantBufferOffsetting)
        {
            using var source = new ComPtr<ID3D11DeviceContext>(context);
            _ = source.As(ref ranges);
        }

        return ranges;
    }

    /// <summary>Rejects resources owned by another device before binding them.</summary>
    /// <param name="owner">The resource's device.</param>
    public void CheckDevice(ID3D11Device* owner)
    {
        ObjectDisposedException.ThrowIf(this.device.IsEmpty(), this);
        if (owner == this.Device)
            return;

        using var other = new ComPtr<ID3D11Device>(owner);
        using var otherIdentity = default(ComPtr<IUnknown>);
        using var identity = default(ComPtr<IUnknown>);
        if (other.IsEmpty() || other.As(&otherIdentity).FAILED || this.device.As(&identity).FAILED ||
            otherIdentity.Get() != identity.Get())
            throw new InvalidOperationException("The texture belongs to another D3D11 device.");
    }

    /// <summary>Enters the device guard if supported.</summary>
    /// <returns>A scope that leaves only the guard it entered.</returns>
    public DeviceGuard Lock() => new(this.multithread.Get());

    /// <summary>Captures the caller's bindings inside the device guard.</summary>
    /// <returns>A scope that restores bindings on exit.</returns>
    public D3D11DeviceContextStateBackup Backup() => new(this.featureLevel, this.Context, this.rangeContext.Get());

    /// <inheritdoc/>
    public void Dispose()
    {
        this.multithread.Reset();
        this.rangeContext.Reset();
        this.context.Reset();
        this.device.Reset();
    }

    /// <summary>Shares a held device guard with synchronous nested texture operations.</summary>
    internal readonly ref struct DeviceGuard
    {
        [ThreadStatic]
        private static ID3D11Multithread* current;

        private readonly ID3D11Multithread* previous;
        private readonly ID3D11Multithread* acquired;

        /// <summary>Initializes a new instance of the <see cref="DeviceGuard"/> struct.</summary>
        /// <param name="gate">The native device guard, when available.</param>
        public DeviceGuard(ID3D11Multithread* gate)
        {
            if (gate is null || gate == current)
                return;

            gate->Enter();
            this.previous = current;
            this.acquired = gate;
            current = gate;
        }

        /// <summary>Leaves the native guard after the owning operation restores its state.</summary>
        public void Dispose()
        {
            if (this.acquired is null)
                return;

            current = this.previous;
            this.acquired->Leave();
        }
    }
}
