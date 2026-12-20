using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Hooking;
using Dalamud.Hooking.Internal;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Support;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal;

/// <summary>Manages optional display hooks separately from the game presentation lifecycle.</summary>
internal unsafe partial class InterfaceManager
{
    /// <summary>
    /// Owns one optional display route, including its native continuations. A failed or superseded
    /// installation can drain independently of the game hooks and any later display route.
    /// </summary>
    internal sealed class DisplayHooks
    {
        // A failed native detach leaves live callers. Keep only the forwarding installation
        // and its method owner for the process lifetime, independent of HookManager shutdown.
        private static readonly ConcurrentBag<DisplayHooks> Undetached = new();

        private readonly InterfaceCallbackLifetime callbackLifetime = new();
        private readonly Lock lifecycle = new();
        private InterfaceManager? manager;
        private ModuleReference? methodOwner;
        private ComPtr<IDXGISwapChain> gameReference;
        private ComPtr<IDXGISwapChain> displayReference;
        private ObjectVTableHook<IDXGISwapChain4.Vtbl<IDXGISwapChain4>>? dxgiSwapChainHook;
        private Hook<ReShadeDxgiSwapChainPresentDelegate>? reShadeDxgiSwapChainPresentHook;
        private Hook<DxgiSwapChainPresentDelegate>? dxgiSwapChainPresentHook;
        private Hook<ResizeBuffersDelegate>? dxgiSwapChainResizeBuffersHook;
        private ReShadeDxgiSwapChainPresentDelegate? reShadeDxgiSwapChainPresentFallback;
        private DxgiSwapChainPresentDelegate? dxgiSwapChainPresentFallback;
        private ResizeBuffersDelegate? dxgiSwapChainResizeBuffersFallback;
        private volatile bool ready;
        private Task? cleanup;

        private DisplayHooks(InterfaceManager manager, nint gameChain, nint displayChain)
        {
            this.manager = manager;
            this.GameChain = gameChain;
            this.DisplayChain = displayChain;
        }

        /// <summary>Gets the outer game interface used to verify that the route is still current.</summary>
        internal nint GameChain { get; }

        /// <summary>Gets the exact interface whose calls may be admitted through these hooks.</summary>
        internal nint DisplayChain { get; }

        /// <summary>Gets a value indicating whether both native hooks and the managed route are active.</summary>
        internal bool IsReady => this.ready;

        /// <summary>Gets or sets a value indicating whether this installation must verify the game's buffer.</summary>
        internal bool NeedsBufferValidation
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        }

