using System.Threading;
using System.Threading.Tasks;

using CheapLoc;

using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.ImGuiNotification.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal;

/// <summary>Resolves routes on the framework thread and publishes changes at the decision boundary.</summary>
internal partial class InterfaceManager
{
    // Keep the all-route rollout independently reversible without changing capture or lock ownership.
    private const bool ProtectAllRoutes = true;

    private readonly Lock eventReportLock = new();
    private DisplayHooks? displayHooks;
    private ReShadeModule? routeModule;
    private SwapChainInspection? routeInspection;
    private ReShadeEventAdmission? sessionAdmission;
    private ReShadeEventAdmission? eventAdmission;
    private Task? routeCleanup;
    private volatile bool displayUnavailable;
    private bool displayDelivered;
    private nint routeChain;
    private NvPresentDetector.DetectionResult nvPresent = NvPresentDetector.DetectionResult.Unknown;
    private nint nativeChain;
    private ReShadeRoute? selectedRoute;
    private volatile ReShadeRoute? routeStatus;

    /// <summary>Gets the current decision, separate from any pending configuration edits.</summary>
    internal ReShadeRoute? RouteStatus => this.routeStatus;

    /// <summary>Decides whether to request automatic protection independently of route and callback selection.</summary>
    /// <param name="participation">Ownership evidence from the live game chain.</param>
    /// <returns>Whether the backend should request protection when available.</returns>
    internal static bool ShouldRequestMultithreadProtection(NvPresentDetector.DetectionResult participation) =>
        ProtectAllRoutes || participation == NvPresentDetector.DetectionResult.Detected;

    /// <summary>Applies current chain ownership evidence to initial setup and a retained renderer.</summary>
    /// <param name="participation">The current inspection result, or unknown while changing chains.</param>
    internal void SetNvPresentParticipation(NvPresentDetector.DetectionResult participation)
    {
        this.nvPresent = participation;
        if (this.backend is Dx11Win32Backend retained)
            retained.SetMultithreadProtectionRequest(ShouldRequestMultithreadProtection(participation));
    }

    // Resize or Present can see a new game chain before the next framework inspection.
    private bool RequestProtectionForChain(nint chain) =>
        ShouldRequestMultithreadProtection(chain != 0 && chain == this.routeChain ? this.nvPresent : NvPresentDetector.DetectionResult.Unknown);

    // Module enumeration, file inspection and hook construction belong on the framework thread.
    // A changed game interface immediately disqualifies the previous route during presentation.
    private unsafe void RefreshPresentationRoute(IFramework framework)
    {
        using var callback = this.callbackLifetime.Enter();
        if (!callback.CanUseBackend || Volatile.Read(ref this.gamePresentActive) != 0)
            return;

        var target = this.getGameTarget();
        if (target.Chain == 0 || (target.Chain == this.routeChain && !this.displayUnavailable) || target.Texture == 0)
            return;

        using var guard = this.hookCleanupLock.EnterScope();
        if (this.hookCleanupTask != null)
            return;

        if (this.routeChain != 0)
        {
            var failed = this.displayUnavailable && this.routeChain == target.Chain;
            // Retain the selected interface until standalone resize validation has either
            // identified the surviving buffer or the game has moved to another chain.
            if (failed && this.displayHooks is { NeedsBufferValidation: true })
                return;

            this.StopPresentationRoute();
            if (failed)
            {
                // Never repeatedly install a display hook that failed to receive the game call.
                this.routeChain = target.Chain;
                this.ReportRoute(SwapChainOrder.Unknown, PresentationRoute.Game, RouteReason.SetupFailed);
                return;
            }

            // Old evidence expires before draining hooks, even if the next inspection fails.
            this.SetNvPresentParticipation(NvPresentDetector.DetectionResult.Unknown);
            this.ReportRoute(SwapChainOrder.Unknown, PresentationRoute.Game, RouteReason.Changed);
        }

        if (this.routeCleanup is { IsCompleted: false } || this.getGameTarget() != target)
            return;

        using var chain = new ComPtr<IDXGISwapChain>((IDXGISwapChain*)target.Chain);
        this.SetupPresentationRoute(chain.Get());
    }

