using System;
using System.Numerics;
using System.Reflection;

using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Tooltip;
using Dalamud.Game.Tooltip.Classes;
using Dalamud.NativeUi.BaseTypes.Node;
using Dalamud.NativeUi.Extensions;

using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

using Xunit;

namespace Dalamud.Test.Game.Tooltip;

[Collection("Native framework render synchronization")]
public class TooltipServiceTests
{
    private const int HintOffset = 0x390;

    [Fact]
    public void DisposalSuppressesCapturedListenersAndRejectsLateRegistration()
    {
        using var fixture = new TooltipFixture();
        var scope = new TooltipPluginScoped(null);
        scope.RegisterListener(TooltipType.Item, (_, _) => { });
        var listener = Assert.Single(fixture.Service.EventListeners);

        scope.DisposeService();
        scope.DisposeService();
        Assert.True(listener.IsRequestedToClear);
        Assert.Throws<ObjectDisposedException>(() => scope.RegisterListener(TooltipType.Item, (_, _) => { }));
        Assert.Empty(fixture.Service.EventListeners);
    }

    [Fact]
    public unsafe void FailedListenerReleasesCopyAndPreservesOtherListenersAndHintPosition()
    {
        using var fixture = new TooltipFixture();
        var addon = new AddonItemDetail();
        var offset = (short*)((byte*)&addon + HintOffset);
        *offset = 22;
        int* values = stackalloc int[] { 1, 0, 0, 1 };
        var detail = new NumberArrayData { IntArray = values };
        NumberArrayData** arrays = stackalloc NumberArrayData*[(int)NumberArrayType.ItemDetail + 1];
        arrays[(int)NumberArrayType.ItemDetail] = &detail;
        var args = new AddonRequestedUpdateArgs { Addon = &addon, NumberArrayData = (nint)arrays };
        fixture.Config.TooltipOrder = ["Duplicate", "Duplicate"];
        fixture.Dispatch(AddonEvent.PreRequestedUpdate, args);
        fixture.Dispatch(AddonEvent.PostRequestedUpdate, args);
        Assert.Equal(22, *offset);

        var scope = new TooltipPluginScoped(null);
        var texture = new TooltipEntryTests.Texture();
        var nextCalled = false;
        scope.RegisterListener(TooltipType.Item, (_, tooltip) =>
        {
            tooltip.AddTexture(texture, Vector2.One);
            throw new InvalidOperationException();
        });
        scope.RegisterListener(TooltipType.Item, (_, _) => nextCalled = true);
        args.PreventOriginal();
        fixture.Dispatch(AddonEvent.PreRequestedUpdate, args);
        Assert.False(nextCalled);
        Assert.Null(texture.Copy);
        args.PreventOriginalRequested = false;
        fixture.Dispatch(AddonEvent.PreRequestedUpdate, args);
        fixture.Dispatch(AddonEvent.PostRequestedUpdate, args);
        scope.DisposeService();

        Assert.True(nextCalled);
        Assert.Equal(1, texture.Copy!.Disposals);
        Assert.Equal(0, texture.Disposals);
        Assert.Equal(22, *offset);
    }

    [Theory]
    [InlineData(AddonEvent.PreFinalize, false)]
    [InlineData(AddonEvent.PreFinalize, true)]
    [InlineData(AddonEvent.PostRequestedUpdate, false)]
    [InlineData(AddonEvent.PostRequestedUpdate, true)]
    [InlineData(AddonEvent.PostRequestedUpdate, false, true)]
    public unsafe void InterruptedUpdateRestoresOnlyItsOwnOffset(AddonEvent cleanup, bool anotherWriter, bool veto = false)
    {
        using var fixture = new TooltipFixture();
        var addon = new AddonItemDetail();
        var args = new AddonRequestedUpdateArgs { Addon = &addon };
        var offset = (short*)((byte*)&addon + HintOffset);
        *offset = 22;

        // Simulate the height of one panel without constructing native game nodes.
        var service = fixture.Service;
        service.GetType().GetMethod("ReserveItemSpace", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [args.Addon.Address, 92]);
        Assert.Equal(114, *offset);
        if (anotherWriter)
            *offset = 42;

        if (veto)
            args.PreventOriginal();

        fixture.Dispatch(cleanup, args);
        Assert.Equal(anotherWriter ? 42 : 22, *offset);
    }

    [Fact]
    public unsafe void RemovingAPanelPreservesInterleavedNodesAndClearsTheTail()
    {
        var root = new StubNode(10);
        var contents = new StubNode(11);
        root.ChildNodes.Add(contents);
        contents.ChildNodes.Add(new StubNode(12));
        root.ChildNodes.Add(new StubNode(13));
        nint* pointers = stackalloc nint[] { 1, 10, 11, 2, 12, 13, 3 };
        var objects = new AtkUldObjectInfo { NodeList = (AtkResNode**)pointers, NodeCount = 7 };
        var manager = new AtkUldManager { Objects = &objects };

        manager.RemoveSubtreeFromObjectList(root);
        Assert.Equal(3, objects.NodeCount);
        Assert.Equal(new nint[] { 1, 2, 3, 0, 0, 0, 0 }, new ReadOnlySpan<nint>(pointers, 7).ToArray());
    }

    private sealed unsafe class StubNode(nint address) : NodeBase
    {
        internal override AtkResNode* ResNode => (AtkResNode*)address;
    }
}
