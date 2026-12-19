using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Utility.Timing;

namespace Dalamud.Interface.Internal.ReShadeHandling;

/// <summary>Only a display route needs a replacement vtable or a bytecode detour.</summary>
internal enum PresentationRoute
{
    /// <summary>Draw directly into the game target before native presentation.</summary>
    Game,

    /// <summary>Event 74 before normal effects.</summary>
    Present,

    /// <summary>Event 75 after final copy and state restoration.</summary>
    Late,

    /// <summary>Event 81 during the ReShade GUI stage.</summary>
    Overlay,

    /// <summary>Hook the system chain behind the verified ReShade proxy.</summary>
    Unwrap,

    /// <summary>Hook the proxy's DXGI methods.</summary>
    Dxgi,

    /// <summary>Hook ReShade's on_present and its outer ResizeBuffers.</summary>
    Legacy,
}

/// <summary>Why the selected route is active or unavailable.</summary>
internal enum RouteReason
{
    /// <summary>The requested route passed its checks.</summary>
    Ready,

    /// <summary>The game presents without a verified ReShade proxy.</summary>
    NoProxy,

    /// <summary>Multiple possible ReShade modules are loaded.</summary>
    AmbiguousModules,

    /// <summary>The order of the graphics layers is unknown.</summary>
    UnknownOrder,

    /// <summary>The ReShade build or add-on interface could not be verified.</summary>
    UnverifiedBuild,

    /// <summary>The selected presentation target could not be verified.</summary>
    UnsafeTarget,

    /// <summary>Dalamud draws in the game to avoid hooking NVIDIA’s presentation layer. ReShade effects may include the UI.</summary>
    AvoidNvidia,

    /// <summary>This ReShade edition has limited add-on support.</summary>
    Limited,

    /// <summary>Exclusive access for ReShade registration was unavailable at startup.</summary>
    UnsafeRegistration,

    /// <summary>A compatible ReShade registration was unavailable.</summary>
    NoRegistration,

    /// <summary>The legacy ReShade handler could not be verified.</summary>
    UnsupportedLegacy,

    /// <summary>The requested display hooks could not be installed safely.</summary>
    SetupFailed,

    /// <summary>The game’s swap chain changed.</summary>
    Changed,

    /// <summary>Checking ReShade event delivery.</summary>
    Observing,

    /// <summary>Full add-on delivery has yet to be confirmed.</summary>
    NoCapability,

    /// <summary>The selected ReShade runtime event has yet to arrive.</summary>
    NoRuntime,

    /// <summary>ReShade event delivery was ambiguous.</summary>
    AmbiguousDelivery,

    /// <summary>The presentation region could not be verified.</summary>
    InsufficientCoverage,

    /// <summary>One event draw was unreliable. Checking delivery again.</summary>
    Strike,

    /// <summary>Two event draws were unreliable. Game drawing will continue until the target or runtime is replaced.</summary>
    Disabled,
}

/// <summary>How the published renderer handles main-viewport callbacks.</summary>
internal enum CallbackPolicy
{
    /// <summary>The renderer has yet to publish its policy.</summary>
    Unknown,

    /// <summary>Run callbacks during the main draw.</summary>
    Direct,

    /// <summary>Capture callbacks during Step for a Debug comparison.</summary>
    Capture,
}

/// <summary>The verified edition of the selected ReShade module. Delivery requires separate evidence.</summary>
internal enum ReShadeCapability
{
    /// <summary>No verified binding.</summary>
    Unknown,

    /// <summary>Limited add-on support.</summary>
    Limited,

    /// <summary>Full add-on support.</summary>
    Full,
}

