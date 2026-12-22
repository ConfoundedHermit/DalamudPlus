using Dalamud.Support;

using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Interface.Internal.ReShadeHandling;

/// <summary>Retains the verified ReShade and Dalamud.Boot modules during native dispatch.</summary>
internal sealed unsafe partial class ReShadeAddonInterface
{
    /// <summary>Windows x64 registration exports and module-owned callback wrappers.</summary>
    private sealed class RegistrationApi : IRegistrationApi
    {
        private readonly ModuleReference reShade;
        private readonly ModuleReference boot;
        private readonly delegate* unmanaged[Cdecl]<nint, uint, byte> registerAddon;
        private readonly delegate* unmanaged[Cdecl]<nint, AddonEvent, nint, void> registerEvent;
        private readonly delegate* unmanaged[Cdecl]<AddonEvent, nint, nint> bindEvent;

        private RegistrationApi(ModuleReference reShade, ModuleReference boot, nint registerAddon, nint registerEvent, nint bindEvent)
        {
            this.reShade = reShade;
            this.boot = boot;
            this.registerAddon = (delegate* unmanaged[Cdecl]<nint, uint, byte>)registerAddon;
            this.registerEvent = (delegate* unmanaged[Cdecl]<nint, AddonEvent, nint, void>)registerEvent;
            this.bindEvent = (delegate* unmanaged[Cdecl]<AddonEvent, nint, nint>)bindEvent;
        }

        /// <inheritdoc/>
        public nint AddonModule => this.boot.DangerousGetHandle();

        /// <inheritdoc/>
        public RouteReason CheckRegistration(nint module, uint apiVersion, ReShadeHandlingMode mode)
        {
            var query = this.boot.GetExport("BootReShadeHasRegistration\0"u8);
            if (module != this.reShade.DangerousGetHandle() || !OwnedBy(this.AddonModule, query))
                return RouteReason.NoRegistration;
            if (((delegate* unmanaged[Cdecl]<nint, uint, ReShadeHandlingMode, byte>)query)(module, apiVersion, mode) != 0)
                return RouteReason.Ready;

            // Older Boot builds cannot distinguish an unsafe window from a mismatch.
            var refused = this.boot.GetExport("BootReShadeWasStartupUnsafe\0"u8);
            return OwnedBy(this.AddonModule, refused) && ((delegate* unmanaged[Cdecl]<byte>)refused)() != 0
                       ? RouteReason.UnsafeRegistration
                       : RouteReason.NoRegistration;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            this.reShade.Dispose();
            this.boot.Dispose();
        }

        /// <inheritdoc/>
        public nint Bind(AddonEvent id, nint callback)
        {
            // Explicit registration alone is insufficient. The dispatcher looks up the module
            // containing the callback address again for recursion suppression on event 75.
            var entry = this.bindEvent(id, callback);
            return OwnedBy(this.AddonModule, entry) ? entry : 0;
        }

        /// <inheritdoc/>
        public bool RegisterAddon(nint addon, uint apiVersion)
            => this.registerAddon(addon, apiVersion) != 0;

        /// <inheritdoc/>
        public void RegisterEvent(nint addon, AddonEvent id, nint callback)
            => this.registerEvent(addon, id, callback);

        /// <summary>Retains both modules and checks export identity before publishing any native pointers.</summary>
        /// <param name="module">The retained, verified ReShade module.</param>
        /// <param name="registerAddon">The verified add-on registration entry point.</param>
        /// <param name="registerEvent">The verified event registration entry point.</param>
        /// <returns>A process-lifetime binding, or null if unavailable.</returns>
        internal static RegistrationApi? TryOpen(nint module, nint registerAddon, nint registerEvent)
        {
            if (registerAddon == 0 || registerEvent == 0 || registerAddon == registerEvent)
                return null;

            ModuleReference? reShade = null;
            ModuleReference? boot = null;
            try
            {
                reShade = ModuleReference.FromAddress(module);
                if (reShade?.DangerousGetHandle() != module ||
                    reShade.GetExport("ReShadeRegisterAddon\0"u8) != registerAddon || !OwnedBy(module, registerAddon) ||
                    reShade.GetExport("ReShadeRegisterEventForAddon\0"u8) != registerEvent || !OwnedBy(module, registerEvent))
                    return null;

                fixed (char* name = "Dalamud.Boot.dll")
                    boot = ModuleReference.FromAddress((nint)GetModuleHandleW(name));

                if (boot is null)
                    return null;

                var bind = boot.GetExport("BootReShadeBindEvent\0"u8);
                if (!OwnedBy(boot.DangerousGetHandle(), bind))
                    return null;

                var result = new RegistrationApi(reShade, boot, registerAddon, registerEvent, bind);
                reShade = boot = null;
                return result;
            }
            finally
            {
                reShade?.Dispose();
                boot?.Dispose();
            }
        }

        private static bool OwnedBy(nint module, nint address)
        {
            using var reference = ModuleReference.FromAddress(address);
            return reference?.DangerousGetHandle() == module;
        }
    }
}
