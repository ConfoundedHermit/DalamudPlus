using System;

using CheapLoc;

using Dalamud.Configuration.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Interface.Internal.Windows.Settings.Tabs;
using Dalamud.Utility.Timing;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Xunit;

using Hook = Dalamud.Interface.Internal.SwapChainHelper.HookMode;
using Mode = Dalamud.Interface.Internal.ReShadeHandling.ReShadeHandlingMode;
using Route = Dalamud.Interface.Internal.ReShadeHandling.PresentationRoute;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class ReShadeRouteTests
{
    private const string FullDigest = "DF86E94E6ED75C8CC19866A33064CA6467E6122F8BCDB595F8D234241540852B";
    private const string StandardDigest = "6A8C5EEF0E68EDC7CBC97D5BB215A765345BF02D945D2FD16D7807F77CC4A5A5";
    private const SwapChainOrder Nvidia = SwapChainOrder.ReShadeAboveNvPresent;
    private const SwapChainOrder SystemRuntime = SwapChainOrder.ReShadeAboveSystem;

    // The NVIDIA column applies to both hook modes. Keep the stored numbers independent of enum order.
    private static readonly (int Saved, Mode Request, Route Nvidia, Route ByteCode, Route VTable)[] Matrix =
    [
        (0, Mode.Default, Route.Late, Route.Unwrap, Route.Unwrap),
        (2, Mode.ReShadeAddonPresent, Route.Present, Route.Present, Route.Present),
        (3, Mode.ReShadeAddonReShadeOverlay, Route.Overlay, Route.Overlay, Route.Overlay),
        (1, Mode.UnwrapReShade, Route.Game, Route.Unwrap, Route.Unwrap),
        (-1, Mode.None, Route.Game, Route.Dxgi, Route.Dxgi),
        (4, Mode.HookReShadeDxgiSwapChainOnPresent, Route.Game, Route.Legacy, Route.Dxgi),
    ];

    [Theory]
    [InlineData("059168B9D8AAA694A02A64342409FA26DFDF335035F2C0184CC61581DEFFC3BC", "6.7.3.2150", 18, false)]
    [InlineData("EC9245D05C11751F2AC0D2256E6921AD8FB36BE9172EF6D587856591EB729A25", "6.7.3.2148", 18, true)]
    [InlineData("B2945C29E7095491A901746B400E58DB9B1592AB092BACF2A888CE37F02D08DA", "6.8.0.2158", 20, false)]
    [InlineData("0CEE63F9C9F13F3AC909C5B4903F4DBB4B719A7AB3B4F13B0DEAF83C814B94F7", "6.8.0.2155", 20, true)]
    [InlineData("432B6980CF601EC5C2FBFECE39DFCC8950163A1716A60642D169AB7F737CEE0C", "6.9.0.2245", 21, false)]
    [InlineData("3077D9683D2A567DC86C2D936D817B6E9CB7BDD31F060EB8223F6ABD6ADDC75B", "6.9.0.2243", 21, true)]
    [InlineData(StandardDigest, "6.9.1.2253", 21, false)]
    [InlineData(FullDigest, "6.9.1.2251", 21, true)]
    public void EachPinnedEditionSelectsOnlyItsEligibleRoutes(string digest, string version, int api, bool full)
    {
        var build = Assert.IsType<ReShadeBuild>(ReShadeBuild.Identify(digest));
        Assert.Equal(version, build.Version);
        Assert.Equal((uint)api, build.Api);
        Assert.Equal(full, build.Full);
        foreach (var row in Matrix)
        {
            Check(row.Request, Nvidia, Hook.ByteCode, row.Nvidia);
            Check(row.Request, Nvidia, Hook.VTable, row.Nvidia);
            Check(row.Request, SystemRuntime, Hook.ByteCode, row.ByteCode);
            Check(row.Request, SystemRuntime, Hook.VTable, row.VTable);
        }

        void Check(Mode request, SwapChainOrder order, Hook hook, Route expected)
        {
            var selection = ReShadeRoute.Select(request, hook, order, 1, build, true, order == SystemRuntime, true);
            var requiresEvents = expected is Route.Late or Route.Present or Route.Overlay;
            var reason = expected == Route.Game ? RouteReason.AvoidNvidia : RouteReason.Ready;
            if (requiresEvents && !full)
            {
                expected = Route.Game;
                reason = RouteReason.Limited;
            }

            Assert.Equal(new ReShadeRoute(order, expected, reason), selection);
            Assert.Equal(requiresEvents && full, selection.IsEvent);
            Assert.Equal(expected is Route.Unwrap or Route.Dxgi or Route.Legacy, selection.IsDisplay);
            Assert.Equal(!full && request is Mode.ReShadeAddonPresent or Mode.ReShadeAddonReShadeOverlay, selection.NotifyLimitedSupport(request));
            var (source, eventId) = expected switch
            {
                Route.Game => (FrameTimingSource.GameOverlay, 0),
                Route.Present => (FrameTimingSource.ReShadePresent, 74),
                Route.Late => (FrameTimingSource.ReShadeLatePresent, 75),
                Route.Overlay => (FrameTimingSource.ReShadeOverlay, 81),
                Route.Legacy => (FrameTimingSource.LegacyReShadePresent, 0),
                _ => (FrameTimingSource.DxgiPresent, 0),
            };
            Assert.Equal(source, selection.Source);
            Assert.Equal(eventId == 0 ? (int?)null : eventId, selection.Event);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncompleteEvidenceKeepsEveryRequestOnTheGameRoute(bool vtable)
    {
        var hook = vtable ? Hook.VTable : Hook.ByteCode;
        var known = ReShadeBuild.Identify(FullDigest);
        var unknown = ReShadeBuild.Identify("0" + FullDigest[1..]);
        Assert.Null(unknown);
        foreach (var row in Matrix)
        {
            Check(SwapChainOrder.System, 1, known, true, RouteReason.NoProxy);
            Check(SwapChainOrder.NvPresent, 1, known, true, RouteReason.AvoidNvidia);
            Check(SwapChainOrder.Unknown, 1, known, true, RouteReason.UnknownOrder);
            foreach (var order in new[] { Nvidia, SystemRuntime })
            {
                Check(order, 0, null, false, RouteReason.NoProxy);
                Check(order, 2, known, true, RouteReason.AmbiguousModules);
                Check(order, 1, unknown, true, RouteReason.UnverifiedBuild);
                Check(order, 1, known, false, RouteReason.UnsafeTarget);
            }

            void Check(SwapChainOrder order, int candidates, ReShadeBuild? build, bool verified, RouteReason reason)
            {
                var result = ReShadeRoute.Select(row.Request, hook, order, candidates, build, verified, true, true);
                Assert.Equal(new ReShadeRoute(order, Route.Game, reason), result);
                Assert.False(result.IsDisplay);
                Assert.False(result.IsEvent);
                Assert.False(result.NotifyLimitedSupport(row.Request));
                Assert.False(result.WarnVTable(Mode.HookReShadeDxgiSwapChainOnPresent, Hook.VTable));
            }
        }
    }

    [Fact]
    public void UnverifiedLegacyOrSystemMethodsDisqualifyOnlyTheRoutesThatNeedThem()
    {
        var build = ReShadeBuild.Identify(FullDigest);
        Assert.Equal(RouteReason.UnsupportedLegacy, Select(Mode.HookReShadeDxgiSwapChainOnPresent, Hook.ByteCode).Reason);
        Assert.Equal(Route.Dxgi, Select(Mode.HookReShadeDxgiSwapChainOnPresent, Hook.VTable).Route);
        foreach (var hook in Enum.GetValues<Hook>())
        {
            Assert.Equal(RouteReason.UnsafeTarget, Select(Mode.Default, hook).Reason);
            Assert.Equal(RouteReason.UnsafeTarget, Select(Mode.UnwrapReShade, hook).Reason);
            Assert.Equal(Route.Present, Select(Mode.ReShadeAddonPresent, hook).Route);
            Assert.Equal(Route.Overlay, Select(Mode.ReShadeAddonReShadeOverlay, hook).Route);
            Assert.Equal(Route.Dxgi, Select(Mode.None, hook).Route);
            Assert.Equal(RouteReason.UnsafeTarget, Select((Mode)99, hook).Reason);
        }

        Assert.Equal(RouteReason.UnsafeTarget, Select(Mode.ReShadeAddonPresent, (Hook)99).Reason);

        ReShadeRoute Select(Mode request, Hook hook) =>
            ReShadeRoute.Select(request, hook, SystemRuntime, 1, build, true, false, false);
    }

    [Fact]
    public void SessionDescriptionIdentifiesTheActiveRouteAndOnlyTheObservedReason()
    {
        Loc.SetupWithFallbacks(typeof(SettingsTabExperimental).Assembly);
        Assert.Equal(
            "Active this session — Dalamud draws at ReShade’s late event, after the normal effects stage.",
            SettingsTabExperimental.DescribePresentation(new(Nvidia, Route.Late, RouteReason.Ready)));
        Assert.Equal(
            "Active this session — Dalamud draws in the game to avoid hooking NVIDIA’s presentation layer. ReShade effects may include the UI.",
            SettingsTabExperimental.DescribePresentation(new(Nvidia, Route.Game, RouteReason.AvoidNvidia)));
        Assert.Contains("event 74", SettingsTabExperimental.DescribePresentation(new(Nvidia, Route.Present, RouteReason.Ready)));
        Assert.Contains("event 81", SettingsTabExperimental.DescribePresentation(new(Nvidia, Route.Overlay, RouteReason.Ready)));
        Check(RouteReason.Limited, "limited add-on support");
        Check(RouteReason.AmbiguousModules, "Multiple possible ReShade modules");
        Check(RouteReason.UnverifiedBuild, "build or add-on interface");
        Check(RouteReason.UnsafeRegistration, "registration was unavailable at startup");
        Check(RouteReason.NoRegistration, "A compatible ReShade registration was unavailable. Check the Boot log");
        Check(RouteReason.SetupFailed, "display hooks could not be installed");
        Check(RouteReason.NoRuntime, "No matching ReShade runtime event");
        Check(RouteReason.UnsupportedLegacy, "legacy ReShade handler");
        Check(RouteReason.Strike, "Checking delivery again");
        Check(RouteReason.Disabled, "until the target or runtime is replaced");

        static void Check(RouteReason reason, string explanation)
        {
            var text = SettingsTabExperimental.DescribePresentation(new(SystemRuntime, Route.Game, reason));
            Assert.StartsWith("Active this session — Dalamud draws in the game.", text);
            Assert.Contains(explanation, text);
        }
    }

    [Fact]
    public void LiveStatusRetainsOnePolicyAndExpiresInspectionEvidenceOnAChainChange()
    {
        FrameTimingRecorder.Instance.SetEnabled(false);
        using var fixture = new InterfaceShutdownTests.ShutdownFixture();
        using var terminal = new SwapChainProxyFixture(0);
        using var proxy = new SwapChainProxyFixture(terminal.Address);
        using var inspection = SwapChainInspection.Inspect(
            proxy.Address, SwapChainProxyFixture.Module,
            (chain, address) => chain == terminal.Address ? (2, "NvPresent64.dll") : proxy.Resolve(chain, address));
        fixture.SetField("routeInspection", inspection);
        fixture.SetField("selectedRoute", new ReShadeRoute(Nvidia, Route.Late, RouteReason.Ready));
        fixture.BindDetour<Action<Mode>>("StartEventObservation")(Mode.Default);
        var report = fixture.BindDetour<Action<bool, bool>>("ReportFrameRoute");
        report(true, false);
        Assert.Equal(CallbackPolicy.Unknown, fixture.Manager.RouteStatus?.Policy);
        fixture.PrepareStepBackend();
        report(true, false);
        var observed = Assert.IsType<ReShadeRoute>(fixture.Manager.RouteStatus);
        Assert.Equal(CallbackPolicy.Direct, observed.Policy);
        Assert.Equal(NvPresentDetector.DetectionResult.Detected, observed.NvPresent);
        Assert.True(observed.Recognized);
        Assert.Equal(FrameTimingSource.GameOverlay, observed.Source);
        Assert.Null(observed.Event);
        report(true, false);
        Assert.Same(observed, fixture.Manager.RouteStatus);

        report(false, false);
        var changed = Assert.IsType<ReShadeRoute>(fixture.Manager.RouteStatus);
        Assert.Equal(RouteReason.Changed, changed.Reason);
        Assert.Equal(CallbackPolicy.Direct, changed.Policy);
        Assert.Equal(NvPresentDetector.DetectionResult.Unknown, changed.NvPresent);
        Assert.Null(changed.Recognized);
        fixture.BindDetour<Action<bool?>>("ReportEventRoute")(null);
        Assert.Same(changed, fixture.Manager.RouteStatus);
        report(true, false);
        Assert.Equal(observed, fixture.Manager.RouteStatus);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public void StoredPreferencesAndPendingEditsRemainSeparateFromLiveStatus(int savedHook, bool nvidia)
    {
        var order = nvidia ? Nvidia : SystemRuntime;
        var hook = savedHook == 0 ? Hook.ByteCode : Hook.VTable;
        FrameTimingRecorder.Instance.SetEnabled(false);
        foreach (var row in Matrix)
        {
            var settings = JsonConvert.SerializeObject(new { ReShadeHandlingModeV2 = row.Saved, SwapChainHookMode = savedHook });
            var config = JsonConvert.DeserializeObject<DalamudConfiguration>(settings)!;
            Assert.Equal(row.Request, config.ReShadeHandlingMode);
            Assert.Equal(hook, config.SwapChainHookMode);
            var saved = JObject.FromObject(config);
            Assert.Equal(row.Saved, (int)saved["ReShadeHandlingModeV2"]!);
            Assert.Equal(savedHook, (int)saved["SwapChainHookMode"]!);

            foreach (var build in new[] { ReShadeBuild.Identify(FullDigest), ReShadeBuild.Identify(StandardDigest), null })
            {
                using var fixture = new InterfaceShutdownTests.ShutdownFixture();
                var selected = ReShadeRoute.Select(config.ReShadeHandlingMode, config.SwapChainHookMode, order, 1, build, true, !nvidia, true);
                fixture.SetField("dalamudConfiguration", config);
                fixture.SetField("selectedRoute", selected);
                if (selected.IsEvent)
                {
                    CheckEventStatus(fixture, selected, row.Request);
                }
                else
                {
                    var report = fixture.BindDetour<Action<bool, bool>>("ReportFrameRoute");
                    report(true, selected.IsDisplay);
                }

                var current = Assert.IsType<ReShadeRoute>(fixture.Manager.RouteStatus);
                Assert.Equal(selected, current);
                foreach (var pending in Matrix)
                {
                    config.ReShadeHandlingMode = pending.Request;
                    var warn = build != null && !nvidia && hook == Hook.VTable && pending.Request == Mode.HookReShadeDxgiSwapChainOnPresent;
                    Assert.Equal(warn, current.WarnVTable(config.ReShadeHandlingMode, config.SwapChainHookMode));
                    Assert.Same(current, fixture.Manager.RouteStatus);
                }

                config.ReShadeHandlingMode = row.Request;
            }
        }

        Assert.False(FrameTimingRecorder.Instance.IsEnabled);
    }

    private static void CheckEventStatus(InterfaceShutdownTests.ShutdownFixture fixture, ReShadeRoute selection, Mode request)
    {
        var start = fixture.BindDetour<Action<Mode>>("StartEventObservation");
        start(request);
        var admission = Assert.IsType<ReShadeEventAdmission>(fixture.GetField("eventAdmission"));
        var report = fixture.BindDetour<Action<bool, bool>>("ReportFrameRoute");
        Expect(RouteReason.Observing, 0);
        Frame(false, false);
        Expect(RouteReason.NoCapability, 0);
        if (request != Mode.ReShadeAddonPresent)
        {
            Assert.False(admission.BeginFrame(10, 1));
            admission.Publish();
            admission.ExecuteCommandList(20);
            Assert.False(admission.Present(20, 30, 10, true));
            admission.EndFrame(true);
            Expect(RouteReason.NoRuntime, 0);
        }

        for (var strikes = 0; strikes < 2; ++strikes)
        {
            Frame(false, true);
            Expect(RouteReason.Ready, strikes);
            Frame(true, false);
            Expect(strikes == 0 ? RouteReason.Strike : RouteReason.Disabled, strikes + 1);
        }

        // Reattaching after a proxy change is not proof of a new back buffer.
        fixture.BindDetour<Action>("StopPresentationRoute")();
        Assert.Null(fixture.GetField("eventAdmission"));
        fixture.SetField("selectedRoute", selection);
        start(request);
        Assert.Same(admission, fixture.GetField("eventAdmission"));
        Frame(false, true);
        Expect(RouteReason.Disabled, 2);
        admission.Invalidate(replaced: true);
        Expect(RouteReason.Observing, 0);
        Frame(false, true);
        Expect(RouteReason.Ready, 0);

        void Frame(bool active, bool deliver)
        {
            Assert.Equal(active, admission.BeginFrame(10, 1));
            admission.Publish();
            if (deliver)
            {
                admission.ExecuteCommandList(20);
                Assert.False(admission.Present(20, 30, 10, true));
                if (request != Mode.ReShadeAddonPresent)
                    Assert.False(admission.RuntimeEvent(40, 20, 10));
            }

            admission.EndFrame(true);
        }

        void Expect(RouteReason reason, int strikes)
        {
            report(true, false);
            var expected = reason == RouteReason.Ready ? selection.Route : Route.Game;
            Assert.Equal(new ReShadeRoute(selection.Order, expected, reason, strikes), fixture.Manager.RouteStatus);
            var current = fixture.Manager.RouteStatus;
            report(true, false);
            Assert.Same(current, fixture.Manager.RouteStatus);
            Assert.Equal(current!.Source, fixture.Manager.FrameTimingOverlaySource);
        }
    }
}
