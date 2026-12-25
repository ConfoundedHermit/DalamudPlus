using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Support;

using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Interface.Internal.ReShadeHandling;

/// <summary>Dispatches Boot's process-lifetime ReShade callbacks to one verified game route.</summary>
internal sealed unsafe class ReShadeLateBridge : IDisposable
{
    [ThreadStatic]
    private static bool dispatching;

    private static ReShadeLateBridge? receiver;

    private readonly ReShadeEventAdmission admission;
    private readonly Action draw;

    private ReShadeLateBridge(ReShadeEventAdmission admission, Action draw)
    {
        this.admission = admission;
        this.draw = draw;
    }

    private enum Event
    {
        SwapChainLifecycle,
        RuntimeInitialized,
        RuntimeDestroyed,
        ExecuteCommandList,
        Present,
        ReShadePresent,
    }

    /// <summary>Gets or sets the depth of native game Present calls on this thread.</summary>
    [field: ThreadStatic]
    internal static int PresentDepth { get; set; }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref receiver, null, this) == this)
            this.admission.Invalidate();
    }

    /// <summary>Attaches only after Boot confirms the complete early registration and live proxy methods.</summary>
    /// <param name="module">The verified ReShade module.</param>
    /// <param name="proxy">The game-facing swap chain held by the inspection.</param>
    /// <param name="present">The proxy's Present address.</param>
    /// <param name="resize">The proxy's ResizeBuffers address.</param>
    /// <param name="admission">The game's event and publication state.</param>
    /// <param name="draw">Attempts to consume a reserved publication.</param>
    /// <returns>The attached receiver, or null to continue drawing at game Present.</returns>
    internal static ReShadeLateBridge? TryAttach(nint module, nint proxy, nint present, nint resize, ReShadeEventAdmission admission, Action draw)
    {
        if (module == 0 || proxy == 0 || present == 0 || resize == 0 || present == resize ||
            admission == null || draw == null || Volatile.Read(ref receiver) != null)
            return null;

        try
        {
            nint boot;
            fixed (char* name = "Dalamud.Boot.dll")
                boot = (nint)GetModuleHandleW(name);

            using var library = ModuleReference.FromAddress(boot);
            if (library?.DangerousGetHandle() != boot || !NativeLibrary.TryGetExport(boot, "BootReShadeBindLateV2", out var address))
                return null;

            using var owner = ModuleReference.FromAddress(address);
            if (owner?.DangerousGetHandle() != boot)
                return null;

            // Boot retains both modules and copies these static entry points in event order (6, 8, 9, 10, 72, 74, 75).
            var callbacks = stackalloc nint[]
            {
                (nint)(delegate* unmanaged[Cdecl]<nint, byte, void>)&SwapChainLifecycle,
                (nint)(delegate* unmanaged[Cdecl]<nint, byte, void>)&SwapChainLifecycle,
                (nint)(delegate* unmanaged[Cdecl]<nint, void>)&RuntimeInitialized,
                (nint)(delegate* unmanaged[Cdecl]<nint, void>)&RuntimeDestroyed,
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&ExecuteCommandList,
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, RECT*, RECT*, uint, RECT*, void>)&Present,
                (nint)(delegate* unmanaged[Cdecl]<nint, void>)&ReShadePresent,
            };
            var bind = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint*, int>)address;
            if (bind(module, proxy, present, resize, callbacks) != 1)
                return null;

            var target = new ReShadeLateBridge(admission, draw);
            return Interlocked.CompareExchange(ref receiver, target, null) == null ? target : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SwapChainLifecycle(nint chain, byte resize) => Dispatch(Event.SwapChainLifecycle, chain);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RuntimeInitialized(nint runtime) => Dispatch(Event.RuntimeInitialized, runtime);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RuntimeDestroyed(nint runtime) => Dispatch(Event.RuntimeDestroyed, runtime);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ExecuteCommandList(nint queue, nint list)
    {
        if (list != 0)
            Dispatch(Event.ExecuteCommandList, queue);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Present(nint queue, nint chain, RECT* source, RECT* destination, uint count, RECT* dirty)
        => Dispatch(Event.Present, chain, queue, source == null && destination == null && count == 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ReShadePresent(nint runtime) => Dispatch(Event.ReShadePresent, runtime);

    private static void Dispatch(Event kind, nint instance, nint queue = 0, bool fullCoverage = false)
    {
        var target = Volatile.Read(ref receiver);
        if (target == null || instance == 0)
            return;

        // Lifecycle changes can revoke an outer publication even during a nested Present or draw.
        var nested = dispatching;
        var admission = target.admission;
        try
        {
            if (kind is Event.ExecuteCommandList or Event.Present or Event.ReShadePresent &&
                (nested || PresentDepth != 1 || !admission.CanObserve))
                return;

            dispatching = true;
            switch (kind)
            {
                case Event.SwapChainLifecycle:
                    admission.SwapChainLifecycle(GetNative(instance));
                    break;
                case Event.RuntimeInitialized:
                    admission.RuntimeInitialized(instance, GetCommandQueue(instance), GetNative(instance));
                    break;
                case Event.RuntimeDestroyed:
                    admission.RuntimeDestroyed(instance);
                    break;
                case Event.ExecuteCommandList:
                    admission.ExecuteCommandList(instance);
                    break;
                case Event.Present:
                    admission.Present(queue, instance, GetNative(instance), fullCoverage);
                    break;
                case Event.ReShadePresent:
                    if (admission.RuntimeEvent(instance, GetCommandQueue(instance), GetNative(instance)) &&
                        Volatile.Read(ref receiver) == target)
                        target.draw();
                    break;
            }
        }
        catch (Exception)
        {
            try
            {
                if (kind == Event.ReShadePresent)
                    admission.EndFrame(drawFailed: true);
                else
                    admission.Invalidate();
            }
            catch (Exception)
            {
                // An interrupted invalidation must not propagate through the native dispatcher.
                Interlocked.CompareExchange(ref receiver, null, target);
            }
        }
        finally
        {
            dispatching = nested;
        }
    }

    private static nint GetNative(nint instance)
    {
        var table = *(nint**)instance;
        if (table == null || table[0] == 0)
            return 0;

        return (nint)((delegate* unmanaged[MemberFunction]<nint, ulong>)table[0])(instance);
    }

    private static nint GetCommandQueue(nint runtime)
    {
        // effect_runtime adds get_command_queue after the eight inherited swapchain methods.
        var table = *(nint**)runtime;
        if (table == null || table[8] == 0)
            return 0;

        return ((delegate* unmanaged[MemberFunction]<nint, nint>)table[8])(runtime);
    }
}
