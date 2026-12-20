using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading;

using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal.ReShadeHandling;

/// <summary>Registers immutable native callbacks and dispatches to a single managed receiver.</summary>
internal sealed unsafe partial class ReShadeAddonInterface
{
    /// <summary>Excludes all ReShade registry readers and callback dispatch during first registration.</summary>
    /// <remarks>Pausing the game thread cannot exclude GUI, worker and other device threads.</remarks>
    internal interface IRegistrationWindow
    {
        /// <summary>Acquires exclusive access after module initialization without waiting for a runtime.</summary>
        /// <param name="module">The retained ReShade module.</param>
        /// <param name="apiVersion">The SDK API verified against the loaded binary.</param>
        /// <returns>A lease covering the whole operation, or null when exclusion cannot be proved.</returns>
        IDisposable? TryEnter(nint module, uint apiVersion);
    }

    /// <summary>Owns both modules for the lifetime of the native callback vector.</summary>
    internal interface IRegistrationApi : IDisposable
    {
        /// <summary>Gets the module containing every native callback.</summary>
        nint AddonModule { get; }

        /// <summary>Checks Boot's completed registration without calling into ReShade.</summary>
        /// <param name="module">The verified module.</param>
        /// <param name="apiVersion">The verified SDK version.</param>
        /// <param name="mode">The session's add-on selection.</param>
        /// <returns>Ready for a match, otherwise the known reason for refusing attachment.</returns>
        RouteReason CheckRegistration(nint module, uint apiVersion, ReShadeHandlingMode mode);

        /// <summary>Binds a managed thunk to the native wrapper and verifies its owner.</summary>
        /// <param name="id">The selected event.</param>
        /// <param name="callback">The rooted managed callback.</param>
        /// <returns>The module-owned entry point, or zero on failure.</returns>
        nint Bind(AddonEvent id, nint callback);

        /// <summary>Registers the native module.</summary>
        /// <param name="addon">The callback owner.</param>
        /// <param name="apiVersion">The verified SDK version.</param>
        /// <returns>Whether ReShade accepted the registration.</returns>
        bool RegisterAddon(nint addon, uint apiVersion);

        /// <summary>Registers a module-owned callback with explicit attribution.</summary>
        /// <param name="addon">The callback owner.</param>
        /// <param name="id">The selected event.</param>
        /// <param name="callback">The module-owned entry point.</param>
        void RegisterEvent(nint addon, AddonEvent id, nint callback);
    }

    /// <summary>One process registration. Each test dispatcher owns a separate instance.</summary>
    internal sealed class NativeRegistration
    {
        [ThreadStatic]
        private static bool dispatching;

        private readonly Lock syncRoot = new();
        private readonly List<Delegate> roots = new(7);

        private ReShadeAddonInterface? target;
        private IRegistrationApi? api;
        private nint module;
        private uint apiVersion;
        private ReShadeHandlingMode mode;
        private bool complete;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void NativeSwapChain(ApiObject* chain, byte resize);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void NativeRuntime(EffectRuntime* runtime);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void NativeExecute(ApiObject* queue, ApiObject* list);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void NativePresent(ApiObject* queue, ApiObject* chain, RECT* source, RECT* dest, uint count, RECT* dirty);

        /// <summary>Adopts Boot's callbacks after startup. Never writes to the live ReShade registry.</summary>
        /// <param name="module">The retained module identified at startup.</param>
        /// <param name="apiVersion">The API level verified for this binary.</param>
        /// <param name="mode">The session's add-on selection.</param>
        /// <param name="open">Opens and retains verified native exports.</param>
        /// <returns>Whether all callbacks were bound to a matching native registration.</returns>
        internal bool TryAdopt(nint module, uint apiVersion, ReShadeHandlingMode mode, Func<IRegistrationApi?> open)
            => this.Adopt(module, apiVersion, mode, open) == RouteReason.Ready;

        /// <summary>Retries managed discovery at route setup if Boot's registration was missed at startup.</summary>
        /// <param name="module">The verified proxy.</param>
        /// <param name="apiVersion">The API level verified for this binary.</param>
        /// <param name="mode">The session's add-on selection.</param>
        /// <param name="open">Opens the verified exports without modifying the ReShade dispatcher.</param>
        /// <param name="addon">The attached receiver, or null if unavailable.</param>
        /// <param name="reason">The result of matching and attaching the receiver.</param>
        /// <returns>Whether the receiver was attached.</returns>
        internal bool TryAttachVerified(
            nint module, uint apiVersion, ReShadeHandlingMode mode, Func<IRegistrationApi?> open,
            [NotNullWhen(true)] out ReShadeAddonInterface? addon, out RouteReason reason)
        {
            reason = RouteReason.Ready;
            if (this.TryAttach(module, apiVersion, mode, out addon))
                return true;

            reason = this.Adopt(module, apiVersion, mode, open);
            if (reason != RouteReason.Ready)
                return false;
            if (this.TryAttach(module, apiVersion, mode, out addon))
                return true;

            reason = RouteReason.NoRegistration;
            return false;
        }

