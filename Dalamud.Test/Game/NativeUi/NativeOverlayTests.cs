using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

using Dalamud.Game;
using Dalamud.Game.ClientState;
using Dalamud.Game.NativeUi;
using Dalamud.Game.NativeWrapper;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Component.GUI;

using Xunit;

namespace Dalamud.Test.Game.NativeUi;

public unsafe class NativeOverlayTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly Framework framework = (Framework)RuntimeHelpers.GetUninitializedObject(typeof(Framework));
    private readonly ClientState client = (ClientState)RuntimeHelpers.GetUninitializedObject(typeof(ClientState));
    private readonly NativeOverlay overlay = (NativeOverlay)RuntimeHelpers.GetUninitializedObject(typeof(NativeOverlay));

    public NativeOverlayTests()
    {
        // Exercise the real event subscriptions without game hooks or native windows.
        typeof(NativeOverlay).GetField("frameworkService", PrivateInstance)!.SetValue(this.overlay, this.framework);
        typeof(NativeOverlay).GetField("clientState", PrivateInstance)!.SetValue(this.overlay, this.client);
        typeof(NativeOverlay).GetField("overlayAddons", PrivateInstance)!.SetValue(this.overlay, new Dictionary<int, OverlayAddon>());
    }

    private IFramework.OnUpdateDelegate? Update =>
        (IFramework.OnUpdateDelegate?)typeof(Framework).GetField(nameof(Framework.Update), PrivateInstance)!.GetValue(this.framework);

    private IClientState.LogoutDelegate? Logout =>
        (IClientState.LogoutDelegate?)typeof(ClientState).GetField(nameof(ClientState.Logout), PrivateInstance)!.GetValue(this.client);

    [Fact]
    public void ExistingNameplateIsCheckedUntilReadyAndKeepsLogoutFallback()
    {
        AtkUnitBase native = default;
        AtkUnitBasePtr nameplate = &native;
        this.overlay.CheckExistingNameplate(() => nameplate);
        var tick = Assert.IsType<IFramework.OnUpdateDelegate>(this.Update);
        tick(this.framework);
        Assert.Same(tick, this.Update);

        native.Flags1A1 |= 1; // IsReady after OnSetup
        tick(this.framework);
        Assert.Null(this.Update);
        Assert.IsType<IClientState.LogoutDelegate>(this.Logout)(0, 0);
        Assert.Null(this.Logout);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LogoutOrDisappearanceCancelsPendingCheck(bool logout)
    {
        AtkUnitBase native = default;
        AtkUnitBasePtr nameplate = &native;
        var checks = 0;
        this.overlay.CheckExistingNameplate(() =>
        {
            checks++;
            return nameplate;
        });
        var tick = Assert.IsType<IFramework.OnUpdateDelegate>(this.Update);
        if (logout)
        {
            Assert.IsType<IClientState.LogoutDelegate>(this.Logout)(0, 0);
        }
        else
        {
            nameplate = default;
            tick(this.framework);
        }

        Assert.Null(this.Update);
        Assert.Null(this.Logout);
        tick(this.framework); // A delegate snapshot taken before cancellation must be harmless.
        Assert.Equal(logout ? 1 : 2, checks);
    }
}