    private unsafe void SetupPresentationRoute(IDXGISwapChain* chain)
    {
        this.routeChain = (nint)chain;
        var startup = Service<Dalamud>.Get().PresentationStartup;
        try
        {
            var module = this.routeModule = ReShadeModule.Discover();
            var build = module.Build;
            var inspection = this.routeInspection = SwapChainInspection.Inspect(chain, build != null ? module.Handle : 0);
            if (this.getGameTarget().Chain == this.routeChain)
                this.SetNvPresentParticipation(inspection.NvPresent);

            var methods = inspection.GameMethods;
            var verified = build != null && inspection.TraversalDepth == 1 && methods.Verified &&
                           methods.Present == module.Handle + build.PresentRva &&
                           methods.ResizeBuffers == module.Handle + build.ResizeRva;
            var legacy = verified && startup.Mode == ReShadeHandlingMode.HookReShadeDxgiSwapChainOnPresent &&
                         startup.Hook == SwapChainHelper.HookMode.ByteCode ? module.LegacyAddress() : 0;
            var selection = ReShadeRoute.Select(
                startup.Mode, startup.Hook, inspection.Order, module.Candidates, build, verified,
                inspection.TerminalMethods.Verified, legacy != 0 && inspection.IsDirectReShadeMethod(legacy));

            Log.Information(
                "Presentation inspection. Requested {Mode}, hook {Hook}, modules {Count}, version {Version}, API {Api}, " +
                "proxy recognized {Recognized}, depth {Depth}, NvPresent {Nvidia}, order {Order}, result {Result}",
                startup.Mode, startup.Hook, module.Candidates, module.Version ?? "unknown", build?.Api.ToString() ?? "unknown",
                inspection.ReShadeRecognized, inspection.TraversalDepth, inspection.NvPresent, inspection.Order, inspection.Reason);
            Log.Information(
                "Game Present owner {Present}, ResizeBuffers owner {Resize}, proxy methods verified {Proxy}. " +
                "System Present owner {SystemPresent}, ResizeBuffers owner {SystemResize}, system methods verified {System}",
                inspection.GameOwners.Present ?? "unknown", inspection.GameOwners.ResizeBuffers ?? "unknown", verified,
                inspection.SystemOwners.Present ?? "unknown", inspection.SystemOwners.ResizeBuffers ?? "unknown", inspection.TerminalMethods.Verified);

            if (this.getGameTarget().Chain != this.routeChain)
                selection = new(SwapChainOrder.Unknown, PresentationRoute.Game, RouteReason.Changed);

            this.selectedRoute = selection;
            if (selection.IsEvent)
            {
                // Native registration is closed. Attachment never alters the live dispatcher.
                if (ReShadeAddonInterface.TryAttach(module.Handle, build!.Api, startup.Mode, out var receiver))
                {
                    this.nativeChain = (nint)inspection.Terminal;
                    this.StartEventObservation(startup.Mode);
                    this.reShadeAddonInterface = receiver;
                    this.AttachReShadeReceiver(receiver, selection.Route);
                    this.ReportEventRoute(currentRoute: true);
                    return;
                }

                // Adoption can fail even after an exclusive native attempt. Only Boot knows
                // whether the window was unsafe, registration was rejected or the module was absent.
                selection = selection with { Route = PresentationRoute.Game, Reason = RouteReason.NoRegistration };
            }
            else if (selection.IsDisplay)
            {
                if (DisplayHooks.TryInstall(
                        this, inspection, startup.Hook, selection.Route == PresentationRoute.Unwrap,
                        selection.Route == PresentationRoute.Legacy ? legacy : 0, out var hooks, out this.routeCleanup))
                {
                    this.displayHooks = hooks;
                    SwapChainHelper.SetGameDisplaySwapChain(hooks.DisplayChain);
                    hooks.Activate();
                }
                else
                {
                    selection = selection with { Route = PresentationRoute.Game, Reason = RouteReason.SetupFailed };
                }
            }

            this.selectedRoute = selection;
            var startupNotice = this.routeStatus == null && selection.NotifyLimitedSupport(startup.Mode);
            this.ReportRoute(selection.Order, selection.Route, selection.Reason);
            if (startupNotice)
                _ = this.NotifyLimitedSupportAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Optional presentation setup failed. Using game Present");
            this.StopPresentationRoute();
            this.routeChain = (nint)chain;
            this.ReportRoute(SwapChainOrder.Unknown, PresentationRoute.Game, RouteReason.SetupFailed);
        }
    }