/// <summary>One immutable decision for Settings, logging and timing. Never retain module or native identities here.</summary>
internal sealed record ReShadeRoute(
    SwapChainOrder Order, PresentationRoute Route, RouteReason Reason, int Strikes = 0,
    CallbackPolicy Policy = CallbackPolicy.Unknown, ReShadeCapability Capability = ReShadeCapability.Unknown,
    bool? Recognized = null, NvPresentDetector.DetectionResult NvPresent = NvPresentDetector.DetectionResult.Unknown)
{
    /// <summary>Gets the timed source of the selected main draw.</summary>
    internal FrameTimingSource Source => this.Route switch
    {
        PresentationRoute.Game => FrameTimingSource.GameOverlay,
        PresentationRoute.Unwrap or PresentationRoute.Dxgi => FrameTimingSource.DxgiPresent,
        PresentationRoute.Legacy => FrameTimingSource.LegacyReShadePresent,
        PresentationRoute.Present => FrameTimingSource.ReShadePresent,
        PresentationRoute.Late => FrameTimingSource.ReShadeLatePresent,
        PresentationRoute.Overlay => FrameTimingSource.ReShadeOverlay,
        _ => FrameTimingSource.None,
    };

    /// <summary>Gets the active draw event, excluding observation and correlation listeners.</summary>
    internal int? Event => this.Route switch
    {
        PresentationRoute.Present => (int)ReShadeAddonInterface.AddonEvent.Present,
        PresentationRoute.Late => (int)ReShadeAddonInterface.AddonEvent.ReShadePresent,
        PresentationRoute.Overlay => (int)ReShadeAddonInterface.AddonEvent.ReShadeOverlay,
        _ => null,
    };

    /// <summary>Gets a value indicating whether this route requires observed ReShade events.</summary>
    internal bool IsEvent => this.Route is PresentationRoute.Present or PresentationRoute.Late or PresentationRoute.Overlay;

    /// <summary>Gets a value indicating whether this route installs display hooks.</summary>
    internal bool IsDisplay => this.Route is PresentationRoute.Dxgi or PresentationRoute.Unwrap or PresentationRoute.Legacy;

    /// <summary>Checks whether a verified limited edition prevented an explicit add-on request at startup.</summary>
    /// <param name="request">The frozen session request.</param>
    /// <returns>Whether to show the limited-support notice.</returns>
    internal bool NotifyLimitedSupport(ReShadeHandlingMode request) =>
        this.Reason == RouteReason.Limited &&
        request is ReShadeHandlingMode.ReShadeAddonPresent or ReShadeHandlingMode.ReShadeAddonReShadeOverlay;

    /// <summary>Checks the pending choice without changing the active session.</summary>
    /// <param name="pending">Pending ReShade choice.</param>
    /// <param name="hook">Pending display hook setting.</param>
    /// <returns>Whether VTable changes the requested legacy handler to DXGI.</returns>
    internal bool WarnVTable(ReShadeHandlingMode pending, SwapChainHelper.HookMode hook) =>
        this.Order == SwapChainOrder.ReShadeAboveSystem && hook == SwapChainHelper.HookMode.VTable &&
        pending == ReShadeHandlingMode.HookReShadeDxgiSwapChainOnPresent &&
        this.Reason is not (RouteReason.UnverifiedBuild or RouteReason.UnsafeTarget or RouteReason.Changed or
                            RouteReason.NoProxy or RouteReason.AmbiguousModules or RouteReason.SetupFailed);

    /// <summary>Chooses the candidate before any hook or receiver is installed.</summary>
    /// <param name="request">Startup ReShade setting.</param>
    /// <param name="hook">Startup display hook setting.</param>
    /// <param name="order">Verified layer order.</param>
    /// <param name="candidates">Number of modules exporting ReShade symbols.</param>
    /// <param name="build">Binding for the single selected module.</param>
    /// <param name="verifiedProxy">The proxy and both game-facing methods match the release.</param>
    /// <param name="verifiedTerminal">Both methods on the terminal system chain are known.</param>
    /// <param name="verifiedLegacy">The legacy target and calling convention are verified.</param>
    /// <returns>The candidate route or the reason for using game presentation.</returns>
    internal static ReShadeRoute Select(
        ReShadeHandlingMode request, SwapChainHelper.HookMode hook, SwapChainOrder order, int candidates,
        ReShadeBuild? build, bool verifiedProxy, bool verifiedTerminal, bool verifiedLegacy)
    {
        if (candidates > 1)
            return Game(RouteReason.AmbiguousModules);
        if (order == SwapChainOrder.NvPresent)
            return Game(RouteReason.AvoidNvidia);
        if (order == SwapChainOrder.System || candidates == 0)
            return Game(RouteReason.NoProxy);
        if (build == null)
            return Game(RouteReason.UnverifiedBuild);
        if (order is not (SwapChainOrder.ReShadeAboveNvPresent or SwapChainOrder.ReShadeAboveSystem))
            return Game(RouteReason.UnknownOrder);
        if (!verifiedProxy || hook is not (SwapChainHelper.HookMode.ByteCode or SwapChainHelper.HookMode.VTable))
            return Game(RouteReason.UnsafeTarget);

        var nvidia = order == SwapChainOrder.ReShadeAboveNvPresent;
        return request switch
        {
            ReShadeHandlingMode.Default when nvidia => Event(PresentationRoute.Late),
            ReShadeHandlingMode.ReShadeAddonPresent => Event(PresentationRoute.Present),
            ReShadeHandlingMode.ReShadeAddonReShadeOverlay => Event(PresentationRoute.Overlay),
            _ when nvidia => Game(RouteReason.AvoidNvidia),
            ReShadeHandlingMode.Default or ReShadeHandlingMode.UnwrapReShade =>
                verifiedTerminal ? Ready(PresentationRoute.Unwrap) : Game(RouteReason.UnsafeTarget),
            ReShadeHandlingMode.None => Ready(PresentationRoute.Dxgi),
            ReShadeHandlingMode.HookReShadeDxgiSwapChainOnPresent when hook == SwapChainHelper.HookMode.VTable =>
                Ready(PresentationRoute.Dxgi),
            ReShadeHandlingMode.HookReShadeDxgiSwapChainOnPresent =>
                verifiedLegacy ? Ready(PresentationRoute.Legacy) : Game(RouteReason.UnsupportedLegacy),
            _ => Game(RouteReason.UnsafeTarget),
        };

        ReShadeRoute Game(RouteReason reason) => new(order, PresentationRoute.Game, reason);
        ReShadeRoute Ready(PresentationRoute route) => new(order, route, RouteReason.Ready);
        ReShadeRoute Event(PresentationRoute route) => build.Full ? Ready(route) : Game(RouteReason.Limited);
    }

    /// <summary>Maps completed observations to the shared session status.</summary>
    /// <param name="state">Observation result.</param>
    /// <returns>The corresponding reason.</returns>
    internal static RouteReason Describe(ReShadeEventAdmission.Observation state) => state switch
    {
        ReShadeEventAdmission.Observation.Active => RouteReason.Ready,
        ReShadeEventAdmission.Observation.NoCapability => RouteReason.NoCapability,
        ReShadeEventAdmission.Observation.NoRuntime => RouteReason.NoRuntime,
        ReShadeEventAdmission.Observation.Ambiguous => RouteReason.AmbiguousDelivery,
        ReShadeEventAdmission.Observation.InsufficientCoverage => RouteReason.InsufficientCoverage,
        ReShadeEventAdmission.Observation.Strike => RouteReason.Strike,
        ReShadeEventAdmission.Observation.Disabled => RouteReason.Disabled,
        _ => RouteReason.Observing,
    };
}
