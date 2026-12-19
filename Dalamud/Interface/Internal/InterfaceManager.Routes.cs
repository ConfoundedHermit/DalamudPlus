using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal;

/// <summary>Resolves and publishes presentation routes outside the frame callbacks.</summary>
internal partial class InterfaceManager
{
    // Keep the all-route rollout independently reversible without changing capture or lock ownership.
    private const bool ProtectAllRoutes = false;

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
            if (failed && Volatile.Read(ref this.pendingDisplayValidation) == target.Chain)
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
                "Presentation inspection. Modules {Count}, version {Version}, API {Api}, full edition {Full}, proxy {Recognized}, " +
                "depth {Depth}, NvPresent {Nvidia}, order {Order}, proxy methods verified {Proxy}, system methods verified {System}, result {Result}",
                module.Candidates, module.Version, build?.Api, build?.Full, inspection.ReShadeRecognized,
                inspection.TraversalDepth, inspection.NvPresent, inspection.Order, verified, inspection.TerminalMethods.Verified, inspection.Reason);

            if (this.getGameTarget().Chain != this.routeChain)
                selection = selection with { Route = PresentationRoute.Game, Reason = RouteReason.Changed };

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
                    this.ReportEventRoute();
                    return;
                }

                selection = selection with
                {
                    Route = PresentationRoute.Game,
                    Reason = startup.Registered ? RouteReason.NoRegistration : RouteReason.UnsafeRegistration,
                };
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
            this.ReportRoute(selection.Order, selection.Route, selection.Reason);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Optional presentation setup failed. Using game Present");
            this.StopPresentationRoute();
            this.routeChain = (nint)chain;
            this.ReportRoute(SwapChainOrder.Unknown, PresentationRoute.Game, RouteReason.SetupFailed);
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
        this.selectedRoute = null;
        Interlocked.Exchange(ref this.eventAdmission, null)?.Invalidate();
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

    private void ReportEventRoute()
    {
        if (this.eventAdmission is not { } admission || this.selectedRoute is not { } selection)
            return;

        var status = admission.GetStatus();
        var reason = selection.Route == PresentationRoute.Overlay &&
                     this.backend is ImGuiBackend.Dx11Win32Backend { SupportsReShadeOverlay: false }
                         ? RouteReason.UnsafeTarget : ReShadeRoute.Describe(status.Reason);
        this.ReportRoute(selection.Order, reason == RouteReason.Ready ? selection.Route : PresentationRoute.Game, reason, status.Strikes, status.LastStrike);
    }

    private void ReportRoute(
        SwapChainOrder order, PresentationRoute route, RouteReason reason, int strikes = 0, ReShadeEventAdmission.Failure lastStrike = default)
    {
        if (this.routeStatus is { } previous && previous.Order == order && previous.Route == route &&
            previous.Reason == reason && previous.Strikes == strikes)
            return;

        this.frameTimingOverlaySource = route switch
        {
            PresentationRoute.Unwrap or PresentationRoute.Dxgi => FrameTimingSource.DxgiPresent,
            PresentationRoute.Legacy => FrameTimingSource.LegacyReShadePresent,
            PresentationRoute.Present => FrameTimingSource.ReShadePresent,
            PresentationRoute.Overlay => FrameTimingSource.ReShadeOverlay,
            _ => FrameTimingSource.None,
        };
        this.routeStatus = new(order, route, reason, strikes);
        Log.Information("UI route {Route}, reason {Reason}, order {Order}, strikes {Strikes}, last cause {Cause}",
                        route, reason, order, strikes, lastStrike);
    }
}
