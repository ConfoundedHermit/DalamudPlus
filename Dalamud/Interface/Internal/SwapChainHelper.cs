using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

using TerraFX.Interop.DirectX;

namespace Dalamud.Interface.Internal;

/// <summary>Helper for dealing with swap chains.</summary>
internal static unsafe class SwapChainHelper
{
    private static IDXGISwapChain* foundGameDisplaySwapChain;

    /// <summary>Describes how to hook <see cref="IDXGISwapChain"/> methods.</summary>
    public enum HookMode
    {
        /// <summary>Hooks by rewriting the native bytecode.</summary>
        ByteCode,

        /// <summary>Hooks by providing an alternative vtable.</summary>
        VTable,
    }

    /// <summary>Gets the selected display interface, borrowed from the active display hook owner.</summary>
    public static IDXGISwapChain* GameDisplaySwapChain => foundGameDisplaySwapChain;

    /// <summary>Matches the selected interface exactly. Secondary chains can share the game's HWND.</summary>
    /// <param name="chain">The caller's chain.</param>
    /// <returns>True for the current display interface only.</returns>
    public static bool IsGameDeviceSwapChain(IDXGISwapChain* chain) =>
        chain != null && chain == foundGameDisplaySwapChain;

    /// <summary>Stops borrowing the optional display route.</summary>
    public static void ResetGameDisplaySwapChain() => foundGameDisplaySwapChain = null;

    /// <summary>Publishes only a fully installed, independently retained display route.</summary>
    /// <param name="chain">The display interface borrowed from the active hook installation.</param>
    internal static void SetGameDisplaySwapChain(nint chain) => foundGameDisplaySwapChain = (IDXGISwapChain*)chain;

    /// <summary>Reads the kernel chain without relying on the display hook cache.</summary>
    /// <returns>The chain being replaced. The game may already have cleared the texture at resize entry.</returns>
    internal static nint GetResizingChain()
    {
        var device = Device.Instance();
        var chain = device == null ? null : device->SwapChain;
        return chain == null || chain->DXGISwapChain == null ? 0 : (nint)chain;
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