        /// <summary>Installs a pair of forward-only hooks on a verified ReShade-to-system chain.</summary>
        /// <param name="manager">Owner of the managed presentation and resize callbacks.</param>
        /// <param name="inspection">Current, retained chain evidence.</param>
        /// <param name="mode">Selected display interception mechanism.</param>
        /// <param name="unwrap">Whether to intercept the system interface behind the proxy.</param>
        /// <param name="verifiedLegacyAddress">Unique, ABI-verified legacy handler, or zero for ordinary Present.</param>
        /// <param name="hooks">The complete installation, pending activation.</param>
        /// <param name="rollback">Join this cleanup on shutdown before releasing the module.</param>
        /// <returns>Whether both hooks are installed.</returns>
        internal static bool TryInstall(
            InterfaceManager manager,
            SwapChainInspection inspection,
            SwapChainHelper.HookMode mode,
            bool unwrap,
            nint verifiedLegacyAddress,
            [NotNullWhen(true)] out DisplayHooks? hooks,
            out Task rollback)
        {
            hooks = null;
            rollback = Task.CompletedTask;
            if (!inspection.DisplayMethodsVerified ||
                mode is not (SwapChainHelper.HookMode.ByteCode or SwapChainHelper.HookMode.VTable) ||
                (verifiedLegacyAddress != 0 && (unwrap || mode != SwapChainHelper.HookMode.ByteCode)))
                return false;

            var chain = unwrap ? inspection.Terminal : inspection.GameChain;
            var methods = unwrap ? inspection.TerminalMethods : inspection.GameMethods;
            if (chain == null || inspection.GameChain == null ||
                verifiedLegacyAddress == methods.Present || verifiedLegacyAddress == methods.ResizeBuffers)
                return false;

            var attempt = new DisplayHooks(manager, (nint)inspection.GameChain, (nint)chain);
            try
            {
                attempt.gameReference = new(inspection.GameChain);
                if (unwrap)
                    attempt.displayReference = new(chain);

                using var setup = HookManager.HookEnableSyncRoot.EnterScope();
                if (manager.getGameTarget().Chain != attempt.GameChain ||
                    !inspection.GameMethods.StillMatches(inspection.GameChain) ||
                    !inspection.TerminalMethods.StillMatches(inspection.Terminal) ||
                    (verifiedLegacyAddress != 0 && !inspection.IsDirectReShadeMethod(verifiedLegacyAddress)))
                    throw new InvalidOperationException("The display target or its method owner changed during setup.");

                if (mode == SwapChainHelper.HookMode.VTable)
                {
                    if (!methods.CanReplaceVTable(chain))
                        throw new InvalidOperationException("The full swap-chain vtable cannot be verified.");

                    attempt.dxgiSwapChainHook = new(chain);
                }

                var presentAddress = verifiedLegacyAddress != 0 ? verifiedLegacyAddress : methods.Present;
                var presentCode = *(ulong*)presentAddress;
                attempt.CreateHooks(methods.Present, methods.ResizeBuffers, verifiedLegacyAddress);
                if (!inspection.GameMethods.StillMatches(inspection.GameChain) ||
                    !inspection.TerminalMethods.StillMatches(inspection.Terminal))
                    throw new InvalidOperationException("The display chain changed before hook enablement.");

                // Installing an inline resize hook can take time. Recheck the live chain and the
                // second entry before touching Present. Until activation all calls only forward.
                attempt.dxgiSwapChainResizeBuffersHook!.Enable();
                if (manager.getGameTarget().Chain != attempt.GameChain ||
                    (nint)chain->lpVtbl[8] != methods.Present || *(ulong*)presentAddress != presentCode)
                    throw new InvalidOperationException("The display target changed while enabling the resize hook.");

                attempt.dxgiSwapChainPresentHook?.Enable();
                attempt.reShadeDxgiSwapChainPresentHook?.Enable();
                attempt.dxgiSwapChainHook?.Enable();
                hooks = attempt;
                return true;
            }
            catch (Exception ex)
            {
                rollback = attempt.Stop();
                Log.Warning(ex, "Could not install optional display hooks");
                return false;
            }
        }

        /// <summary>Admits callbacks only after the manager has published the complete route.</summary>
        internal void Activate()
        {
            using var guard = this.lifecycle.EnterScope();
            if (this.cleanup != null || this.manager?.getGameTarget().Chain != this.GameChain ||
                (this.dxgiSwapChainHook is { } table && (*(nint*)this.DisplayChain != table.OverridenVTableAddress || !table.EntriesMatch)))
                throw new InvalidOperationException("The display hook installation is no longer current.");

            this.ready = true;
        }

        /// <summary>Checks the game's opaque texture identity while the display chain remains retained.</summary>
        /// <param name="texture">The game's candidate texture after a standalone display resize.</param>
        /// <returns>Whether the selected display interface still exposes this texture as buffer zero.</returns>
        internal bool MatchesBuffer(nint texture)
        {
            using var callback = this.callbackLifetime.Enter();
            if (!callback.CanUseBackend || !this.ready || texture == 0 || this.DisplayChain == 0)
                return false;

            using var actual = default(ComPtr<ID3D11Texture2D>);
            var id = IID.IID_ID3D11Texture2D;
            return ((IDXGISwapChain*)this.DisplayChain)->GetBuffer(0, &id, (void**)actual.GetAddressOf()) == S.S_OK &&
                   (nint)actual.Get() == texture && this.ready;
        }

