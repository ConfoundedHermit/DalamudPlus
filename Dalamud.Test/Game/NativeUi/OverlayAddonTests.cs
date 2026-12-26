using System;

using Dalamud.Game.NativeUi;
using Dalamud.Game.NativeWrapper;
using Dalamud.NativeUi.Extensions;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.FFXIV.Component.GUI;

using Serilog;
using Serilog.Core;
using Serilog.Events;

using Xunit;

namespace Dalamud.Test.Game.NativeUi;

[Collection("Native framework render synchronization")]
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
        {
            overlay.Destroy();
            overlay.Setup();
        }

        overlay.Tick();
        Assert.Equal(0, removed.Updates);
        Assert.Equal(logout ? 2 : 1, last.Attaches);
        Assert.Equal(logout ? 1 : 0, last.Updates);
        Assert.Equal(1, other.Updates);
    }

    [Fact]
    public void UpdateReportsOncePerFailingNodeUntilItRecovers()
    {
        var error = new InvalidOperationException();
        var sink = new FailureLog(error);
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var previous = Log.Logger;
        TestOverlay overlay;
        try
        {
            // NativeAddon captures its contextual logger during construction.
            Log.Logger = logger;
            overlay = CreateOverlay();
        }
        finally
        {
            Log.Logger = previous;
        }

        AtkResNode* nodes = stackalloc AtkResNode[2];
        var first = new Node(nodes) { OnUpdate = () => throw error };
        var second = new Node(nodes + 1) { OnUpdate = first.OnUpdate };
        overlay.Setup();
        overlay.AddNode(first);
        overlay.AddNode(second);
        for (var i = 0; i < 100; i++)
            overlay.Tick();

        Assert.Equal(2, sink.Count);
        Assert.Equal(100, first.Updates);
        first.OnUpdate = null;
        overlay.Tick();
        first.OnUpdate = second.OnUpdate;
        overlay.Tick();
        Assert.Equal(3, sink.Count);
        overlay.RemoveNode(first);
        overlay.Tick();
        Assert.Equal(102, first.Updates);
        Assert.Equal(103, second.Updates);
        Assert.Equal(3, sink.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedScopeDetachRetainsNodeUntilUnlinkedOrDestroyed(bool retrySucceeds)
    {
        var overlay = CreateOverlay();
        AtkResNode* nodes = stackalloc AtkResNode[2];
        var failed = new Node(nodes) { OnDetach = () => throw new InvalidOperationException() };
        var other = new Node(nodes + 1);
        overlay.Setup();
        overlay.AddNode(failed);
        overlay.AddNode(other);
        overlay.DetachNodes(overlay);
        overlay.Tick();
        Assert.True(overlay.ContainsNode(failed, failed.NodePointer));
        Assert.False(overlay.ContainsNode(other, other.NodePointer));
        Assert.Equal(0, failed.Updates);

        if (retrySucceeds)
            failed.OnDetach = null;
        overlay.FinalizeNodes();
        Assert.Equal(2, failed.Detaches);
        Assert.Equal(!retrySucceeds, overlay.ContainsNode(failed, failed.NodePointer));
        if (!retrySucceeds)
        {
            overlay.DetachNodes(overlay);
            Assert.Throws<InvalidOperationException>(() => overlay.RemoveNode(failed));
            Assert.Equal(2, failed.Detaches);
        }

        overlay.Destroy();
        Assert.False(overlay.ContainsNode(failed, failed.NodePointer));
        overlay.Setup();
        Assert.Equal(1, failed.Attaches);
    }

    [Fact]
    public void DestructionWithoutFinalizeDropsLinkedNodesAndWaitsForSetup()
    {
        var overlay = CreateOverlay();
        var otherOwner = CreateOverlay();
        AtkResNode* nodes = stackalloc AtkResNode[2];
        var failed = new Node(nodes) { OnDetach = () => throw new InvalidOperationException() };
        var linked = new Node(nodes + 1);
        overlay.Setup();
        overlay.AddNode(failed);
        overlay.AttachNode(linked, linked.NodePointer, otherOwner);
        overlay.DetachNodes(overlay);

        // A PreFinalize listener can suppress the original callback.
        overlay.Destroy();
        Assert.False(overlay.ContainsNode(failed, failed.NodePointer));
        Assert.False(overlay.ContainsNode(linked, linked.NodePointer));
        var replacement = new Node(nodes);
        overlay.AddNode(replacement);
        Assert.Equal(0, replacement.Attaches);
        overlay.Setup();
        overlay.Tick();
        Assert.Equal(1, replacement.Updates);
        Assert.Equal(0, linked.Updates);
        Assert.Equal(1, failed.Detaches);
    }

    [Fact]
    public void ReentrantRemoveCannotForgetANodeWhileDetachIsInProgress()
    {
        var overlay = CreateOverlay();
        AtkResNode native = default;
        var node = new Node(&native);
        Exception? nestedFailure = null;
        node.OnDetach = () =>
        {
            nestedFailure = Record.Exception(() => overlay.RemoveNode(node));
            throw new InvalidOperationException();
        };

        overlay.Setup();
        overlay.AddNode(node);
        overlay.DetachNodes(overlay);
        Assert.IsType<InvalidOperationException>(nestedFailure);
        Assert.True(overlay.ContainsNode(node, node.NodePointer));
        overlay.Tick();
        Assert.Equal(0, node.Updates);

        node.OnDetach = null;
        overlay.FinalizeNodes();
        Assert.Equal(2, node.Detaches);
        Assert.False(overlay.ContainsNode(node, node.NodePointer));
    }

    [Fact]
    public void DisposalDuringFinalizeDoesNotRequeueTheDetachingNode()
    {
        var overlay = CreateOverlay();
        AtkResNode native = default;
        var node = new Node(&native) { OnDetach = () => overlay.DetachNodes(overlay) };
        overlay.Setup();
        overlay.AddNode(node);
        overlay.FinalizeNodes();
        overlay.Setup();
        Assert.Equal(1, node.Detaches);
        Assert.Equal(1, node.Attaches);
        Assert.False(overlay.ContainsNode(node, node.NodePointer));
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

        public void Destroy() => this.OnDestroyed();
    }

    private sealed class FailureLog(Exception error) : ILogEventSink
    {
        public int Count { get; private set; }

        public void Emit(LogEvent logEvent)
        {
            if (ReferenceEquals(logEvent.Exception, error))
                this.Count++;
        }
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
