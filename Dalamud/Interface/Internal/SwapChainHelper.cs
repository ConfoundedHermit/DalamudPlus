using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

using TerraFX.Interop.DirectX;

namespace Dalamud.Interface.Internal;

/// <summary>Helper for dealing with swap chains.</summary>
internal static unsafe class SwapChainHelper
{
    /// <summary>Describes how to hook <see cref="IDXGISwapChain"/> methods.</summary>
    public enum HookMode
    {
        /// <summary>Hooks by rewriting the native bytecode.</summary>
        ByteCode,

        /// <summary>Hooks by providing an alternative vtable.</summary>
        VTable,
    }

    /// <summary>Reads the kernel chain independently of display hook selection.</summary>
    /// <returns>The current kernel chain, even when its display chain or texture is missing.</returns>
    internal static nint GetResizingChain()
    {
        var device = Device.Instance();
        return device == null ? 0 : (nint)device->SwapChain;
    }

    /// <summary>Samples the current game target. None of these borrowed pointers may be retained.</summary>
    /// <returns>Kernel and chain identities when available. The texture can be absent during resize.</returns>
    internal static (nint Kernel, nint Chain, nint Texture) GetGameTarget() => GetGameTarget(Device.Instance());

    /// <inheritdoc cref="GetGameTarget()"/>
    /// <param name="device">Current kernel device.</param>
    internal static (nint Kernel, nint Chain, nint Texture) GetGameTarget(Device* device)
    {
        var chain = device == null ? null : device->SwapChain;
        if (chain == null || chain->DXGISwapChain == null)
            return default;

        var buffer = chain->BackBuffer;
        return ((nint)chain, (nint)chain->DXGISwapChain, buffer == null ? 0 : (nint)buffer->D3D11Texture2D);
    }
}
