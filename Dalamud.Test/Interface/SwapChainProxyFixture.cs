using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Dalamud.Interface.Internal.Unwrapper;

namespace Dalamud.Test.Interface;

/// <summary>Models ReShade's two identifying QueryInterface responses, forwarding to a real or controlled chain.</summary>
internal sealed class SwapChainProxyFixture : IDisposable
{
    internal const int Module = 1;
    private readonly nint table = Marshal.AllocHGlobal(18 * nint.Size);
    private readonly List<Delegate> callbacks = [];
    private readonly HashSet<nint> methods = [];

    internal SwapChainProxyFixture(nint inner)
    {
        this.Inner = inner;
        Marshal.WriteIntPtr(this.Address, this.table);
        this.SetCallback(0, new QueryInterface(this.Query));
        this.SetCallback(1, new Reference(_ => (uint)++this.ReferenceCount));
        this.SetCallback(2, new Reference(_ => (uint)--this.ReferenceCount));
        for (var i = 3; i < 18; ++i)
            this.SetSlot(i, this.GetSlot(1));
        this.SetCallback(8, new Present((_, _, _) => 0));
        this.SetCallback(13, new Resize((_, _, _, _, _, _) => 0));
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterface(nint self, nint iid, out nint value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint Reference(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Present(nint self, uint interval, uint flags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Resize(nint self, uint count, uint width, uint height, uint format, uint flags);

    internal nint Address { get; } = Marshal.AllocHGlobal(nint.Size);

    internal nint Inner { get; set; }

    internal int InnerStatus { get; set; }

    internal int ReferenceCount { get; private set; } = 1;

    internal int Queries { get; private set; }

    public void Dispose()
    {
        Marshal.FreeHGlobal(this.Address);
        Marshal.FreeHGlobal(this.table);
        GC.KeepAlive(this.callbacks);
    }

    internal nint GetSlot(int slot) => Marshal.ReadIntPtr(this.table, slot * nint.Size);

    internal void SetSlot(int slot, nint address)
    {
        Marshal.WriteIntPtr(this.table, slot * nint.Size, address);
        this.methods.Add(address);
    }

    internal SwapChainInspection Inspect() =>
        SwapChainInspection.Inspect(this.Address, Module, this.Resolve);

    internal (nint Module, string? Path) Resolve(nint chain, nint address) =>
        chain == this.Address && this.methods.Contains(address) ? (Module, @"C:\Game\dxgi.dll") : default;

    private void SetCallback(int slot, Delegate callback)
    {
        this.callbacks.Add(callback);
        this.SetSlot(slot, Marshal.GetFunctionPointerForDelegate(callback));
    }

    private int Query(nint self, nint iid, out nint value)
    {
        this.Queries++;
        var guid = Marshal.PtrToStructure<Guid>(iid);
        if (guid == new Guid("1F445F9F-9887-4C4C-9055-4E3BADAFCCA8"))
        {
            this.ReferenceCount++;
            value = this.Address;
            return 0;
        }

        if (guid == new Guid("7F2C9A11-3B4E-4D6A-812F-5E9CD37A1B42"))
        {
            value = this.Inner;
            if (value != 0)
                Marshal.AddRef(value);
            return this.InnerStatus;
        }

        value = 0;
        return unchecked((int)0x80004002);
    }
}