        /// <summary>Revokes admission and disables hooks without waiting for a callback on this thread.</summary>
        /// <returns>Completion of callback drain and cleanup. A hook that cannot be disabled retains
        /// its trampoline and method owner for forwarding.</returns>
        internal Task Stop()
        {
            using var guard = this.lifecycle.EnterScope();
            if (this.cleanup != null)
                return this.cleanup;

            this.ready = false;
            this.callbackLifetime.Stop();
            this.dxgiSwapChainHook?.Disable();
            if (this.dxgiSwapChainHook is not { WasDisplaced: true })
            {
                Disable(this.dxgiSwapChainPresentHook);
                Disable(this.reShadeDxgiSwapChainPresentHook);
                Disable(this.dxgiSwapChainResizeBuffersHook);
            }

            return this.cleanup = Task.Run(this.FinishStop);
        }

        private static void Disable<T>(Hook<T>? hook) where T : Delegate
        {
            try
            {
                hook?.Disable();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not disable an optional display hook");
            }
        }

        private static bool CanRelease<T>(Hook<T>? hook, ref T? fallback) where T : Delegate
        {
            if (hook is not { IsEnabled: true })
                return true;

            // Retry once on the cleanup worker. If the entry still points at us, calling its
            // address would recurse. Publish the retained trampoline before draining callbacks.
            Disable(hook);
            if (!hook.IsEnabled)
                return true;

            fallback = hook.Original;
            Log.Error("Display hook at {Address:X} remains enabled after retry. Retaining its native continuation", hook.Address);
            return false;
        }

        private void CreateHooks(nint present, nint resize, nint legacy)
        {
            // Inspection verified that both entries (including a legacy handler) share one module.
            this.methodOwner = ModuleReference.FromAddress(resize)
                               ?? throw new InvalidOperationException("Could not retain the display method owner.");
            if (this.dxgiSwapChainHook is { } table)
            {
                if (table.GetOriginalMethodAddress(nameof(IDXGISwapChain.Present)) != present ||
                    table.GetOriginalMethodAddress(nameof(IDXGISwapChain.ResizeBuffers)) != resize)
                    throw new InvalidOperationException("The selected swap-chain vtable changed.");

                this.dxgiSwapChainResizeBuffersHook = table.CreateHook<ResizeBuffersDelegate>(
                    nameof(IDXGISwapChain.ResizeBuffers), this.AsHookDxgiSwapChainResizeBuffersDetour);
                this.dxgiSwapChainPresentHook = table.CreateHook<DxgiSwapChainPresentDelegate>(
                    nameof(IDXGISwapChain.Present), this.DxgiSwapChainPresentDetour);
                this.dxgiSwapChainResizeBuffersFallback = this.dxgiSwapChainResizeBuffersHook.Original;
                this.dxgiSwapChainPresentFallback = this.dxgiSwapChainPresentHook.Original;
                return;
            }

            // SafetyHook starts disabled and uses the verified address directly. Do not follow a jump
            // into a different module or briefly activate a detour before its continuation is available.
            this.dxgiSwapChainResizeBuffersHook = CreateDisabled<ResizeBuffersDelegate>(resize, this.AsHookDxgiSwapChainResizeBuffersDetour);
            this.dxgiSwapChainResizeBuffersFallback = Marshal.GetDelegateForFunctionPointer<ResizeBuffersDelegate>(resize);
            if (legacy != 0)
            {
                this.reShadeDxgiSwapChainPresentHook = CreateDisabled<ReShadeDxgiSwapChainPresentDelegate>(legacy, this.ReShadeDxgiSwapChainOnPresentDetour);
                this.reShadeDxgiSwapChainPresentFallback = Marshal.GetDelegateForFunctionPointer<ReShadeDxgiSwapChainPresentDelegate>(legacy);
            }
            else
            {
                this.dxgiSwapChainPresentHook = CreateDisabled<DxgiSwapChainPresentDelegate>(present, this.DxgiSwapChainPresentDetour);
                this.dxgiSwapChainPresentFallback = Marshal.GetDelegateForFunctionPointer<DxgiSwapChainPresentDelegate>(present);
            }

            static Hook<T> CreateDisabled<T>(nint target, T detour) where T : Delegate =>
                new SafetyHookHook<T>(target, detour, typeof(InterfaceManager).Assembly, registerUnhooker: false);
        }

