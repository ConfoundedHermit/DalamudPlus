using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dalamud.Support;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Interface.ImGuiBackend.Helpers;

/// <summary>
/// Removes ReShade and GShade wrappers from COM interfaces used for rendering.
/// </summary>
internal static unsafe class ReShadePeeler
{
    /// <summary>
    /// Peels <see cref="IDXGISwapChain"/> if it is wrapped by ReShade.
    /// </summary>
    /// <param name="comptr">[inout] The COM pointer to an instance of <see cref="IDXGISwapChain"/>.</param>
    /// <typeparam name="T">A COM type that is or extends <see cref="IDXGISwapChain"/>.</typeparam>
    /// <returns><c>true</c> if peeled.</returns>
    public static bool PeelSwapChain<T>(ComPtr<T>* comptr)
        where T : unmanaged, IDXGISwapChain.Interface =>
        PeelIUnknown(comptr, sizeof(IDXGISwapChain.Vtbl<IDXGISwapChain>));

    private static bool PeelIUnknown<T>(ComPtr<T>* comptr, nint vtblSize)
        where T : unmanaged, IUnknown.Interface
    {
        var changed = false;

        // Bound each peel call to 64 distinct wrappers.
        var visited = new HashSet<nint>();
        using var inspection = new ProxyInspection();
        while (comptr->Get() != null && inspection.IsProxy((nint)comptr->Get()))
        {
            if (visited.Count >= 64)
                break;

            var currentObject = (nint)comptr->Get();
            if (!visited.Add(currentObject))
                break;

            // Scan pointer-sized fields through offset 0x20 for an underlying interface. This is a layout heuristic.
            var peeled = false;
            for (nint i = 8; i <= 0x20; i += 8)
            {
                var ppObjectBehind = (nint)comptr->Get() + i;

                // Validate the candidate, its vtable, and its function pointers before querying its interface.
                if (!IsValidReadableMemoryAddress(ppObjectBehind, 8))
                    continue;

                var pObjectBehind = *(nint*)ppObjectBehind;

                if (!IsValidReadableMemoryAddress(pObjectBehind, nint.Size))
                    continue;
                var pObjectBehindVtbl = *(nint*)pObjectBehind;

                if (!IsValidReadableMemoryAddress(pObjectBehindVtbl, vtblSize))
                    continue;

                var valid = true;
                for (var j = 0; valid && j < vtblSize; j += nint.Size)
                    valid &= IsValidExecutableMemoryAddress(*(nint*)(pObjectBehindVtbl + j), 1);
                if (!valid)
                    continue;

                // Borrow the candidate without AddRef; this temporary pointer must not be disposed.
                // QueryInterface acquires the reference transferred to comptr on successful replacement.
                var punk = default(ComPtr<IUnknown>);
                punk.Attach((IUnknown*)pObjectBehind);

                using var comptr2 = default(ComPtr<T>);
                if (punk.As(&comptr2).Value != 0 || comptr2.Get() == null)
                    continue;

                // A self-reference is not a successfully removed wrapper.
                if ((nint)comptr2.Get() == currentObject)
                    continue;

                comptr2.Swap(comptr);
                changed = true;
                peeled = true;
                break;
            }

            // Stop when this wrapper matches but exposes no valid underlying interface.
            if (!peeled)
                break;
        }

        return changed;
    }

    // Check current mappings only; readable memory does not establish COM identity or preserve object lifetime.
    private static bool IsValidReadableMemoryAddress(nint p, nint size)
    {
        if (size < 0)
            return false;

        while (size > 0)
        {
            if (!IsValidUserspaceMemoryAddress(p))
                return false;

            MEMORY_BASIC_INFORMATION mbi;
            if (VirtualQuery((void*)p, &mbi, (nuint)sizeof(MEMORY_BASIC_INFORMATION)) == 0)
                return false;

            if (mbi is not
                {
                    State: MEM.MEM_COMMIT,
                    Protect: PAGE.PAGE_READONLY or PAGE.PAGE_READWRITE or PAGE.PAGE_EXECUTE_READ
                    or PAGE.PAGE_EXECUTE_READWRITE,
                })
                return false;

            var regionEnd = (nint)mbi.BaseAddress + (nint)mbi.RegionSize;
            var checkedSize = regionEnd - p;
            if (checkedSize <= 0)
                return false;
            checkedSize = Math.Min(checkedSize, size);
            size -= checkedSize;
            p += checkedSize;
        }

        return true;
    }

