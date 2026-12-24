using System;

using Dalamud.Game.NativeUi;
using Dalamud.Game.NativeWrapper;
using Dalamud.NativeUi.Extensions;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.FFXIV.Component.GUI;

using Xunit;

namespace Dalamud.Test.Game.NativeUi;

public unsafe class OverlayAddonTests
{
    [Fact]
    public void SetupSkipsRemovedNodesAndAssignsDistinctIdsBeforeAttach()
    {
        var overlay = CreateOverlay();
        AtkResNode* nodes = stackalloc AtkResNode[4];
        var first = new Node(nodes);
        var removed = new Node(nodes + 1);
        var last = new Node(nodes + 2);
        first.OnAttach = () => overlay.RemoveNode(removed);

        overlay.AddNode(first);
        overlay.AddNode(removed);
        overlay.AddNode(last);
        overlay.Setup();

        Assert.Equal(0, removed.Attaches);
        Assert.True(first.Id > 1);
        Assert.NotEqual(first.Id, last.Id);
        overlay.RemoveNode(first);
        var replacement = new Node(nodes + 3);
        overlay.AddNode(replacement);
        Assert.NotEqual(last.Id, replacement.Id);
        Assert.True(overlay.ContainsNode(new Node(nodes + 2), last.NodePointer));
    }

    [Fact]
    public void UpdateAllowsSelfRemovalAndDefersNewNodesUntilNextFrame()
    {
        var overlay = CreateOverlay();
        AtkResNode* nodes = stackalloc AtkResNode[3];
        var first = new Node(nodes);
        var last = new Node(nodes + 1);
        var added = new Node(nodes + 2);
        first.OnUpdate = () =>
        {
            overlay.RemoveNode(first);
            overlay.AddNode(added);
        };

        overlay.Setup();
        overlay.AddNode(first);
        overlay.AddNode(last);
        overlay.Tick();
        Assert.Equal(1, first.Detaches);
        Assert.Equal(1, last.Updates);
        Assert.Equal(0, added.Updates);
        overlay.Tick();
        Assert.Equal(1, first.Updates);
        Assert.Equal(2, last.Updates);
        Assert.Equal(1, added.Updates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DetachCallbackCanRemoveAnotherNodeDuringLogoutOrScopeDisposal(bool logout)
    {
        var overlay = CreateOverlay();
        var otherOwner = CreateOverlay();
        AtkResNode* nodes = stackalloc AtkResNode[4];
        var first = new Node(nodes);
        var removed = new Node(nodes + 1);
        var last = new Node(nodes + 2);
        var other = new Node(nodes + 3);
        first.OnDetach = () => overlay.RemoveNode(removed);

        overlay.Setup();
        overlay.AddNode(first);
        overlay.AddNode(removed);
        overlay.AddNode(last);
        overlay.AttachNode(other, other.NodePointer, otherOwner);

        if (logout)
            overlay.FinalizeNodes();
        else
            overlay.DetachNodes(overlay);

        Assert.Equal(1, first.Detaches);
        Assert.Equal(1, removed.Detaches);
        Assert.Equal(1, last.Detaches);
        Assert.Equal(logout ? 1 : 0, other.Detaches);

        if (logout)
            overlay.Setup();
        overlay.Tick();
        Assert.Equal(0, removed.Updates);
        Assert.Equal(logout ? 2 : 1, last.Attaches);
        Assert.Equal(logout ? 1 : 0, last.Updates);
        Assert.Equal(1, other.Updates);
    }

    [Fact]
    public void FailedDetachCanBeRetriedAndPartialAttachIsRolledBack()
    {
        var overlay = CreateOverlay();
        AtkResNode native = default;
        var node = new Node(&native) { OnDetach = () => throw new InvalidOperationException() };
        overlay.Setup();
        overlay.AddNode(node);
        Assert.Throws<InvalidOperationException>(() => overlay.RemoveNode(node));
        Assert.True(overlay.ContainsNode(node, node.NodePointer));
        node.OnDetach = null;
        overlay.RemoveNode(node);
        Assert.False(overlay.ContainsNode(node, node.NodePointer));

        node.OnAttach = () => throw new InvalidOperationException();
        overlay.AddNode(node);
        Assert.Equal(3, node.Detaches);
        Assert.False(overlay.ContainsNode(node, node.NodePointer));
    }

    [Fact]
    public void ReboxedNodeCanOnlyBeRemovedByItsOwner()
    {
        var overlay = CreateOverlay();
        AtkResNode native = default;
        var node = new ValueNode((nint)(&native));
        overlay.AddNode(node);
        overlay.DetachNode(node, CreateOverlay());
        Assert.True(overlay.ContainsNode(node, node.NodePointer));
        overlay.RemoveNode(node);
        Assert.False(overlay.ContainsNode(node, node.NodePointer));
    }

    [Fact]
    public void KernelTextureHasNoResourcePath()
    {
        TextureResourceHandle handle = default;
        handle.FileName.Capacity = 15;
        handle.FileName.Length = 1;
        handle.FileName[0] = (byte)'A';
        var resource = new AtkTextureResource { TexFileResourceHandle = &handle };
        AtkUldAsset asset = default;
        asset.AtkTexture.Resource = &resource;
        asset.AtkTexture.TextureType = TextureType.Resource;
        var part = new AtkUldPart { UldAsset = &asset };
        Assert.Equal("A", part.LoadedPath);

        asset.AtkTexture.TextureType = TextureType.KernelTexture;
        Assert.Empty(part.LoadedPath);
    }

    private static TestOverlay CreateOverlay()
    {
        var overlay = new TestOverlay { InternalName = "TestOverlay", Title = "Test" };
        // This fixture has no native addon or game thread.
        GC.SuppressFinalize(overlay);
        return overlay;
    }

    private sealed class TestOverlay : OverlayAddon, INativeOverlayProvider
    {
        public void AddNode(IOverlayNode node, int depthLayer = 0) => this.AttachNode(node, node.NodePointer, this);

        public void RemoveNode(IOverlayNode node, int depthLayer = 0) => this.DetachNode(node, this);

        public void Setup() => this.OnSetup(null, []);

        public void Tick() => this.OnUpdate(null);

        public void FinalizeNodes() => this.OnFinalize(null);
    }

    private readonly record struct ValueNode(nint NodePointer) : IOverlayNode
    {
        public void PerformAttach(AtkUnitBasePtr atkUnitBase) { }
        public void PerformDetach(AtkUnitBasePtr atkUnitBase) { }
        public void Update() { }
    }

    private sealed class Node(AtkResNode* pointer) : IOverlayNode
    {
        public nint NodePointer => (nint)pointer;
        public uint Id { get; private set; }
        public int Attaches { get; private set; }
        public int Detaches { get; private set; }
        public int Updates { get; private set; }
        public Action? OnAttach { get; set; }
        public Action? OnDetach { get; set; }
        public Action? OnUpdate { get; set; }

        public void PerformAttach(AtkUnitBasePtr atkUnitBase)
        {
            this.Id = pointer->NodeId;
            this.Attaches++;
            this.OnAttach?.Invoke();
        }

        public void PerformDetach(AtkUnitBasePtr atkUnitBase)
        {
            this.Detaches++;
            this.OnDetach?.Invoke();
        }

        public void Update()
        {
            this.Updates++;
            this.OnUpdate?.Invoke();
        }
    }
}
