using System.Diagnostics.CodeAnalysis;

using CheapLoc;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Windows.Settings.Widgets;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Internal;
using Dalamud.Utility;
using Dalamud.Utility.Internal;

namespace Dalamud.Interface.Internal.Windows.Settings.Tabs;

[SuppressMessage(
    "StyleCop.CSharp.DocumentationRules",
    "SA1600:Elements should be documented",
    Justification = "Internals")]
internal sealed class SettingsTabExperimental : SettingsTab
{
    private readonly SettingsEntry<bool> devModeEntry;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsTabExperimental"/> class.
    /// </summary>
    public SettingsTabExperimental()
    {
        this.devModeEntry = new SettingsEntry<bool>(
            LazyLoc.Localize("DalamudSettingEnableDeveloperMode", "Enable Developer Mode"),
            LazyLoc.Localize("DalamudSettingEnableDeveloperModeHint", "Unlocks developer-specific settings."),
            c => c.DevMode ?? false,
            (v, c) => c.DevMode = v);

        var canDefaultStartupAsserts = false;
        var startupAssertsEntry = new SettingsEntry<bool>(
            LazyLoc.Localize("DalamudSettingEnableImGuiAssertsAtStartup", "Always enable ImGui asserts at startup"),
            LazyLoc.Localize(
                "DalamudSettingEnableImGuiAssertsAtStartupHint",
                "This will enable ImGui asserts every time the game starts."),
            c =>
            {
                canDefaultStartupAsserts = c.ImGuiAssertsEnabledAtStartup is null;
                return c.ImGuiAssertsEnabledAtStartup ?? false;
            },
            (v, c) => c.ImGuiAssertsEnabledAtStartup = v,
            change: _ => canDefaultStartupAsserts = false,
            visibility: () => this.devModeEntry.Value);

        // EnumSettingsEntry draws the description before the pending-choice warning. Use one
        // immutable decision for both, including when the entry appears in search results.
        ReShadeRoute? displayedRoute = null;
        this.Entries =
        [
            new SettingsEntry<bool>(
                LazyLoc.Localize("DalamudSettingsPluginTest", "Get plugin testing builds"),
                LazyLoc.Localize(
                    "DalamudSettingsPluginTestHint",
                    "Receive testing prereleases for selected plugins.\nTo opt-in to testing builds for a plugin, you have to right click it in the \"Installed Plugins\" tab of the plugin installer and select \"Receive plugin testing versions\"."),
                c => c.DoPluginTest,
                (v, c) =>
                {
                    c.DoPluginTest = v;
                    _ = Service<PluginManager>.Get().ReloadAllReposAsync();
                }),
            new HintSettingsEntry(
                LazyLoc.Localize(
                    "DalamudSettingsPluginTestWarning",
                    "Testing plugins may contain bugs or crash your game. Please only enable this if you are aware of the risks."),
                ImGuiColors.AttentionForeground),

            new GapSettingsEntry(5),

            new ButtonSettingsEntry(
                LazyLoc.Localize("DalamudSettingsClearHidden", "Clear hidden plugins"),
                LazyLoc.Localize(
                    "DalamudSettingsClearHiddenHint",
                    "Restore plugins you have previously hidden from the plugin installer."),
                () =>
                {
                    var configuration = Service<DalamudConfiguration>.Get();
                    configuration.HiddenPluginInternalName.Clear();
                    configuration.QueueSave();
                }),

            new GapSettingsEntry(5, true),

            new GroupSettingsEntry(
                this.devModeEntry,
                new HintSettingsEntry(
                    LazyLoc.Localize(
                        "DalamudSettingEnableDeveloperModeDescription",
                        "Developer mode adds various features to Dalamud that are useful to plugin developers. This includes, but is not limited to:")),
                new BulletSettingsEntry(
                    LazyLoc.Localize("DalamudSettingEnableDeveloperModeDevPlugins", "Loading plugins from local paths")),
                new BulletSettingsEntry(
                    LazyLoc.Localize("DalamudSettingEnableDeveloperModeTitleMenu", "A developer menu entry on the title screen")),
                new BulletSettingsEntry(
                    LazyLoc.Localize("DalamudSettingEnableDeveloperModeAsserts", "A window showing failed ImGui asserts")),
                new BulletSettingsEntry(
                    LazyLoc.Localize("DalamudSettingEnableDeveloperModeMainThread", "Checks that plugins call game APIs in safe ways")),
                new BulletSettingsEntry(
                    LazyLoc.Localize("DalamudSettingEnableDeveloperModeHooks", "Verification of plugin hooks")),
                new HintSettingsEntry(
                    LazyLoc.Localize(
                        "DalamudSettingEnableDeveloperModeDescriptionEnd",
                        "These can sometimes cause plugins to behave differently. If you are encountering issues, please try again with developer mode disabled."))),

            new DevPluginsSettingsEntry(
                visibility: () => this.devModeEntry.Value,
                locationAdded: () =>
                {
                    if (canDefaultStartupAsserts && Service<DalamudConfiguration>.Get().ImGuiAssertsEnabledAtStartup is null)
                        startupAssertsEntry.Value = true;
                }),

            new SettingsEntry<bool>(
                LazyLoc.Localize("DalamudSettingEnableImGuiAsserts", "Enable ImGui asserts"),
                LazyLoc.Localize(
                    "DalamudSettingEnableImGuiAssertsHint",
                    "If this setting is enabled, a window containing further details will be shown when an internal assertion in ImGui fails.\nWe recommend enabling this when developing plugins. " +
                    "This setting does not persist and will reset when the game restarts.\nUse the setting below to enable it at startup."),
                c => Service<InterfaceManager>.Get().ShowAsserts,
                (v, _) => Service<InterfaceManager>.Get().ShowAsserts = v,
                visibility: () => this.devModeEntry.Value),

            startupAssertsEntry,

            new GapSettingsEntry(5, true),

            new ThirdRepoSettingsEntry(),

            new GapSettingsEntry(5, true),

            new EnumSettingsEntry<ReShadeHandlingMode>(
                LazyLoc.Localize("DalamudSettingsReShadeHandlingMode", "ReShade handling mode"),
                LazyLoc.Localize(
                    "DalamudSettingsReShadeHandlingModeHint",
                    "You may try different options to work around problems you may encounter.\nRestart is required for changes to take effect."),
                c => c.ReShadeHandlingMode,
                (v, c) => c.ReShadeHandlingMode = v,
                fallbackValue: ReShadeHandlingMode.Default,
                warning: pending =>
                    displayedRoute?.WarnVTable(pending, Service<DalamudConfiguration>.Get().SwapChainHookMode) == true
                        ? Loc.Localize("ReShadeLegacyVTableWarning", "VTable mode uses DXGI Present for this legacy request.")
                        : null)
            {
                FriendlyEnumDescriptionGetter = _ => DescribePresentation(displayedRoute = Service<InterfaceManager>.Get().RouteStatus),
                FriendlyEnumNameGetter = x => x switch
                {
                    ReShadeHandlingMode.Default => "Default",
                    ReShadeHandlingMode.UnwrapReShade => "Unwrap",
                    ReShadeHandlingMode.ReShadeAddonPresent => "ReShade Addon (present)",
                    ReShadeHandlingMode.ReShadeAddonReShadeOverlay => "ReShade Addon (reshade_overlay)",
                    ReShadeHandlingMode.HookReShadeDxgiSwapChainOnPresent => "Hook ReShade::DXGISwapChain::OnPresent",
                    ReShadeHandlingMode.None => "Do not handle",
                    _ => "<invalid>",
                },
            },

            /* // Making this a console command instead, for now
            new GapSettingsEntry(5, true),

            new EnumSettingsEntry<SwapChainHelper.HookMode>(
                Loc.Localize("DalamudSettingsSwapChainHookMode", "Swap chain hooking mode"),
                Loc.Localize(
                    "DalamudSettingsSwapChainHookModeHint",
                    "Depending on addons aside from Dalamud you use, you may have to use different options for Dalamud and other addons to cooperate.\nRestart is required for changes to take effect."),
                c => c.SwapChainHookMode,
                (v, c) => c.SwapChainHookMode = v,
                fallbackValue: SwapChainHelper.HookMode.ByteCode),
                */

            /* Disabling profiles after they've been enabled doesn't make much sense, at least not if the user has already created profiles.
            new GapSettingsEntry(5, true),

            new SettingsEntry<bool>(
                Loc.Localize("DalamudSettingsEnableProfiles", "Enable plugin collections"),
                Loc.Localize("DalamudSettingsEnableProfilesHint", "Enables plugin collections, which lets you create toggleable lists of plugins."),
                c => c.ProfilesEnabled,
                (v, c) => c.ProfilesEnabled = v),
                */
        ];
    }