    // Check executable protection across the requested range without retaining the mapped memory.
    private static bool IsValidExecutableMemoryAddress(nint p, nint size)
    {
        if (size < 0)
            return false;

        while (size > 0)
        {
            if (!IsValidUserspaceMemoryAddress(p))
                return false;

            MEMORY_BASIC_INFORMATION mbi;
            if (VirtualQuery((void*)p, &mbi, (nuint)sizeof(MEMORY_BASIC_INFORMATION)) == 0)
                return false;

            if (mbi is not
                {
                    State: MEM.MEM_COMMIT,
                    Protect: PAGE.PAGE_EXECUTE or PAGE.PAGE_EXECUTE_READ or PAGE.PAGE_EXECUTE_READWRITE
                    or PAGE.PAGE_EXECUTE_WRITECOPY,
                })
                return false;

            var regionEnd = (nint)mbi.BaseAddress + (nint)mbi.RegionSize;
            var checkedSize = regionEnd - p;
            if (checkedSize <= 0)
                return false;
            checkedSize = Math.Min(checkedSize, size);
            size -= checkedSize;
            p += checkedSize;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidUserspaceMemoryAddress(nint p)
    {
        // https://learn.microsoft.com/en-us/windows-hardware/drivers/gettingstarted/virtual-address-spaces
        // A 64-bit process on 64-bit Windows has a virtual address space within the 128-terabyte range
        // 0x000'00000000 through 0x7FFF'FFFFFFFF.
        return p >= 0x10000 && p <= unchecked((nint)0x7FFF_FFFFFFFFUL);
    }

    /// <summary>Retains each method owner and its classification for one peel.</summary>
    internal sealed class ProxyInspection : IDisposable
    {
        private readonly Dictionary<nint, (ModuleReference Owner, bool IsProxy)> modules = [];

        /// <inheritdoc/>
        public void Dispose()
        {
            foreach (var entry in this.modules)
                entry.Value.Owner.Dispose();

            this.modules.Clear();
        }

        /// <summary>Checks all three IUnknown methods, even when they share an owner.</summary>
        /// <param name="obj">A borrowed COM interface.</param>
        /// <returns>Whether every method belongs to a recognized graphics proxy.</returns>
        internal bool IsProxy(nint obj)
        {
            if (!IsValidReadableMemoryAddress(obj, nint.Size))
                return false;

            try
            {
                var vtbl = Marshal.ReadIntPtr(obj);
                if (!IsValidReadableMemoryAddress(vtbl, nint.Size * 3))
                    return false;

                for (var i = 0; i < 3; i++)
                {
                    var method = Marshal.ReadIntPtr(vtbl, i * nint.Size);
                    if (!IsValidExecutableMemoryAddress(method, 1) || !this.IsProxyMethod(method))
                        return false;
                }

                return true;
            }
            catch
            {
                // An unreadable interface or unavailable version metadata cannot establish a match.
                return false;
            }
        }

        private static bool IsProxyModule(ModuleReference module)
        {
            if (module.GetExport("CreateDXGIFactory\0"u8) == 0 ||
                module.GetExport("D2D1CreateDevice\0"u8) == 0 ||
                module.GetExport("D3D10CreateDevice\0"u8) == 0 ||
                module.GetExport("D3D11CreateDevice\0"u8) == 0 ||
                module.GetExport("D3D12CreateDevice\0"u8) == 0 ||
                module.GetExport("glBegin\0"u8) == 0 ||
                module.GetExport("vkCreateDevice\0"u8) == 0 ||
                module.GetFileName() is not { } path)
                return false;

            var description = FileVersionInfo.GetVersionInfo(path).FileDescription;
            return description is not null && (description.Contains("GShade") || description.Contains("ReShade"));
        }

        private bool IsProxyMethod(nint method)
        {
            var module = ModuleReference.FromAddress(method);
            if (module == null)
                return false;

            try
            {
                var handle = module.DangerousGetHandle();
                if (this.modules.TryGetValue(handle, out var retained))
                    return retained.IsProxy;

                var isProxy = IsProxyModule(module);
                this.modules.Add(handle, (module, isProxy));
                module = null; // The table now owns this reference until the peel ends.
                return isProxy;
            }
            finally
            {
                module?.Dispose();
            }
        }
    }
}
