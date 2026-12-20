using Iced.Intel;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using static Dalamud.Interface.Internal.Unwrapper.NativeMemoryValidation;
using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Interface.Internal.Unwrapper;

/// <summary>Verified display entries captured before hook creation. The inspection owns their lifetime.</summary>
internal readonly unsafe struct SwapChainMethods
{
    private readonly nint table;
    private readonly ulong presentCode;
    private readonly ulong resizeCode;

    /// <summary>Initializes a new instance of the <see cref="SwapChainMethods"/> struct.</summary>
    /// <param name="table">A validated table.</param>
    /// <param name="present">The verified Present address.</param>
    /// <param name="resize">The verified ResizeBuffers address.</param>
    internal SwapChainMethods(nint* table, nint present, nint resize)
    {
        this.table = (nint)table;
        this.Present = present;
        this.ResizeBuffers = resize;
        this.presentCode = *(ulong*)this.Present;
        this.resizeCode = *(ulong*)this.ResizeBuffers;
    }

    /// <summary>Gets the actual Present slot.</summary>
    internal nint Present { get; }

    /// <summary>Gets the actual ResizeBuffers slot.</summary>
    internal nint ResizeBuffers { get; }

    /// <summary>Gets a value indicating whether both entries have been verified.</summary>
    internal bool Verified => this.table != 0;

    /// <summary>Checks that a hook will stay at the verified address, without following a trampoline.</summary>
    /// <param name="method">An entry in the expected module.</param>
    /// <returns>Whether the entry is a readable direct method body.</returns>
    internal static bool IsDirect(nint method)
    {
        // Reject an entry jump even when its target is readable. An x64 instruction occupies at most 15 bytes.
        if (!IsValidReadableMemoryAddress(method, 15) || !IsValidExecutableMemoryAddress(method, 15))
            return false;

        var decoder = Decoder.Create(64, new ByteArrayCodeReader(new ReadOnlySpan<byte>((void*)method, 15).ToArray()));
        decoder.Decode(out var instruction);
        return instruction.FlowControl == FlowControl.Next;
    }

    /// <summary>Verifies the table size and executable entries before using a COM interface.</summary>
    /// <param name="chain">An interface pointer.</param>
    /// <param name="size">The required table size in bytes.</param>
    /// <returns>Whether the interface is readable and each required method is executable.</returns>
    internal static bool HasTable(IDXGISwapChain* chain, int size)
    {
        if (!IsValidReadableMemoryAddress((nint)chain, nint.Size) ||
            !IsValidReadableMemoryAddress((nint)chain->lpVtbl, size))
            return false;

        for (var i = 0; i < size / nint.Size; i++)
        {
            if (!IsValidExecutableMemoryAddress((nint)chain->lpVtbl[i], 1))
                return false;
        }

        return true;
    }

    /// <summary>Rechecks both slots and their entry bytes just before installing the first hook.</summary>
    /// <param name="chain">The retained interface.</param>
    /// <returns>Whether the inspected methods are still installed and unchanged.</returns>
    internal bool StillMatches(IDXGISwapChain* chain) =>
        this.Verified && chain != null && (nint)chain->lpVtbl == this.table &&
        (nint)chain->lpVtbl[8] == this.Present && (nint)chain->lpVtbl[13] == this.ResizeBuffers &&
        *(ulong*)this.Present == this.presentCode && *(ulong*)this.ResizeBuffers == this.resizeCode;

    /// <summary>Checks that replacing the full IDXGISwapChain4 vtable is safe.</summary>
    /// <param name="chain">The retained interface.</param>
    /// <returns>Whether the vtable pointer is writable and the entire table can be copied.</returns>
    internal bool CanReplaceVTable(IDXGISwapChain* chain)
    {
        MEMORY_BASIC_INFORMATION memory;
        return this.StillMatches(chain) &&
               VirtualQuery(chain, &memory, (nuint)sizeof(MEMORY_BASIC_INFORMATION)) != 0 &&
               memory.Protect is PAGE.PAGE_READWRITE or PAGE.PAGE_EXECUTE_READWRITE &&
               HasTable(chain, sizeof(IDXGISwapChain4.Vtbl<IDXGISwapChain4>));
    }
}
