using System.Collections.Generic;

using Dalamud.NativeUi.BaseTypes.Addon;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Dalamud.Game.NativeUi;

/// <summary>
/// NativeAddon Implementation for use as an overlay addon within dalamud.
/// </summary>
internal class OverlayAddon : NativeAddon
{
    private readonly List<Registration> nodes = [];
    private Registration[]? snapshot;
    private uint nextNodeId = 2; // The root node uses ID 1.
    private bool ready;

    /// <summary>
    /// Initializes a new instance of the <see cref="OverlayAddon"/> class.
    /// </summary>
    public OverlayAddon()
    {
        this.IsOverlayAddon = true;
    }

    // A callback can remove and free another node. Snapshot registrations only when
    // membership changes and check their current state before each callback.
    private Registration[] Snapshot => this.snapshot ??= this.nodes.ToArray();

    /// <summary>Checks both queued and attached registrations.</summary>
    /// <param name="node">Plugin node.</param>
    /// <param name="address">Native node address.</param>
    /// <returns>Whether either identity is registered on this layer.</returns>
    internal bool ContainsNode(IOverlayNode node, nint address)
    {
        foreach (var entry in this.nodes)
        {
            if (ReferenceEquals(entry.Node, node) || entry.Address == address)
                return true;
        }

        return false;
    }

    /// <summary>Registers a node and attaches it once the addon has completed setup.</summary>
    /// <param name="node">Node to attach.</param>
    /// <param name="address">Native address reserved for this registration.</param>
    /// <param name="owner">Service that owns the registration.</param>
    internal void AttachNode(IOverlayNode node, nint address, INativeOverlayProvider owner)
    {
        var entry = new Registration(node, address, owner);
        this.nodes.Add(entry);
        this.snapshot = null;

        if (this.ready)
        {
            this.Attach(entry);
            this.RefreshNodeLists();
        }
    }

    /// <summary>Detaches a node or cancels its queued attachment.</summary>
    /// <param name="node">Node to remove.</param>
    /// <param name="owner">Service that owns the registration.</param>
    internal void DetachNode(IOverlayNode node, INativeOverlayProvider owner)
    {
        // A value-type implementation is boxed separately for AddNode and RemoveNode.
        var address = node.NodePointer;
        foreach (var entry in this.nodes)
        {
            if (!ReferenceEquals(entry.Owner, owner) || (!ReferenceEquals(entry.Node, node) && entry.Address != address))
                continue;

            if (entry.Detaching)
                throw new InvalidOperationException("The overlay node is already being detached.");
            if (entry.DestroyWithAddon)
                throw new InvalidOperationException("The overlay is destroying a node that failed to detach.");

            // Let explicit removal fail if the plugin could not unlink its node.
            // The caller must be able to retry before freeing the native memory.
            var attached = entry.Attached;
            this.Detach(entry);
            this.Forget(entry);
            if (attached)
                this.RefreshNodeLists();
            return;
        }
    }

    /// <summary>Removes one plugin's nodes, isolating failures during unload.</summary>
    /// <param name="owner">Service being disposed.</param>
    internal void DetachNodes(INativeOverlayProvider owner)
    {
        var changed = false;
        foreach (var entry in this.Snapshot)
        {
            if (!entry.Removed && !entry.DestroyWithAddon && ReferenceEquals(entry.Owner, owner))
            {
                // Disposal can run inside PerformDetach during logout. Let the outer
                // call finish unlinking the node, but never queue it for another login.
                entry.Retire = true;
                if (entry.Detaching) continue;

                changed |= entry.Attached;

                // A failed callback may have left the node linked. Reserve its address
                // and keep it alive for a final detach attempt when the addon closes.
                if (this.TryDetach(entry))
                    this.Forget(entry);
            }
        }

        if (changed)
            this.RefreshNodeLists();
    }

