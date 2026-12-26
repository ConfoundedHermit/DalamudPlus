using System.Runtime.InteropServices;

using Dalamud.Game.Addon.Lifecycle;
using Dalamud.NativeUi.BaseTypes.Addon;
using Dalamud.NativeUi.BaseTypes.Node;

using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Component.GUI;

using Xunit;

namespace Dalamud.Test.Game.NativeUi;

public unsafe class NativeVirtualTableTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CopyUsesOnlyDeclaredSlotsAndPadsOnlyAddons(bool addon)
    {
        var tableSize = addon ? sizeof(AtkUnitBase.AtkUnitBaseVirtualTable) : sizeof(AtkResNode.AtkResNodeVirtualTable);
        var slots = tableSize / sizeof(nint);
        var capacity = addon ? AddonVirtualTable.VirtualTableEntryCount : slots;
        Assert.True(slots <= capacity);
        nint* source = stackalloc nint[capacity + 1];
        nint* destination = stackalloc nint[capacity + 1];
        for (var i = 0; i <= capacity; i++)
        {
            source[i] = i + 1;
            destination[i] = -1;
        }

        var table = new IMemorySpace.IMemorySpaceVirtualTable { Malloc = &Allocate };
        var allocator = new TestAllocator { Space = new IMemorySpace { VirtualTable = &table }, Buffer = destination };
        var copy = addon
                       ? (nint)NativeAddon.CopyVirtualTable(&allocator.Space, (AtkUnitBase.AtkUnitBaseVirtualTable*)source)
                       : (nint)NodeBase.CopyVirtualTable(&allocator.Space, (AtkResNode.AtkResNodeVirtualTable*)source);

        Assert.Equal((nint)destination, copy);
        Assert.Equal((ulong)(capacity * sizeof(nint)), allocator.RequestedBytes);
        for (var i = 0; i < capacity; i++)
            Assert.Equal(i < slots ? source[i] : 0, destination[i]);
        Assert.Equal((nint)(-1), destination[capacity]);
    }

    [Fact]
    public void SupportedNodeTablesFitTheBaseNodeCopy()
    {
        var size = sizeof(AtkResNode.AtkResNodeVirtualTable);
        Assert.Equal(sizeof(AtkImageNode.AtkImageNodeVirtualTable), size);
        Assert.Equal(sizeof(AtkTextNode.AtkTextNodeVirtualTable), size);
        Assert.Equal(sizeof(AtkNineGridNode.AtkNineGridNodeVirtualTable), size);
        Assert.Equal(sizeof(AtkCounterNode.AtkCounterNodeVirtualTable), size);
        Assert.Equal(sizeof(AtkCollisionNode.AtkCollisionNodeVirtualTable), size);
        Assert.Equal(sizeof(AtkComponentNode.AtkComponentNodeVirtualTable), size);
    }

    [UnmanagedCallersOnly]
    private static void* Allocate(IMemorySpace* space, ulong size, ulong alignment)
    {
        var allocator = (TestAllocator*)space;
        allocator->RequestedBytes = size;
        return allocator->Buffer;
    }

    private struct TestAllocator
    {
        public IMemorySpace Space;
        public nint* Buffer;
        public ulong RequestedBytes;
    }
}
