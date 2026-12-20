using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Support;

using Serilog;

namespace Dalamud.Interface.Internal.ReShadeHandling;

/// <summary>A single loader-backed snapshot. Never resolve exports from a cached process module.</summary>
internal sealed class ReShadeModule : IDisposable
{
    private ModuleReference? owner;

    private ReShadeModule()
    {
    }

    /// <summary>Gets the number of candidate modules, including partial export sets.</summary>
    internal int Candidates { get; private set; }

    /// <summary>Gets the retained module base, or zero for ambiguous discovery.</summary>
    internal nint Handle => this.owner?.DangerousGetHandle() ?? 0;

    /// <summary>Gets the file version for diagnostic use only.</summary>
    internal string? Version { get; private set; }

    /// <summary>Gets the binding identified by the release digest and registration exports.</summary>
    internal ReShadeBuild? Build { get; private set; }

    /// <summary>Gets the borrowed add-on registration entry point.</summary>
    internal nint RegisterAddon { get; private set; }

    /// <summary>Gets the borrowed explicit-owner event registration entry point.</summary>
    internal nint RegisterEventForAddon { get; private set; }

    /// <inheritdoc/>
    public void Dispose()
    {
        this.owner?.Dispose();
        this.owner = null;
        this.RegisterAddon = this.RegisterEventForAddon = 0;
        this.Build = null;
    }

    /// <summary>Refresh independently of the shared module change notification at each setup boundary.</summary>
    /// <returns>A fresh, independently owned module snapshot.</returns>
    internal static ReShadeModule Discover()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return Inspect(process.Modules.Cast<ProcessModule>().Select(m => m.BaseAddress));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not inspect ReShade modules");
            return new();
        }
    }

    /// <summary>Looks up exports only after retaining the exact loader instance.</summary>
    /// <param name="addresses">A fresh enumeration of process module bases.</param>
    /// <returns>The selected module, if unique, and any binding supported by this build.</returns>
    internal static ReShadeModule Inspect(IEnumerable<nint> addresses)
    {
        var result = new ReShadeModule();
        try
        {
            foreach (var address in addresses)
            {
                var reference = ModuleReference.FromAddress(address);
                if (reference == null)
                    continue;

                try
                {
                    if (reference.DangerousGetHandle() != address)
                        continue;

                    var register = reference.GetExport("ReShadeRegisterAddon\0"u8);
                    var registerEvent = reference.GetExport("ReShadeRegisterEventForAddon\0"u8);
                    if (register == 0 && registerEvent == 0 && reference.GetExport("ReShadeVersion\0"u8) == 0)
                        continue;

                    // Even a partial second candidate prevents attributing global add-on dispatch.
                    if (++result.Candidates != 1)
                    {
                        result.Dispose();
                        continue;
                    }

                    result.owner = reference;
                    reference = null;
                    result.RegisterAddon = register;
                    result.RegisterEventForAddon = registerEvent;
                }
                finally
                {
                    reference?.Dispose();
                }
            }

            if (result.owner?.GetFileName() is { } path)
            {
                using var file = File.OpenRead(path);
                result.Version = FileVersionInfo.GetVersionInfo(path).FileVersion;
                var build = ReShadeBuild.Identify(Convert.ToHexString(SHA256.HashData(file)));
                if (build != null && result.RegisterAddon == result.Handle + build.RegisterRva &&
                    result.RegisterEventForAddon == result.Handle + build.EventRva &&
                    NativeMemoryValidation.IsValidExecutableMemoryAddress(result.RegisterAddon, 1) &&
                    NativeMemoryValidation.IsValidExecutableMemoryAddress(result.RegisterEventForAddon, 1))
                    result.Build = build;
            }

            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>Rechecks the common legacy entry in an identified release.</summary>
    /// <returns>The verified entry point or zero.</returns>
    internal unsafe nint LegacyAddress()
    {
        if (this.Build is not { } build)
            return 0;

        // In each pinned image the unique match is the common on_present(flags, params)
        // called by Present and Present1. Require that location and an unchanged prologue.
        var entry = this.Handle + build.LegacyRva;
        ReadOnlySpan<byte> signature = [0xCC, 0xF6, 0xC2, 0x01, 0x0F, 0x85];
        return NativeMemoryValidation.IsValidReadableMemoryAddress(entry - 1, signature.Length) &&
               new ReadOnlySpan<byte>((void*)(entry - 1), signature.Length).SequenceEqual(signature) ? entry : 0;
    }
}

/// <summary>Windows x64 bindings for specific official binaries. File version and signer are insufficient.</summary>
internal sealed record ReShadeBuild(string Version, uint Api, bool Full, int RegisterRva, int EventRva, int PresentRva, int ResizeRva, int LegacyRva)
{
    /// <summary>Matches official full and standard x64 images to their verified bindings.</summary>
    /// <param name="digest">Uppercase SHA-256 of the module file.</param>
    /// <returns>The binding for this exact image, if known.</returns>
    internal static ReShadeBuild? Identify(string digest) => digest switch
    {
        "059168B9D8AAA694A02A64342409FA26DFDF335035F2C0184CC61581DEFFC3BC" => new("6.7.3.2150", 18, false, 0x31e50, 0x32dc0, 0x13B360, 0x13B7A0, 0x13C970),
        "EC9245D05C11751F2AC0D2256E6921AD8FB36BE9172EF6D587856591EB729A25" => new("6.7.3.2148", 18, true, 0x3c9d0, 0x3d790, 0x16C860, 0x16CC80, 0x16DE40),
        "B2945C29E7095491A901746B400E58DB9B1592AB092BACF2A888CE37F02D08DA" => new("6.8.0.2158", 20, false, 0x351e0, 0x36850, 0x14C140, 0x14C840, 0x14E0D0),
        "0CEE63F9C9F13F3AC909C5B4903F4DBB4B719A7AB3B4F13B0DEAF83C814B94F7" => new("6.8.0.2155", 20, true, 0x3fe90, 0x40cb0, 0x17F910, 0x17FFC0, 0x181820),
        "432B6980CF601EC5C2FBFECE39DFCC8950163A1716A60642D169AB7F737CEE0C" => new("6.9.0.2245", 21, false, 0x339e0, 0x34a10, 0x139E50, 0x13A2A0, 0x13B640),
        "3077D9683D2A567DC86C2D936D817B6E9CB7BDD31F060EB8223F6ABD6ADDC75B" => new("6.9.0.2243", 21, true, 0x3fbe0, 0x40ac0, 0x171FB0, 0x1723D0, 0x173760),
        "6A8C5EEF0E68EDC7CBC97D5BB215A765345BF02D945D2FD16D7807F77CC4A5A5" => new("6.9.1.2253", 21, false, 0x33a20, 0x34a50, 0x139E00, 0x13A250, 0x13B5F0),
        "DF86E94E6ED75C8CC19866A33064CA6467E6122F8BCDB595F8D234241540852B" => new("6.9.1.2251", 21, true, 0x3fbd0, 0x40ab0, 0x172350, 0x172770, 0x173B00),
        _ => null,
    };
}