    private async Task NotifyLimitedSupportAsync()
    {
        try
        {
            var notifications = await Service<NotificationManager>.GetAsync().ConfigureAwait(false);
            if (this.routeStatus is { Reason: RouteReason.Limited, Capability: ReShadeCapability.Limited })
            {
                notifications.AddNotification(
                    Loc.Localize(
                        "ReShadeLimitedSupportContent",
                        "This ReShade edition has limited add-on support. Dalamud draws in the game, so ReShade effects may include the UI."),
                    Loc.Localize("ReShadeLimitedSupportTitle", "ReShade add-on unavailable"),
                    NotificationType.Info);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not show the ReShade add-on status");
        }
    }

    // A changed proxy can still wrap the same main texture. Retain the strike history across
    // attachment changes until the backend verifies replacement or a main runtime restarts.
    private void StartEventObservation(ReShadeHandlingMode mode)
    {
        this.sessionAdmission ??= new(mode);
        this.eventAdmission = this.sessionAdmission;
    }

    // Caller owns hookCleanupLock. Never wait for a native continuation or receiver here.
    private void StopPresentationRoute()
    {
        this.routeChain = 0;
        this.nativeChain = 0;
        using (this.eventReportLock.EnterScope())
        {
            this.selectedRoute = null;
            Interlocked.Exchange(ref this.eventAdmission, null)?.Invalidate();
        }

        var receiver = Interlocked.Exchange(ref this.reShadeAddonInterface, null);
        var module = Interlocked.Exchange(ref this.routeModule, null);
        var inspection = Interlocked.Exchange(ref this.routeInspection, null);
        SwapChainHelper.ResetGameDisplaySwapChain();
        var display = Interlocked.Exchange(ref this.displayHooks, null);
        var drain = display?.Stop() ?? this.routeCleanup ?? Task.CompletedTask;
        this.displayUnavailable = false;
        this.routeCleanup = receiver == null && module == null && inspection == null ? drain : Task.Run(async () =>
        {
            receiver?.Dispose();
            await drain.ConfigureAwait(false);
            inspection?.Dispose();
            module?.Dispose();
        });
    }

    // Decide before Step so the UI, the recording and any listeners entering this frame agree.
    private void ReportFrameRoute(bool currentRoute, bool drawAtDisplay)
    {
        if (this.eventAdmission != null)
        {
            this.ReportEventRoute(currentRoute);
            return;
        }

        var selected = this.selectedRoute;
        if (!currentRoute)
            this.ReportRoute(SwapChainOrder.Unknown, PresentationRoute.Game, RouteReason.Changed);
        else if (drawAtDisplay && selected is { IsDisplay: true })
            this.ReportRoute(selected.Order, selected.Route, RouteReason.Ready);
        else if (selected is { Route: PresentationRoute.Game })
            this.ReportRoute(selected.Order, PresentationRoute.Game, selected.Reason);
        else
            this.ReportRoute(selected?.Order ?? SwapChainOrder.Unknown, PresentationRoute.Game, RouteReason.SetupFailed);
    }

    private void ReportEventRoute(bool? currentRoute = null)
    {
        // A runtime notification on another thread can revoke a decision just as native Present returns.
        // Serialize the status read and publication so an older observation cannot overwrite the revocation.
        ReShadeRoute? update;
        using (this.eventReportLock.EnterScope())
        {
            if (this.eventAdmission is not { } admission || this.selectedRoute is not { IsEvent: true } selection)
                return;

            // Only setup or a fresh game call can validate a changed chain. Native return and lifecycle
            // callbacks may still belong to the old chain.
            if (currentRoute == null && this.routeStatus?.Reason == RouteReason.Changed)
                return;

            var status = admission.GetStatus();
            var reason = selection.Route == PresentationRoute.Overlay && this.backend is Dx11Win32Backend { SupportsReShadeOverlay: false }
                             ? RouteReason.UnsafeTarget : ReShadeRoute.Describe(status.Reason);
            update = currentRoute == false
                         ? this.PublishRoute(SwapChainOrder.Unknown, PresentationRoute.Game, RouteReason.Changed, status.Strikes)
                         : this.PublishRoute(selection.Order, reason == RouteReason.Ready ? selection.Route : PresentationRoute.Game, reason, status.Strikes);
        }

        LogRoute(update);
    }

    private void ReportRoute(SwapChainOrder order, PresentationRoute route, RouteReason reason) =>
        LogRoute(this.PublishRoute(order, route, reason, this.sessionAdmission?.Strikes ?? 0));

    private ReShadeRoute? PublishRoute(SwapChainOrder order, PresentationRoute route, RouteReason reason, int strikes)
    {
        var policy = this.backend is Dx11Win32Backend renderer
                         ? renderer.CaptureCallbacks ? CallbackPolicy.Capture : CallbackPolicy.Direct
                         : CallbackPolicy.Unknown;
        var inspection = reason == RouteReason.Changed ? null : this.routeInspection;
        var participation = inspection?.NvPresent ?? NvPresentDetector.DetectionResult.Unknown;
        var capability = inspection == null ? ReShadeCapability.Unknown : this.routeModule?.Build?.Full switch
        {
            true => ReShadeCapability.Full,
            false => ReShadeCapability.Limited,
            null => ReShadeCapability.Unknown,
        };
        if (this.routeStatus is { } previous && previous.Order == order && previous.Route == route &&
            previous.Reason == reason && previous.Strikes == strikes && previous.Policy == policy &&
            previous.Capability == capability && previous.Recognized == inspection?.ReShadeRecognized && previous.NvPresent == participation)
            return null;

        var status = new ReShadeRoute(order, route, reason, strikes, policy, capability, inspection?.ReShadeRecognized, participation);
        this.routeStatus = status;
        FrameTimingRecorder.Instance.SetRoute(status);
        return status;
    }

    private static void LogRoute(ReShadeRoute? status)
    {
        if (status == null)
            return;

        Log.Information(
            "UI route {Route}, event {Event}, callback policy {Policy}, reason {Reason}, order {Order}, " +
            "ReShade support {Capability}, NvPresent {Nvidia}, strikes {Strikes}",
            status.Route, status.Event, status.Policy, status.Reason, status.Order, status.Capability, status.NvPresent, status.Strikes);
    }
}
