using Serilog;

namespace Dalamud.Interface.Internal.ReShadeHandling;

/// <summary>The requested routes are fixed before any early services start.</summary>
internal sealed record ReShadeStartup(ReShadeHandlingMode Mode, SwapChainHelper.HookMode Hook, bool Registered)
{
    /// <summary>Discovers the module once before game-thread release. Never waits for it to load.</summary>
    /// <param name="mode">Session ReShade selection.</param>
    /// <param name="hook">Session display hook selection.</param>
    /// <param name="window">Exclusive registration opportunity supplied by a controlled host, when available.</param>
    /// <returns>Immutable settings and the outcome of first registration.</returns>
    internal static ReShadeStartup Start(
        ReShadeHandlingMode mode, SwapChainHelper.HookMode hook, ReShadeAddonInterface.IRegistrationWindow? window = null)
    {
        try
        {
            using var module = ReShadeModule.Discover();
            // Production can only adopt what Boot registered before graphics startup.
            // Holding the game thread here cannot exclude a device, GUI or effect worker.
            var candidate = mode is ReShadeHandlingMode.Default or ReShadeHandlingMode.ReShadeAddonPresent or
                                ReShadeHandlingMode.ReShadeAddonReShadeOverlay;
            var registered = candidate && (window is null
                ? ReShadeAddonInterface.TryAdoptAtStartup(module, mode)
                : ReShadeAddonInterface.TryRegisterAtStartup(module, mode, window));
            Log.Information(
                "ReShade startup. Candidates {Count}, version {Version}, API {Api}, full edition {Full}, requested {Mode}, hook {Hook}, registration {Registered}",
                module.Candidates, module.Version, module.Build?.Api, module.Build?.Full, mode, hook, registered);
            return new(mode, hook, registered);
        }
        catch (Exception e)
        {
            Log.Warning(e, "ReShade registration unavailable at startup");
            return new(mode, hook, false);
        }
    }
}
