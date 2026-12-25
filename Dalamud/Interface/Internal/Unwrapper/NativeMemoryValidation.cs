using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Interface.Internal.Unwrapper;

/// <summary>Checks memory protection before inspecting graphics interfaces and native entry points.</summary>
/// <remarks>Memory protection alone cannot establish COM identity or preserve object lifetime.</remarks>
internal static unsafe class NativeMemoryValidation
{
    /// <summary>Checks that the entire range is readable.</summary>
    /// <param name="p">Start address.</param>
    /// <param name="size">Byte count.</param>
    /// <returns>Whether all requested bytes are readable.</returns>
    internal static bool IsValidReadableMemoryAddress(nint p, nint size) => HasProtection(p, size, executable: false);

    /// <summary>Checks that the entire range is executable.</summary>
    /// <param name="p">Start address.</param>
    /// <param name="size">Byte count.</param>
    /// <returns>Whether all requested bytes are executable.</returns>
    internal static bool IsValidExecutableMemoryAddress(nint p, nint size) => HasProtection(p, size, executable: true);

    private static bool HasProtection(nint address, nint size, bool executable)
    {
        while (size > 0)
        {
            MEMORY_BASIC_INFORMATION region;
            if (address < 0x10000 || address > unchecked((nint)0x7FFF_FFFFFFFFUL) ||
                VirtualQuery((void*)address, &region, (nuint)sizeof(MEMORY_BASIC_INFORMATION)) == 0 ||
                region.State != MEM.MEM_COMMIT)
                return false;

            var allowed = executable
                              ? region.Protect is PAGE.PAGE_EXECUTE or PAGE.PAGE_EXECUTE_READ or PAGE.PAGE_EXECUTE_READWRITE or PAGE.PAGE_EXECUTE_WRITECOPY
                              : region.Protect is PAGE.PAGE_READONLY or PAGE.PAGE_READWRITE or PAGE.PAGE_EXECUTE_READ or PAGE.PAGE_EXECUTE_READWRITE;
            if (!allowed)
                return false;

            var remaining = (nint)region.BaseAddress + (nint)region.RegionSize - address;
            if (remaining <= 0)
                return false;

            var count = Math.Min(remaining, size);
            size -= count;
            address += count;
        }

        return size == 0;
    }
}
