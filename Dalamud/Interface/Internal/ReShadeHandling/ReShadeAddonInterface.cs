using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal.ReShadeHandling;

/// <summary>Managed receiver for Dalamud's process-lifetime ReShade add-on registration.</summary>
internal sealed unsafe partial class ReShadeAddonInterface : IDisposable
{
    // ReShade does not synchronize callback-vector mutation with dispatch. Keep native callbacks rooted
    // until process exit. Only a matching managed receiver may be replaced after startup.
    private static readonly NativeRegistration ProcessRegistration = new();

    private readonly NativeRegistration registration;
    private readonly InterfaceCallbackLifetime lifetime = new();
    private Exception? callbackError;

    private ReShadeAddonInterface(NativeRegistration registration) => this.registration = registration;

    /// <summary>Receives a presentation on a ReShade command queue.</summary>
    /// <param name="commandQueue">The presenting command queue.</param>
    /// <param name="swapChain">The presenting swap chain.</param>
    /// <param name="sourceRect">Optional source rectangle.</param>
    /// <param name="destRect">Optional destination rectangle.</param>
    /// <param name="dirtyRects">The dirty rectangles supplied to Present1.</param>
    public delegate void PresentDelegate(
        ref ApiObject commandQueue,
        ref ApiObject swapChain,
        ReadOnlySpan<RECT> sourceRect,
        ReadOnlySpan<RECT> destRect,
        ReadOnlySpan<RECT> dirtyRects);

    /// <summary>Receives a command list submission or flush.</summary>
    /// <param name="queue">The command queue.</param>
    /// <param name="commandList">The submitted command list.</param>
    public delegate void ExecuteCommandListDelegate(ref ApiObject queue, ref ApiObject commandList);

    /// <summary>Receives an effect runtime callback.</summary>
    /// <param name="runtime">The effect runtime.</param>
    public delegate void RuntimeDelegate(ref EffectRuntime runtime);

    /// <summary>Receives a swap chain lifecycle callback.</summary>
    /// <param name="swapChain">The ReShade swap chain.</param>
    /// <param name="resize">Whether ReShade reported this as part of resizing.</param>
    public delegate void SwapChainDelegate(ref ApiObject swapChain, bool resize);

    /// <summary>Called when ReShade creates or reinitializes a swap chain.</summary>
    public event SwapChainDelegate? InitSwapChain;

    /// <summary>Called when ReShade destroys or resets a swap chain.</summary>
    public event SwapChainDelegate? DestroySwapChain;

    /// <summary>Called after effect runtime initialization.</summary>
    public event RuntimeDelegate? InitEffectRuntime;

    /// <summary>Called on effect runtime reset or destruction.</summary>
    public event RuntimeDelegate? DestroyEffectRuntime;

    /// <summary>Called before a submission or flush on builds supporting this external listener.</summary>
    public event ExecuteCommandListDelegate? ExecuteCommandList;

    /// <summary>Called before ReShade applies effects.</summary>
    public event PresentDelegate? Present;

    /// <summary>Called after ReShade's final copy and state restoration.</summary>
    public event RuntimeDelegate? ReShadePresent;

    /// <summary>Called during ReShade GUI construction.</summary>
    public event RuntimeDelegate? ReShadeOverlay;

    /// <summary>Gets the first unhandled receiver exception captured at the native boundary.</summary>
    public Exception? CallbackError => Volatile.Read(ref this.callbackError);

    /// <summary>Binds managed callbacks to a complete native registration without changing ReShade.</summary>
    /// <param name="module">The unique, retained ReShade module.</param>
    /// <param name="mode">The frozen startup selection.</param>
    /// <returns>Whether the native registration matches and all callbacks are bound.</returns>
    public static bool TryAdoptAtStartup(ReShadeModule module, ReShadeHandlingMode mode)
        => module.Candidates == 1 && module.Build is { Full: true } build &&
           ProcessRegistration.TryAdopt(
               module.Handle,
               build.Api,
               mode,
               () => RegistrationApi.TryOpen(module.Handle, module.RegisterAddon, module.RegisterEventForAddon));

    /// <summary>Attempts first registration during the controlled startup window only.</summary>
    /// <param name="module">The unique, retained ReShade module.</param>
    /// <param name="mode">The frozen startup selection.</param>
    /// <param name="window">Source of verified exclusion, or null if unavailable.</param>
    /// <returns>Whether registration completed. Delivery and capability require separate observation.</returns>
    public static bool TryRegisterAtStartup(ReShadeModule module, ReShadeHandlingMode mode, IRegistrationWindow? window)
        => module.Candidates == 1 && module.Build is { Full: true } build &&
           ProcessRegistration.TryRegister(
               module.Handle,
               build.Api,
               mode,
               window,
               () => RegistrationApi.TryOpen(module.Handle, module.RegisterAddon, module.RegisterEventForAddon));