    public override string Title => Loc.Localize("DalamudSettingsExperimental", "Experimental");

    public override SettingsOpenKind Kind => SettingsOpenKind.Experimental;

    public override SettingsEntry[] Entries { get; }

    public override void Draw()
    {
        base.Draw();

        ImGui.TextColoredWrapped(
            ImGuiColors.DalamudGrey,
            "Total memory used by Dalamud & Plugins: " + Util.FormatBytes(GC.GetTotalMemory(false)));
        ImGuiHelpers.ScaledDummy(15);
    }

    internal static string DescribePresentation(ReShadeRoute? active)
    {
        if (active == null)
            return string.Empty;

        var text = active.Route switch
        {
            PresentationRoute.Late => Loc.Localize("ReShadeActiveLate", "Dalamud draws at ReShade’s late event, after the normal effects stage."),
            PresentationRoute.Present => Loc.Localize("ReShadeActivePresent", "Dalamud draws at ReShade Present (event 74), before the normal effects stage. Effects may include the UI."),
            PresentationRoute.Overlay => Loc.Localize("ReShadeActiveOverlay", "Dalamud draws during ReShade’s overlay (event 81). A later copy can affect visibility."),
            PresentationRoute.Unwrap => Loc.Localize("ReShadeActiveUnwrap", "Dalamud draws at the system swap chain after ReShade."),
            PresentationRoute.Legacy => Loc.Localize("ReShadeActiveLegacy", "Dalamud draws in ReShade’s legacy handler before effects."),
            PresentationRoute.Dxgi => Loc.Localize("ReShadeActiveDxgi", "Dalamud draws at DXGI Present on the ReShade proxy. Effects may include the UI."),
            _ => active.Reason switch
            {
                RouteReason.NoProxy => Loc.Localize("ReShadeReasonNoProxy", "The game presents without a verified ReShade proxy."),
                RouteReason.AmbiguousModules => Loc.Localize("ReShadeReasonAmbiguousModules", "Multiple possible ReShade modules are loaded."),
                RouteReason.UnknownOrder => Loc.Localize("ReShadeReasonUnknownOrder", "The order of the graphics layers is unknown."),
                RouteReason.UnverifiedBuild => Loc.Localize("ReShadeReasonUnverifiedBuild", "The ReShade build or add-on interface could not be verified."),
                RouteReason.UnsafeTarget => Loc.Localize("ReShadeReasonUnsafeTarget", "The selected presentation target could not be verified."),
                RouteReason.AvoidNvidia => Loc.Localize("ReShadeReasonAvoidNvidia", "Dalamud draws in the game to avoid hooking NVIDIA’s presentation layer. ReShade effects may include the UI."),
                RouteReason.Limited => Loc.Localize("ReShadeReasonLimited", "This ReShade edition has limited add-on support."),
                RouteReason.UnsafeRegistration => Loc.Localize("ReShadeReasonUnsafeRegistration", "Exclusive access for ReShade registration was unavailable at startup."),
                RouteReason.NoRegistration => Loc.Localize("ReShadeReasonNoRegistration", "A compatible ReShade registration was unavailable. Check the Boot log for the native startup result."),
                RouteReason.UnsupportedLegacy => Loc.Localize("ReShadeReasonUnsupportedLegacy", "The legacy ReShade handler could not be verified."),
                RouteReason.SetupFailed => Loc.Localize("ReShadeReasonSetupFailed", "The requested display hooks could not be installed safely."),
                RouteReason.Changed => Loc.Localize("ReShadeReasonChanged", "The game’s swap chain changed."),
                RouteReason.Observing => Loc.Localize("ReShadeReasonObserving", "Checking ReShade event delivery."),
                RouteReason.NoCapability => Loc.Localize("ReShadeReasonNoCapability", "Full add-on delivery has yet to be confirmed."),
                RouteReason.NoRuntime => Loc.Localize("ReShadeReasonNoRuntime", "No matching ReShade runtime event arrived on the last observed frame."),
                RouteReason.AmbiguousDelivery => Loc.Localize("ReShadeReasonAmbiguousDelivery", "ReShade event delivery was ambiguous."),
                RouteReason.InsufficientCoverage => Loc.Localize("ReShadeReasonInsufficientCoverage", "The presentation region could not be verified."),
                RouteReason.Strike => Loc.Localize("ReShadeReasonStrike", "One event draw was unreliable. Checking delivery again."),
                RouteReason.Disabled => Loc.Localize("ReShadeReasonDisabled", "Two event draws were unreliable. Game drawing will continue until the target or runtime is replaced."),
                _ => string.Empty,
            },
        };
        if (active.Route == PresentationRoute.Game && active.Reason != RouteReason.AvoidNvidia)
            text = Loc.Localize("ReShadeGameDraw", "Dalamud draws in the game.") + " " + text;

        return Loc.Localize("ReShadeActiveSession", "Active this session") + " — " + text;
    }
}
