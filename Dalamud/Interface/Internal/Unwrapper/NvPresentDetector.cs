using System.IO;

namespace Dalamud.Interface.Internal.Unwrapper;

/// <summary>Identifies NvPresent from the owner of a swap chain's IUnknown methods.</summary>
internal static class NvPresentDetector
{
    /// <summary>The module used for both the setup check and swap chain ownership.</summary>
    internal const string ModuleName = "NvPresent64.dll";

    /// <summary>Describes the evidence available from recognized swap-chain implementations.</summary>
    internal enum DetectionResult
    {
        /// <summary>A system DXGI/D3D11 terminal was reached without recognizing NvPresent.</summary>
        NotDetected,

        /// <summary>The current interface's IUnknown methods belong to NvPresent.</summary>
        Detected,

        /// <summary>An opaque, unresolved, cyclic, or unsupported chain prevented inspection.</summary>
        Unknown,
    }

    /// <summary>Checks the common owner established by <see cref="SwapChainInspection"/>.</summary>
    /// <param name="modulePath">The path of the module owning all three IUnknown slots.</param>
    /// <returns>Whether that owner is NvPresent, independently of any forwarding implementation.</returns>
    internal static bool IsOwner(string modulePath) =>
        string.Equals(Path.GetFileName(modulePath), ModuleName, StringComparison.OrdinalIgnoreCase);
}
