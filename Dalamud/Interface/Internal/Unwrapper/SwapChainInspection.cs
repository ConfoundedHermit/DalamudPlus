using System.Collections.Generic;
using System.IO;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Support;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal.Unwrapper;

/// <summary>Inspects the original game interface without publishing or replacing a display target.</summary>
/// <remarks>
/// The caller holds the selected ReShade module during setup. Returned COM pointers are borrowed until disposal.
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

    /// <summary>Gets the number of successful proxy traversal steps.</summary>
    internal int TraversalDepth { get; private set; }

    /// <summary>Gets NvPresent participation, independent of display hook eligibility.</summary>
    internal NvPresentDetector.DetectionResult NvPresent { get; private set; } = NvPresentDetector.DetectionResult.Unknown;

    /// <summary>Gets a value indicating whether a display hook could reach an unverified layer.</summary>
    internal bool UseGamePresentation => this.NvPresent != NvPresentDetector.DetectionResult.NotDetected || this.TraversalDepth > 1;

    /// <summary>Gets a value indicating whether the current chain warrants automatic D3D11 protection.</summary>
    internal bool RequestProtection => this.NvPresent == NvPresentDetector.DetectionResult.Detected;

    /// <summary>Gets the verified system chain under a single ReShade proxy, or null.</summary>
    internal IDXGISwapChain* Terminal => this.DisplayMethodsVerified ? this.inner.Get() : null;

    /// <summary>Gets the verified game-facing method pair, if available.</summary>
    internal SwapChainMethods GameMethods { get; private set; }

    /// <summary>Gets the verified system method pair. No NvPresent methods are returned.</summary>
    internal SwapChainMethods TerminalMethods { get; private set; }

    /// <summary>Gets a value indicating whether both sides of a single ReShade wrapper were verified.</summary>
    internal bool DisplayMethodsVerified =>
        this.TraversalDepth == 1 && this.NvPresent == NvPresentDetector.DetectionResult.NotDetected &&
        this.inner.Get() != null && this.GameMethods.Verified && this.TerminalMethods.Verified;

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
            result.Traverse((IDXGISwapChain*)chain);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>Identifies a single verified ReShade proxy above NVIDIA for the Default late event.</summary>
    /// <param name="chain">The current game swap chain.</param>
    /// <param name="mode">The ReShade preference at startup.</param>
    /// <returns>The proxy module and opaque native identity, or null to keep direct drawing.</returns>
    internal (nint Module, nint NativeChain)? LateTarget(nint chain, ReShadeHandlingMode mode)
    {
        if (mode != ReShadeHandlingMode.Default || this.TraversalDepth != 1 || !this.RequestProtection ||
            this.reShadeModule == 0 || this.inner.Get() == null || chain != (nint)this.game.Get() || !this.GameMethods.StillMatches(this.game.Get()))
            return null;

        // Event 74 and the runtime expose this identity. Never use it as a hook or query target.
        return (this.reShadeModule, (nint)this.inner.Get());
    }

    /// <summary>Checks the entire inspected path before using the captured display addresses.</summary>
    /// <param name="chain">The selected game or unwrapped system chain.</param>
    /// <param name="resizeHooked">Whether our own resize hook is already active on that chain.</param>
    /// <returns>The selected methods from the original inspection.</returns>
    internal SwapChainMethods RequireDisplayMethods(nint chain, bool resizeHooked = false)
    {
        var outer = chain == (nint)this.game.Get();
        if (this.UseGamePresentation || chain == 0 || (!outer && chain != (nint)this.Terminal) ||
            !this.GameMethods.StillMatches(this.game.Get(), resizeHooked && outer) ||
            (this.DisplayMethodsVerified && !this.TerminalMethods.StillMatches(this.Terminal, resizeHooked && !outer)))
            throw new InvalidOperationException("The inspected DXGI presentation targets changed during setup.");

        return outer ? this.GameMethods : this.TerminalMethods;
    }

    /// <summary>Checks ownership of a separately qualified legacy entry at setup.</summary>
    /// <param name="address">The unique legacy method address for the selected build.</param>
    /// <returns>Whether hooking this entry stays within the retained ReShade module.</returns>
    internal bool IsDirectReShadeMethod(nint address) =>
        this.DisplayMethodsVerified && SwapChainMethods.IsDirect(address) &&
        this.Owner(this.game.Get(), address).Module == this.reShadeModule;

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

    private void Traverse(IDXGISwapChain* chain)
    {
        if (!SwapChainMethods.HasTable(chain, 3 * nint.Size))
            return;

        this.game = new ComPtr<IDXGISwapChain>(chain);
        var visited = new HashSet<nint>();
        var methodsVerified = true;
        while (true)
        {
            if (!visited.Add((nint)chain))
                return;

            // Both the game reference and each proxy query already validated the three IUnknown slots.
            var table = (nint*)chain->lpVtbl;
            var (module, path) = this.Owner(chain, table[0]);
            if (module == 0 || path == null ||
                this.Owner(chain, table[1]).Module != module || this.Owner(chain, table[2]).Module != module)
                return;

            // Do not query, decode, unwrap or select a hook on NvPresent.
            if (NvPresentDetector.IsOwner(path))
            {
                this.NvPresent = NvPresentDetector.DetectionResult.Detected;
                return;
            }

            var system = string.Equals(path, Path.Combine(Environment.SystemDirectory, "dxgi.dll"), StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(path, Path.Combine(Environment.SystemDirectory, "d3d11.dll"), StringComparison.OrdinalIgnoreCase);
            if (!system && module != this.reShadeModule)
                return;

            if (!SwapChainMethods.HasTable(chain, sizeof(IDXGISwapChain.Vtbl<IDXGISwapChain>)))
                return;

            // Continue safe proxy discovery for NvPresent detection even when a display slot is intercepted.
            var present = table[8];
            var resize = table[13];
            var methods = present != resize && this.Owner(chain, present).Module == module &&
                          this.Owner(chain, resize).Module == module &&
                          SwapChainMethods.IsDirect(present) && SwapChainMethods.IsDirect(resize)
                              ? new SwapChainMethods(table, present, resize)
                              : default;
            methodsVerified &= methods.StillMatches(chain);
            if (this.TraversalDepth == 0 && methodsVerified)
                this.GameMethods = methods;

            if (system)
            {
                if (!methodsVerified || !this.GameMethods.StillMatches(this.game.Get()))
                    return;

                this.TerminalMethods = methods;
                this.NvPresent = NvPresentDetector.DetectionResult.NotDetected;
                return;
            }

            if (this.TraversalDepth >= 64)
                return;

            using var proxy = default(ComPtr<IDXGISwapChain>);
            if (!SwapChainMethods.IsDirect(table[0]) || !QueryProxy(chain, ReShadeProxy, &proxy) || proxy.Get() != chain)
                return;

            using var next = default(ComPtr<IDXGISwapChain>);
            if (!QueryProxy(chain, UnwrappedObject, &next))
                return;

            next.Swap(ref this.inner);
            chain = this.inner.Get();
            this.TraversalDepth++;
        }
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