        private void FinishStop()
        {
            // The later owner may still restore our pinned table or call its copied entries.
            // Leave those delegates rooted and forward-only, without retaining the manager or chain.
            var displaced = this.dxgiSwapChainHook is { WasDisplaced: true };
            var releasePresent = !displaced && CanRelease(this.dxgiSwapChainPresentHook, ref this.dxgiSwapChainPresentFallback);
            var releaseLegacy = CanRelease(this.reShadeDxgiSwapChainPresentHook, ref this.reShadeDxgiSwapChainPresentFallback);
            var releaseResize = !displaced && CanRelease(this.dxgiSwapChainResizeBuffersHook, ref this.dxgiSwapChainResizeBuffersFallback);
            this.callbackLifetime.WaitForDrain();
            this.manager = null;
            if (releasePresent)
                Interlocked.Exchange(ref this.dxgiSwapChainPresentHook, null)?.Dispose();
            if (releaseLegacy)
                Interlocked.Exchange(ref this.reShadeDxgiSwapChainPresentHook, null)?.Dispose();
            if (releaseResize)
                Interlocked.Exchange(ref this.dxgiSwapChainResizeBuffersHook, null)?.Dispose();
            if (!displaced)
                Interlocked.Exchange(ref this.dxgiSwapChainHook, null)?.Dispose();
            this.displayReference.Dispose();
            this.gameReference.Dispose();
            if (releasePresent && releaseLegacy && releaseResize)
                this.methodOwner?.Dispose();
            else
                Undetached.Add(this);
        }

        private int DxgiSwapChainPresentDetour(IDXGISwapChain* chain, uint syncInterval, uint flags)
        {
            using var callback = this.callbackLifetime.Enter();
            var original = callback.IsTracked ? this.dxgiSwapChainPresentHook!.Original : this.dxgiSwapChainPresentFallback!;
            return callback.CanUseBackend && this.ready && chain != null && (nint)chain == this.DisplayChain
                       ? this.manager!.HandleDisplayPresent(this, original, chain, syncInterval, flags)
                       : original(chain, syncInterval, flags);
        }

        private void ReShadeDxgiSwapChainOnPresentDetour(ReShadeDxgiSwapChain* chain, uint flags, DXGI_PRESENT_PARAMETERS* parameters)
        {
            using var callback = this.callbackLifetime.Enter();
            var original = callback.IsTracked ? this.reShadeDxgiSwapChainPresentHook!.Original : this.reShadeDxgiSwapChainPresentFallback!;
            if (callback.CanUseBackend && this.ready && chain != null && (nint)chain == this.DisplayChain)
                this.manager!.HandleLegacyPresent(this, original, chain, flags, parameters);
            else
                original(chain, flags, parameters);
        }

        private int AsHookDxgiSwapChainResizeBuffersDetour(
            IDXGISwapChain* chain, uint count, uint width, uint height, DXGI_FORMAT format, uint flags)
        {
            using var callback = this.callbackLifetime.Enter();
            var original = callback.IsTracked ? this.dxgiSwapChainResizeBuffersHook!.Original : this.dxgiSwapChainResizeBuffersFallback!;
            return callback.CanUseBackend && this.ready && chain != null && (nint)chain == this.DisplayChain
                       ? this.manager!.HandleDisplayResize(this, original, chain, count, width, height, format, flags)
                       : original(chain, count, width, height, format, flags);
        }
    }
}
