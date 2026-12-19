using System.Collections.Generic;
using System.IO;

using Dalamud.Support;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal.Unwrapper;

/// <summary>Inspects the original game interface without publishing or replacing a display target.</summary>
/// <remarks>
/// Run at setup, off the presentation path. The caller holds the selected ReShade module from discovery through
/// inspection. Acquire independent references for any route that will outlive the inspection.
/// </remarks>
internal sealed unsafe class SwapChainInspection : IDisposable
{
    // ReShade's DXGISwapChain::QueryInterface implements both IIDs. IID_UnwrappedObject returns the exact
    // AddRef'd _orig used by Present and ResizeBuffers. Avoid upgrading the proxy or guessing its field layout.
    private static readonly Guid ReShadeProxy = new("1F445F9F-9887-4C4C-9055-4E3BADAFCCA8");
    private static readonly Guid UnwrappedObject = new("7F2C9A11-3B4E-4D6A-812F-5E9CD37A1B42");

    private readonly Dictionary<nint, (ModuleReference Owner, string? Path)> modules = [];
    private readonly nint reShadeModule;
    private readonly Func<nint, nint, (nint Module, string? Path)>? resolve;
    private ComPtr<IDXGISwapChain> game;
    private ComPtr<IDXGISwapChain> inner;

    private SwapChainInspection(nint reShadeModule, Func<nint, nint, (nint Module, string? Path)>? resolve)
    {
        this.reShadeModule = reShadeModule;
        this.resolve = resolve;
    }

    /// <summary>Gets the path from the live chain.</summary>
    internal SwapChainOrder Order { get; private set; }

    /// <summary>Gets a value indicating whether the selected module identified its own DXGI proxy.</summary>
    internal bool ReShadeRecognized { get; private set; }

    /// <summary>Gets the number of successful proxy traversal steps.</summary>
    internal int TraversalDepth { get; private set; }

    /// <summary>Gets the terminal observation or reason inspection stopped.</summary>
    internal string Reason { get; private set; } = "No valid game swap chain.";

    /// <summary>Gets NvPresent participation, independent of display hook eligibility.</summary>
    internal NvPresentDetector.DetectionResult NvPresent { get; private set; } = NvPresentDetector.DetectionResult.Unknown;

    /// <summary>Gets the retained game interface, borrowed until disposal.</summary>
    internal IDXGISwapChain* GameChain => this.game.Get();

    /// <summary>Gets the terminal interface, borrowed until disposal. Treat NVIDIA as an opaque identity.</summary>
    internal IDXGISwapChain* Terminal => this.Order switch
    {
        SwapChainOrder.System or SwapChainOrder.NvPresent => this.GameChain,
        SwapChainOrder.ReShadeAboveSystem or SwapChainOrder.ReShadeAboveNvPresent => this.inner.Get(),
        _ => null,
    };

    /// <summary>Gets the verified game-facing method pair, if available.</summary>
    internal SwapChainMethods GameMethods { get; private set; }

    /// <summary>Gets the verified system method pair. No NvPresent methods are returned.</summary>
    internal SwapChainMethods TerminalMethods { get; private set; }

    /// <summary>Gets the observed game-facing method owners, even when one slot is intercepted.</summary>
    internal (string? Present, string? ResizeBuffers) GameOwners { get; private set; }

    /// <summary>Gets the method owners on a system terminal, if reached. NVIDIA slots are never inspected.</summary>
    internal (string? Present, string? ResizeBuffers) SystemOwners { get; private set; }

    /// <summary>Gets a value indicating whether both sides of a retained display path have verified methods.</summary>
    internal bool DisplayMethodsVerified =>
        this.Order == SwapChainOrder.ReShadeAboveSystem && this.TraversalDepth == 1 &&
        this.GameChain != null && this.GameMethods.Verified && this.TerminalMethods.Verified;

    /// <inheritdoc/>
    public void Dispose()
    {
        this.inner.Dispose();
        this.game.Dispose();
        foreach (var module in this.modules.Values)
            module.Owner.Dispose();

        this.modules.Clear();
    }

    /// <summary>Inspects a borrowed live interface on owned references.</summary>
    /// <param name="chain">The game's actual interface before display hook selection.</param>
    /// <param name="reShadeModule">The unique retained ReShade module base, or zero if unavailable.</param>
    /// <returns>Owned inspection evidence.</returns>
    internal static SwapChainInspection Inspect(IDXGISwapChain* chain, nint reShadeModule) =>
        Inspect((nint)chain, reShadeModule, null);