    /// <summary>Attaches after live proxy verification, including when early managed discovery failed.</summary>
    /// <param name="module">The unique, verified proxy.</param>
    /// <param name="mode">The session's ReShade selection.</param>
    /// <param name="addon">The attached receiver, or null on failure.</param>
    /// <param name="reason">The result of matching and attaching the receiver.</param>
    /// <returns>Whether the receiver was attached to a complete registration.</returns>
    public static bool TryAttachVerified(
        ReShadeModule module, ReShadeHandlingMode mode,
        [NotNullWhen(true)] out ReShadeAddonInterface? addon, out RouteReason reason)
    {
        addon = null;
        reason = RouteReason.NoRegistration;
        return module.Candidates == 1 && module.Build is { Full: true } build &&
               ProcessRegistration.TryAttachVerified(
                   module.Handle, build.Api, mode,
                   () => RegistrationApi.TryOpen(module.Handle, module.RegisterAddon, module.RegisterEventForAddon),
                   out addon, out reason);
    }

    /// <summary>Attaches a managed receiver without modifying ReShade's registry or callback vectors.</summary>
    /// <param name="module">The verified wrapper's retained module.</param>
    /// <param name="apiVersion">The verified SDK API level.</param>
    /// <param name="mode">The session's ReShade selection.</param>
    /// <param name="addon">The attached receiver, or null on failure.</param>
    /// <returns>Whether the registration is complete, compatible and available.</returns>
    public static bool TryAttach(
        nint module,
        uint apiVersion,
        ReShadeHandlingMode mode,
        [NotNullWhen(true)] out ReShadeAddonInterface? addon)
        => ProcessRegistration.TryAttach(module, apiVersion, mode, out addon);

    /// <inheritdoc/>
    /// <remarks>Drain off the framework thread, outside graphics locks and callbacks.</remarks>
    public void Dispose()
    {
        this.lifetime.Stop();
        this.lifetime.WaitForDrain();
        this.registration.Detach(this);
        this.InitSwapChain = null;
        this.DestroySwapChain = null;
        this.InitEffectRuntime = null;
        this.DestroyEffectRuntime = null;
        this.ExecuteCommandList = null;
        this.Present = null;
        this.ReShadePresent = null;
        this.ReShadeOverlay = null;
    }

    /// <summary>Borrowed ReShade API object. Its native identity is opaque.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ApiObject
    {
        /// <summary>The vtable.</summary>
        public VTable* Vtbl;

        /// <summary>Gets the address of the borrowed object.</summary>
        /// <returns>Address valid only during the callback.</returns>
        public ApiObject* AsPointer() => (ApiObject*)Unsafe.AsPointer(ref this);

        /// <summary>Gets the native identity without following the returned pointer.</summary>
        /// <returns>The borrowed native identity or zero for a missing method.</returns>
        public nint GetNative()
            => this.Vtbl is null || this.Vtbl->GetNative is null ? 0 : (nint)this.Vtbl->GetNative(this.AsPointer());

        /// <summary>The first slot of api_object.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct VTable
        {
            /// <inheritdoc cref="ApiObject.GetNative"/>
            public delegate* unmanaged[MemberFunction]<ApiObject*, ulong> GetNative;
        }
    }

    /// <summary>Borrowed effect runtime. Only runtime events supply this interface.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EffectRuntime
    {
        /// <summary>The vtable.</summary>
        public VTable* Vtbl;

        /// <summary>Gets the address of the borrowed runtime.</summary>
        /// <returns>Address valid only during the callback.</returns>
        public EffectRuntime* AsPointer() => (EffectRuntime*)Unsafe.AsPointer(ref this);

        /// <summary>Gets the runtime's underlying swap chain identity.</summary>
        /// <returns>The borrowed identity or zero for a missing method.</returns>
        public nint GetNative()
            => this.Vtbl is null || this.Vtbl->GetNative is null ? 0 : (nint)this.Vtbl->GetNative(this.AsPointer());

        /// <summary>Gets the runtime's graphics command queue for comparison with event 74.</summary>
        /// <returns>The borrowed API queue identity or zero for a missing method.</returns>
        public nint GetCommandQueue()
            => this.Vtbl is null || this.Vtbl->GetCommandQueue is null ? 0 : (nint)this.Vtbl->GetCommandQueue(this.AsPointer());

        /// <summary>Windows x64 effect_runtime slots shared by SDK APIs 18, 20 and 21.</summary>
        [StructLayout(LayoutKind.Explicit)]
        public struct VTable
        {
            /// <inheritdoc cref="EffectRuntime.GetNative"/>
            [FieldOffset(0)]
            public delegate* unmanaged[MemberFunction]<EffectRuntime*, ulong> GetNative;

            /// <inheritdoc cref="EffectRuntime.GetCommandQueue"/>
            // api_object has 3 methods, device_object adds 1, then the window and 3 back-buffer queries.
            [FieldOffset(8 * sizeof(ulong))]
            public delegate* unmanaged[MemberFunction]<EffectRuntime*, ApiObject*> GetCommandQueue;
        }
    }
}
