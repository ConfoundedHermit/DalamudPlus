using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;

using Dalamud.NativeUi.BaseTypes.Node;

using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;

namespace Dalamud.NativeUi.Extensions;

/// <summary>
/// Extension methods for AtkUldManager's.
/// </summary>
[SuppressMessage("StyleCop.CSharp.ReadabilityRules", "SA1101:Prefix local calls with this", Justification = "Stylecop doesn't understand Extension Blocks, you cant prefix with 'this'.")]
internal static unsafe class AtkUldManagerExtensions
{
    extension(ref AtkUldManager manager) {
        /// <summary>Appends a newly constructed subtree before the addon refreshes its lists.</summary>
        /// <param name="root">Root of a subtree whose nodes are all new to this manager.</param>
        public void AppendNewSubtreeToObjectList(NodeBase root)
        {
            var nodes = new List<nint> { root };
            foreach (var child in NodeBase.GetLocalChildren(root))
                nodes.Add(child);

            var objects = manager.Objects;
            var count = checked(objects->NodeCount + nodes.Count);
            var buffer = IMemorySpace.GetUISpace()->Realloc<nint>(objects->NodeList, count);
            if (buffer is null)
                throw new OutOfMemoryException();

            objects->NodeList = (AtkResNode**)buffer;
            nodes.CopyTo(new Span<nint>(buffer + objects->NodeCount, nodes.Count));
            objects->NodeCount = count;
        }

        /// <summary>Removes one subtree in place, preserving the order of all other addon nodes.</summary>
        /// <param name="root">Root of the subtree being detached.</param>
        public void RemoveSubtreeFromObjectList(NodeBase root)
        {
            var removed = new HashSet<nint> { root };
            foreach (var child in NodeBase.GetLocalChildren(root))
                removed.Add(child);

            var objects = manager.Objects;
            var nodes = new Span<nint>(objects->NodeList, objects->NodeCount);
            var count = 0;
            foreach (var node in nodes)
            {
                if (!removed.Contains(node))
                    nodes[count++] = node;
            }

            nodes[count..].Clear();
            objects->NodeCount = count;
        }

        /// <summary>
        /// Adds node and all children nodes to this UldManager's Object List.
        /// </summary>
        [OverloadResolutionPriority(1)]
        public void AddNodeToObjectList(NodeBase node)
        {
            if (!manager.ResourceFlags.HasFlag(AtkUldManagerResourceFlag.Initialized)) return;

            manager.AddNodeToObjectList(node.ResNode);

            foreach (var child in NodeBase.GetLocalChildren(node))
            {
                manager.AddNodeToObjectList(child.ResNode);
            }

            manager.UpdateDrawNodeList();
        }

        /// <summary>
        /// Adds just this node to the UldManagers Object List.
        /// </summary>
        [OverloadResolutionPriority(0)]
        public void AddNodeToObjectList(AtkResNode* newNode)
        {
            if (!manager.ResourceFlags.HasFlag(AtkUldManagerResourceFlag.Initialized)) return;
            if (newNode is null) return;

            // If the node is already in the object list, skip.
            if (manager.IsNodeInObjectList(newNode)) return;

            var oldSize = manager.Objects->NodeCount;
            var newSize = oldSize + 1;

            var newBuffer = (AtkResNode**)IMemorySpace.GetUISpace()->Realloc<nint>(manager.Objects->NodeList, newSize);
            newBuffer[newSize - 1] = newNode;

            manager.Objects->NodeList = newBuffer;
            manager.Objects->NodeCount = newSize;
        }

        /// <summary>
        /// Removes node and all children nodes from this UldManager's Object List.
        /// </summary>
        public void RemoveNodeFromObjectList(NodeBase node)
        {
            if (!manager.ResourceFlags.HasFlag(AtkUldManagerResourceFlag.Initialized)) return;
            manager.RemoveNodeFromObjectList(node.ResNode);

            foreach (var child in NodeBase.GetLocalChildren(node))
            {
                manager.RemoveNodeFromObjectList(child.ResNode);
            }

            manager.UpdateDrawNodeList();
        }

        /// <summary>
        /// Removes just this node from the UldManagers Object List.
        /// </summary>
        public void RemoveNodeFromObjectList(AtkResNode* node)
        {
            if (!manager.ResourceFlags.HasFlag(AtkUldManagerResourceFlag.Initialized))
            {
                return;
            }

            if (node is null)
            {
                return;
            }

            // If the node isn't in the object list, skip.
            if (!manager.IsNodeInObjectList(node))
            {
                return;
            }

            var oldSize = manager.Objects->NodeCount;
            var newSize = oldSize - 1;
            var newBuffer = (AtkResNode**)IMemorySpace.GetUISpace()->AllocateZeroedArray<nint>(newSize);

            var newIndex = 0;
            foreach (var index in Enumerable.Range(0, oldSize))
            {
                if (manager.Objects->NodeList[index] != node)
                {
                    newBuffer[newIndex] = manager.Objects->NodeList[index];
                    newIndex++;
                }
            }

            // Note: Free doesn't actually have a size arg, pending update in CS on next API break.
            IMemorySpace.Free(manager.Objects->NodeList, 0);
            manager.Objects->NodeList = newBuffer;
            manager.Objects->NodeCount = newSize;
        }

        private bool IsNodeInObjectList(AtkResNode* node)
        {
            foreach (var objectNode in manager.ObjectNodeSpan)
            {
                if (objectNode.Value == node)
                {
                    return true;
                }
            }

            return false;
        }

        private Span<Pointer<AtkResNode>> ObjectNodeSpan
            => new(manager.Objects->NodeList, manager.Objects->NodeCount);
    }
}