    /// <summary>Inspects real or controlled native interfaces.</summary>
    /// <param name="chain">The game's actual interface before display hook selection.</param>
    /// <param name="reShadeModule">The unique retained module base, or zero.</param>
    /// <param name="resolve">Supplies identities for controlled native fixtures. Zero defers to the loader.</param>
    /// <returns>Owned inspection evidence.</returns>
    internal static SwapChainInspection Inspect(
        nint chain,
        nint reShadeModule,
        Func<nint, nint, (nint Module, string? Path)>? resolve)
    {
        var result = new SwapChainInspection(reShadeModule, resolve);
        try
        {
            result.Reason = result.Traverse((IDXGISwapChain*)chain);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>Checks ownership of a separately qualified legacy entry at setup.</summary>
    /// <param name="address">The unique legacy method address for the selected build.</param>
    /// <returns>Whether hooking this entry stays within the retained ReShade module.</returns>
    internal bool IsDirectReShadeMethod(nint address) =>
        this.DisplayMethodsVerified && SwapChainMethods.IsDirect(address) &&
        this.Owner(this.GameChain, address).Module == this.reShadeModule;

    private static bool QueryProxy(IDXGISwapChain* chain, Guid iid, ComPtr<IDXGISwapChain>* result)
    {
        IDXGISwapChain* queried = null;
        var hr = chain->QueryInterface(&iid, (void**)&queried);
        if (!SwapChainMethods.HasTable(queried, 3 * nint.Size))
            return false;

        // Dispose even an unexpected non-null result paired with S_FALSE. Never admit it for traversal.
        result->Attach(queried);
        return hr.Value == 0;
    }

    private string Traverse(IDXGISwapChain* chain)
    {
        if (!SwapChainMethods.HasTable(chain, 3 * nint.Size))
            return "Invalid game swap-chain IUnknown.";

        this.game = new ComPtr<IDXGISwapChain>(chain);
        var visited = new HashSet<nint>();
        const string UnverifiedMethods = "Present or ResizeBuffers has an unverified owner or entry point.";
        var methodsVerified = true;
        while (true)
        {
            if (!visited.Add((nint)chain))
                return "Cycle in the ReShade swap-chain path.";

            // Both the game reference and each proxy query already validated the three IUnknown slots.
            var table = (nint*)chain->lpVtbl;
            var (module, path) = this.Owner(chain, table[0]);
            if (module == 0 || path == null ||
                this.Owner(chain, table[1]).Module != module || this.Owner(chain, table[2]).Module != module)
                return "Unknown or conflicting IUnknown method owners.";

            // Do not query, decode, unwrap or select a hook on NvPresent.
            if (string.Equals(Path.GetFileName(path), "NvPresent64.dll", StringComparison.OrdinalIgnoreCase))
            {
                this.NvPresent = NvPresentDetector.DetectionResult.Detected;
                if (!methodsVerified)
                    return UnverifiedMethods;

                this.Order = this.ReShadeRecognized ? SwapChainOrder.ReShadeAboveNvPresent : SwapChainOrder.NvPresent;
                return "Inspection stopped at NvPresent.";
            }

            var system = string.Equals(path, Path.Combine(Environment.SystemDirectory, "dxgi.dll"), StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(path, Path.Combine(Environment.SystemDirectory, "d3d11.dll"), StringComparison.OrdinalIgnoreCase);
            if (!system && module != this.reShadeModule)
                return "The swap chain belongs to an unidentified module.";

            if (!SwapChainMethods.HasTable(chain, sizeof(IDXGISwapChain.Vtbl<IDXGISwapChain>)))
                return "Invalid swap-chain vtable.";

            // Continue safe proxy discovery for NvPresent detection even when a display slot is intercepted.
            var present = table[8];
            var resize = table[13];
            var presentOwner = this.Owner(chain, present);
            var resizeOwner = this.Owner(chain, resize);
            if (this.TraversalDepth == 0)
                this.GameOwners = (Name(presentOwner), Name(resizeOwner));
            if (system)
                this.SystemOwners = (Name(presentOwner), Name(resizeOwner));

            var methods = present != resize && presentOwner.Module == module && resizeOwner.Module == module &&
                          SwapChainMethods.IsDirect(present) && SwapChainMethods.IsDirect(resize)
                              ? new SwapChainMethods(table, present, resize)
                              : default;
            methodsVerified &= methods.StillMatches(chain);
            if (this.TraversalDepth == 0 && methodsVerified)
                this.GameMethods = methods;

            if (system)
            {
                if (!methodsVerified)
                    return UnverifiedMethods;

                this.TerminalMethods = methods;
                this.NvPresent = NvPresentDetector.DetectionResult.NotDetected;
                this.Order = this.ReShadeRecognized ? SwapChainOrder.ReShadeAboveSystem : SwapChainOrder.System;
                return "Reached the system graphics runtime.";
            }

            if (this.TraversalDepth >= 64)
                return "The ReShade wrapper limit was exceeded.";

            using var proxy = default(ComPtr<IDXGISwapChain>);
            if (!SwapChainMethods.IsDirect(table[0]) || !QueryProxy(chain, ReShadeProxy, &proxy) || proxy.Get() != chain)
                return "The selected ReShade module did not identify this swap-chain proxy.";

            this.ReShadeRecognized = true;
            using var next = default(ComPtr<IDXGISwapChain>);
            if (!QueryProxy(chain, UnwrappedObject, &next))
                return "The ReShade proxy did not return a valid underlying interface.";

            next.Swap(ref this.inner);
            chain = this.inner.Get();
            this.TraversalDepth++;
        }

        string? Name((nint Module, string? Path) owner) =>
            owner.Module != 0 && owner.Module == this.reShadeModule ? "ReShade" : Path.GetFileName(owner.Path);
    }

    private (nint Module, string? Path) Owner(IDXGISwapChain* chain, nint address)
    {
        if (this.resolve?.Invoke((nint)chain, address) is { Module: not 0 } supplied)
            return supplied;

        var module = ModuleReference.FromAddress(address);
        if (module == null)
            return default;

        var handle = module.DangerousGetHandle();
        if (this.modules.TryGetValue(handle, out var retained))
        {
            module.Dispose();
            return (handle, retained.Path);
        }

        var path = module.GetFileName();
        this.modules.Add(handle, (module, path));
        return (handle, path);
    }
}