    /// <inheritdoc/>
    protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValueSpan)
    {
        base.OnSetup(addon, atkValueSpan);

        this.ready = true;
        foreach (var entry in this.Snapshot)
        {
            if (!entry.Removed && !entry.Attached)
                this.Attach(entry);
        }

        this.RefreshNodeLists();
    }

    /// <inheritdoc/>
    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        base.OnUpdate(addon);

        foreach (var entry in this.Snapshot)
        {
            if (!entry.Attached || entry.Retire) continue;

            try
            {
                entry.Node.Update();
                entry.UpdateFailed = false;
            }
            catch (Exception e)
            {
                // Keep trying each frame, but report only the first failure until recovery.
                if (entry.UpdateFailed) continue;
                entry.UpdateFailed = true;
                this.Log.Error(e, "An exception occurred while updating {nodeType}", entry.Node.GetType().Name);
            }
        }
    }

    /// <inheritdoc/>
    protected override unsafe void OnFinalize(AtkUnitBase* addon)
    {
        // Keep successful detachments queued for the next setup. The game can
        // destroy nodes left on the draw list, so never reattach a failed one.
        this.ready = false;
        foreach (var entry in this.Snapshot)
        {
            if (entry.Removed || entry.DestroyWithAddon) continue;

            if (!this.TryDetach(entry))
                entry.DestroyWithAddon = true;
            else if (entry.Retire)
                this.Forget(entry);
        }

        this.RefreshNodeLists();
        base.OnFinalize(addon);
    }

    /// <inheritdoc/>
    protected override void OnDestroyed()
    {
        // A PreFinalize listener can suppress OnFinalize. Only unlinked, queued
        // nodes are safe to keep once the game has destroyed the native addon.
        this.ready = false;
        foreach (var entry in this.nodes)
        {
            if (!entry.Attached && !entry.Detaching && !entry.Retire) continue;

            entry.Attached = false;
            entry.Removed = true;
        }

        if (this.nodes.RemoveAll(static entry => entry.Removed) != 0)
            this.snapshot = null;
    }

    private unsafe void Attach(Registration entry)
    {
        try
        {
            var pointer = entry.Node.GetAsAtkResNode();
            if (entry.Removed || (nint)pointer != entry.Address)
            {
                this.Forget(entry);
                return;
            }

            pointer->NodeId = this.nextNodeId++;
            entry.Attached = true;
            entry.Node.PerformAttach(this.InternalAddon);
        }
        catch (Exception e)
        {
            this.Log.Error(e, "An exception occurred while attaching {nodeType}", entry.Node.GetType().Name);
            if (this.TryDetach(entry))
                this.Forget(entry);
        }
    }

    private unsafe void Detach(Registration entry)
    {
        if (!entry.Attached) return;

        entry.Attached = false;
        entry.Detaching = true;
        try
        {
            if (entry.Node.NodePointer == entry.Address)
                entry.Node.PerformDetach(this.InternalAddon);
        }
        catch
        {
            entry.Attached = !entry.Removed;
            entry.Retire = true;
            throw;
        }
        finally
        {
            entry.Detaching = false;
        }
    }

    private bool TryDetach(Registration entry)
    {
        try
        {
            this.Detach(entry);
            return true;
        }
        catch (Exception e)
        {
            this.Log.Error(e, "An exception occurred while detaching {nodeType}", entry.Node.GetType().Name);
            return false;
        }
    }

    private void Forget(Registration entry)
    {
        entry.Removed = true;
        entry.Attached = false;
        this.nodes.Remove(entry);
        this.snapshot = null;
    }

    private unsafe void RefreshNodeLists()
    {
        if (this.InternalAddon is null) return;
        this.InternalAddon->UldManager.UpdateDrawNodeList();
        this.InternalAddon->UpdateCollisionNodeList(false);
    }

    private sealed class Registration(IOverlayNode node, nint address, INativeOverlayProvider owner)
    {
        public IOverlayNode Node { get; } = node;

        public nint Address { get; } = address;

        public INativeOverlayProvider Owner { get; } = owner;

        public bool Attached { get; set; }

        public bool UpdateFailed { get; set; }

        public bool Detaching { get; set; }

        public bool Retire { get; set; }

        public bool DestroyWithAddon { get; set; }

        public bool Removed { get; set; }
    }
}