        /// <summary>Attempts registration once under verified module-wide exclusion.</summary>
        /// <param name="module">The retained module identified at startup.</param>
        /// <param name="apiVersion">The API level verified for this binary.</param>
        /// <param name="mode">The session's add-on selection.</param>
        /// <param name="window">The source of exclusive startup access.</param>
        /// <param name="open">Opens and retains verified native exports.</param>
        /// <returns>Whether every registration call completed.</returns>
        internal bool TryRegister(
            nint module,
            uint apiVersion,
            ReShadeHandlingMode mode,
            IRegistrationWindow? window,
            Func<IRegistrationApi?> open)
        {
            if (module == 0 || apiVersion is not (18 or 20 or 21) || window is null ||
                mode is not (ReShadeHandlingMode.Default or ReShadeHandlingMode.ReShadeAddonPresent or ReShadeHandlingMode.ReShadeAddonReShadeOverlay))
                return false;

            lock (this.syncRoot)
            {
                if (this.api is not null)
                    return false;

                try
                {
                    using (var lease = window.TryEnter(module, apiVersion))
                    {
                        if (lease is null)
                            return false;

                        // Publish the roots before exposing the first pointer, including to Dalamud.Boot.
                        // Partial registration is inert and permanently unavailable for retry.
                        this.api = open();
                        if (this.api is null || this.api.AddonModule == 0)
                            return false;

                        this.module = module;
                        this.apiVersion = apiVersion;
                        this.mode = mode;
                        var callbacks = this.BindCallbacks(this.api);
                        var owner = this.api.AddonModule;
                        if (!this.api.RegisterAddon(owner, this.apiVersion))
                            return false;

                        // Registration returns void. The receiver still has to observe capability and delivery.
                        foreach (var (id, entry) in callbacks)
                            this.api.RegisterEvent(owner, id, entry);
                    }

                    this.complete = true;
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>Matches the complete registration and attaches a single receiver.</summary>
        /// <param name="module">The selected module.</param>
        /// <param name="apiVersion">The verified SDK API level.</param>
        /// <param name="mode">The selected handling mode.</param>
        /// <param name="addon">The receiver, if attached.</param>
        /// <returns>Whether the attachment succeeded.</returns>
        internal bool TryAttach(
            nint module,
            uint apiVersion,
            ReShadeHandlingMode mode,
            [NotNullWhen(true)] out ReShadeAddonInterface? addon)
        {
            lock (this.syncRoot)
            {
                addon = null;
                if (!this.complete || this.module != module || this.apiVersion != apiVersion || this.mode != mode || this.target is not null)
                    return false;

                addon = new(this);
                Volatile.Write(ref this.target, addon);
                return true;
            }
        }

        /// <summary>Detaches a drained receiver without disturbing any subsequent attachment.</summary>
        /// <param name="addon">The receiver being disposed.</param>
        internal void Detach(ReShadeAddonInterface addon)
            => Interlocked.CompareExchange(ref this.target, null, addon);

        private RouteReason Adopt(nint module, uint apiVersion, ReShadeHandlingMode mode, Func<IRegistrationApi?> open)
        {
            lock (this.syncRoot)
            {
                if (this.api is not null)
                    return RouteReason.NoRegistration;

                IRegistrationApi? binding = null;
                try
                {
                    binding = open();
                    if (binding is null)
                        return RouteReason.NoRegistration;
                    var status = binding.CheckRegistration(module, apiVersion, mode);
                    if (status != RouteReason.Ready)
                        return status;

                    // A partially bound bridge stays rooted and can never acquire a receiver.
                    this.api = binding;
                    this.module = module;
                    this.apiVersion = apiVersion;
                    this.mode = mode;
                    this.BindCallbacks(binding);
                    this.complete = true;
                    return RouteReason.Ready;
                }
                catch (Exception)
                {
                    return RouteReason.NoRegistration;
                }
                finally
                {
                    if (this.api is null)
                        binding?.Dispose();
                }
            }
        }

        private List<(AddonEvent Id, nint Entry)> BindCallbacks(IRegistrationApi binding)
        {
            var callbacks = new List<(AddonEvent Id, nint Entry)>(7);
            Bind(AddonEvent.InitSwapChain, new NativeSwapChain((chain, resize) => this.Dispatch(AddonEvent.InitSwapChain, chain, resize: resize)));
            Bind(AddonEvent.DestroySwapChain, new NativeSwapChain((chain, resize) => this.Dispatch(AddonEvent.DestroySwapChain, chain, resize: resize)));
            Bind(AddonEvent.InitEffectRuntime, new NativeRuntime(runtime => this.Dispatch(AddonEvent.InitEffectRuntime, runtime)));
            Bind(AddonEvent.DestroyEffectRuntime, new NativeRuntime(runtime => this.Dispatch(AddonEvent.DestroyEffectRuntime, runtime)));
            Bind(AddonEvent.ExecuteCommandList, new NativeExecute((queue, list) => this.Dispatch(AddonEvent.ExecuteCommandList, queue, list)));
            Bind(AddonEvent.Present, new NativePresent((queue, chain, source, dest, count, dirty) =>
                this.Dispatch(AddonEvent.Present, queue, chain, source, dest, count, dirty)));

            // An Overlay listener alone keeps GUI processing active, even after managed detachment.
            if (this.mode == ReShadeHandlingMode.ReShadeAddonReShadeOverlay)
                Bind(AddonEvent.ReShadeOverlay, new NativeRuntime(runtime => this.Dispatch(AddonEvent.ReShadeOverlay, runtime)));
            else if (this.mode == ReShadeHandlingMode.Default)
                Bind(AddonEvent.ReShadePresent, new NativeRuntime(runtime => this.Dispatch(AddonEvent.ReShadePresent, runtime)));

            return callbacks;

            void Bind(AddonEvent id, Delegate callback)
            {
                this.roots.Add(callback);
                var entry = binding.Bind(id, Marshal.GetFunctionPointerForDelegate(callback));
                if (entry == 0)
                    throw new InvalidOperationException("ReShade callback owner unavailable.");

                callbacks.Add((id, entry));
            }
        }

        private void Dispatch(
            AddonEvent id,
            void* first,
            ApiObject* second = null,
            RECT* source = null,
            RECT* dest = null,
            uint count = 0,
            RECT* dirty = null,
            byte resize = 0)
        {
            var receiver = Volatile.Read(ref this.target);
            if (receiver is null || first is null)
                return;

            // ReShade may be unable to resolve a callback address during recursion suppression.
            // Lifecycle notifications still need to invalidate an outer call.
            var nested = dispatching;
            if (nested && id is AddonEvent.ExecuteCommandList or AddonEvent.Present or AddonEvent.ReShadePresent or AddonEvent.ReShadeOverlay)
                return;

            using var admission = receiver.lifetime.Enter();
            if (!admission.CanUseBackend)
                return;

            dispatching = true;
            try
            {
                switch (id)
                {
                    case AddonEvent.InitSwapChain:
                        receiver.InitSwapChain?.Invoke(ref *(ApiObject*)first, resize != 0);
                        break;
                    case AddonEvent.DestroySwapChain:
                        receiver.DestroySwapChain?.Invoke(ref *(ApiObject*)first, resize != 0);
                        break;
                    case AddonEvent.InitEffectRuntime:
                        receiver.InitEffectRuntime?.Invoke(ref *(EffectRuntime*)first);
                        break;
                    case AddonEvent.DestroyEffectRuntime:
                        receiver.DestroyEffectRuntime?.Invoke(ref *(EffectRuntime*)first);
                        break;
                    case AddonEvent.ExecuteCommandList when second is not null:
                        receiver.ExecuteCommandList?.Invoke(ref *(ApiObject*)first, ref *second);
                        break;
                    case AddonEvent.Present when second is not null && count <= int.MaxValue && (count == 0 || dirty is not null):
                        receiver.Present?.Invoke(
                            ref *(ApiObject*)first,
                            ref *second,
                            source is null ? default : new(source, 1),
                            dest is null ? default : new(dest, 1),
                            new(dirty, (int)count));
                        break;
                    case AddonEvent.ReShadePresent:
                        receiver.ReShadePresent?.Invoke(ref *(EffectRuntime*)first);
                        break;
                    case AddonEvent.ReShadeOverlay:
                        receiver.ReShadeOverlay?.Invoke(ref *(EffectRuntime*)first);
                        break;
                }
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref receiver.callbackError, ex, null);
            }
            finally
            {
                dispatching = nested;
            }
        }
    }
}
