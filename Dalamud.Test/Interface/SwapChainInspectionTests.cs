using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

using Dalamud.Hooking.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;

using Xunit;

namespace Dalamud.Test.Interface;

public class SwapChainInspectionTests
{
    private const int ReShade = SwapChainProxyFixture.Module;
    private const int Native = 2;
    private const int Nvidia = 3;
    private static readonly string Dxgi = Path.Combine(Environment.SystemDirectory, "dxgi.dll");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecognizedProxyRetainsTheExactOriginalAndStopsAtNvidia(bool nvidia)
    {
        using var terminal = new SwapChainProxyFixture(0);
        using var proxy = new SwapChainProxyFixture(terminal.Address);
        var table = Marshal.ReadIntPtr(proxy.Address);
        using (var result = SwapChainInspection.Inspect(proxy.Address, ReShade, Resolve))
        {
            Assert.Equal(nvidia ? NvPresentDetector.DetectionResult.Detected : NvPresentDetector.DetectionResult.NotDetected, result.NvPresent);
            Assert.Equal(nvidia, result.UseGamePresentation);
            Assert.Equal(nvidia, result.RequestProtection);
            var late = result.LateTarget(proxy.Address, ReShadeHandlingMode.Default);
            if (nvidia)
                Assert.Equal(((nint)ReShade, terminal.Address), late);
            else
                Assert.Null(late);
            Assert.Null(result.LateTarget(terminal.Address, ReShadeHandlingMode.Default));
            Assert.Equal(1, result.TraversalDepth);
            Assert.Equal(!nvidia, result.DisplayMethodsVerified);
            Assert.Equal(proxy.GetSlot(8), result.GameMethods.Present);
            Assert.Equal(proxy.GetSlot(13), result.GameMethods.ResizeBuffers);
            Assert.Equal(nvidia ? 0 : terminal.GetSlot(8), result.TerminalMethods.Present);
            Assert.Equal(nvidia ? 0 : terminal.GetSlot(13), result.TerminalMethods.ResizeBuffers);
            Assert.Equal(!nvidia, result.IsDirectReShadeMethod(proxy.GetSlot(8)));
            Assert.False(result.IsDirectReShadeMethod(0));
            Assert.Equal(2, proxy.Queries);
            Assert.Equal(0, terminal.Queries);
            Assert.Equal(2, proxy.ReferenceCount);
            Assert.Equal(2, terminal.ReferenceCount);
        }

        Assert.Equal(table, Marshal.ReadIntPtr(proxy.Address));
        Assert.Equal(1, proxy.ReferenceCount);
        Assert.Equal(1, terminal.ReferenceCount);

        (nint, string?) Resolve(nint chain, nint address)
        {
            if (chain == proxy.Address)
                return proxy.Resolve(chain, address);

            Assert.Equal(terminal.Address, chain);
            if (!nvidia)
                return (Native, Dxgi);

            Assert.DoesNotContain(address, new[] { terminal.GetSlot(8), terminal.GetSlot(13) });
            return (Nvidia, "NvPresent64.dll");
        }
    }

    [Fact]
    public void AfterEffectsRequiresDefaultModeAndUnchangedProxyEntries()
    {
        using var terminal = new SwapChainProxyFixture(0);
        using var proxy = new SwapChainProxyFixture(terminal.Address);
        using var result = SwapChainInspection.Inspect(proxy.Address, ReShade, (chain, method) =>
            chain == terminal.Address ? (Nvidia, "NvPresent64.dll") : proxy.Resolve(chain, method));

        Assert.NotNull(result.LateTarget(proxy.Address, ReShadeHandlingMode.Default));
        foreach (var mode in Enum.GetValues<ReShadeHandlingMode>().Where(mode => mode != ReShadeHandlingMode.Default))
            Assert.Null(result.LateTarget(proxy.Address, mode));

        proxy.SetSlot(13, proxy.GetSlot(8));
        Assert.Null(result.LateTarget(proxy.Address, ReShadeHandlingMode.Default));
    }

    [Fact]
    public void NvidiaOutsideReShadeNeverQueriesItsInnerChain()
    {
        using var proxy = new SwapChainProxyFixture(0);
        using var nvidia = new SwapChainProxyFixture(proxy.Address);
        nvidia.SetSlot(12, 0); // Detection must not depend on GetDesc.
        using var result = SwapChainInspection.Inspect(nvidia.Address, ReShade, (_, _) => (Nvidia, @"C:\Graphics\NVPRESENT64.DLL"));
        Assert.Equal(NvPresentDetector.DetectionResult.Detected, result.NvPresent);
        Assert.True(result.UseGamePresentation);
        Assert.True(result.RequestProtection);
        Assert.Null(result.LateTarget(nvidia.Address, ReShadeHandlingMode.Default));
        Assert.False(result.GameMethods.Verified);
        Assert.False(result.TerminalMethods.Verified);
        Assert.Equal(0, nvidia.Queries);
        Assert.Equal(0, proxy.Queries);
    }

    [Theory]
    [InlineData(@"C:\Graphics\OtherNvPresent64.dll")]
    [InlineData(@"C:\NvPresent64.dll\dxgi.dll")]
    public void SimilarModuleNamesCannotEstablishNvidiaParticipation(string path)
    {
        using var chain = new SwapChainProxyFixture(0);
        using var result = SwapChainInspection.Inspect(chain.Address, ReShade, (_, _) => (Nvidia, path));
        Assert.Equal(NvPresentDetector.DetectionResult.Unknown, result.NvPresent);
        Assert.Equal(0, chain.Queries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void NvidiaRequiresOneModuleToOwnAllThreeIUnknownSlots(int slot)
    {
        using var chain = new SwapChainProxyFixture(0);
        var foreign = chain.GetSlot(slot);
        using var result = SwapChainInspection.Inspect(chain.Address, ReShade, (_, address) =>
            address == foreign ? (Nvidia + 1, @"C:\Other\NvPresent64.dll") : (Nvidia, @"C:\Graphics\NvPresent64.dll"));
        Assert.Equal(NvPresentDetector.DetectionResult.Unknown, result.NvPresent);
        Assert.Equal(0, chain.Queries);
    }

    [Fact]
    public void ConflictedDisplaySlotStillAllowsIndependentNvidiaDetection()
    {
        using var terminal = new SwapChainProxyFixture(0);
        using var proxy = new SwapChainProxyFixture(terminal.Address);
        using var result = SwapChainInspection.Inspect(proxy.Address, ReShade, (chain, method) =>
            chain == terminal.Address || method == proxy.GetSlot(8)
                ? (Nvidia, "NvPresent64.dll")
                : proxy.Resolve(chain, method));

        Assert.Equal(NvPresentDetector.DetectionResult.Detected, result.NvPresent);
        Assert.False(result.GameMethods.Verified);
        Assert.False(result.TerminalMethods.Verified);
        Assert.Equal(0, terminal.Queries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public void AbsentOrMismatchedModuleCannotProbeTheChain(int module)
    {
        using var proxy = new SwapChainProxyFixture(0);
        using var result = SwapChainInspection.Inspect(proxy.Address, module, proxy.Resolve);
        Assert.Equal(NvPresentDetector.DetectionResult.Unknown, result.NvPresent);
        Assert.Equal(0, proxy.Queries);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(8, false)]
    [InlineData(13, false)]
    [InlineData(8, true)]
    [InlineData(13, true)]
    public void ConflictingComOrDisplayMethodOwnerPreventsHooks(int slot, bool terminalConflict)
    {
        using var terminal = new SwapChainProxyFixture(0);
        using var proxy = new SwapChainProxyFixture(terminal.Address);
        var conflict = terminalConflict ? terminal : proxy;
        var foreign = conflict.GetSlot(slot);
        using var result = SwapChainInspection.Inspect(proxy.Address, ReShade, (chain, method) =>
        {
            if (chain == conflict.Address && method == foreign)
                return (Nvidia, "NvPresent64.dll");

            return chain == terminal.Address ? (Native, Dxgi) : proxy.Resolve(chain, method);
        });

        Assert.Equal(NvPresentDetector.DetectionResult.Unknown, result.NvPresent);
        Assert.False(result.DisplayMethodsVerified);
        Assert.False(result.TerminalMethods.Verified);
        Assert.False(result.IsDirectReShadeMethod(proxy.GetSlot(8)));
        Assert.Equal(slot is 8 or 13 ? 2 : 0, proxy.Queries);
        Assert.Equal(0, terminal.Queries);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(unchecked((int)0x80004002), false)]
    public void FailedNullOrPartialQueryIsReleasedWithoutTraversal(int status, bool missing)
    {
        using var terminal = new SwapChainProxyFixture(0);
        using var proxy = new SwapChainProxyFixture(missing ? 0 : terminal.Address) { InnerStatus = status };
        using var result = proxy.Inspect();
        Assert.Equal(0, result.TraversalDepth);
        Assert.Equal(1, terminal.ReferenceCount);
        Assert.False(result.DisplayMethodsVerified);
    }

    [Fact]
    public void InstallingResizeCannotAuthorizeAReplacedPresentSlot()
    {
        using var terminal = new SwapChainProxyFixture(0);
        using var proxy = new SwapChainProxyFixture(terminal.Address);
        using var result = SwapChainInspection.Inspect(proxy.Address, ReShade, (chain, method) =>
            chain == terminal.Address ? (Native, Dxgi) : proxy.Resolve(chain, method));
        Assert.Equal(proxy.GetSlot(8), result.RequireDisplayMethods(proxy.Address).Present);
        Assert.Equal(terminal.GetSlot(8), result.RequireDisplayMethods(terminal.Address).Present);
        Assert.Throws<InvalidOperationException>(() => result.RequireDisplayMethods(0));

        terminal.SetSlot(8, proxy.GetSlot(13));
        Assert.Throws<InvalidOperationException>(() => result.RequireDisplayMethods(terminal.Address, resizeHooked: true));
        Assert.Throws<InvalidOperationException>(() => result.RequireDisplayMethods(proxy.Address));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VerifiedVTableHookLeavesACompetingTableInPlace(bool installed)
    {
        using var chain = new SwapChainProxyFixture(0);
        using var other = new SwapChainProxyFixture(0);
        var replacement = Marshal.ReadIntPtr(other.Address);
        using (var hook = new ObjectVTableHook(chain.Address, 18) { RequireOriginalTable = true })
        {
            hook.Enable();
            Assert.Equal(hook.OverridenVTableAddress, Marshal.ReadIntPtr(chain.Address));
            if (!installed)
            {
                hook.Disable();
                Assert.Equal(hook.OriginalVTableAddress, Marshal.ReadIntPtr(chain.Address));
            }

            Marshal.WriteIntPtr(chain.Address, replacement);
            Assert.Throws<InvalidOperationException>(hook.Enable);
        }

        Assert.Equal(replacement, Marshal.ReadIntPtr(chain.Address));
    }

    [Fact]
    public void ReplacingAPreviouslyCheckedSlotCannotTransferItsOwnership()
    {
        using var terminal = new SwapChainProxyFixture(0);
        using var proxy = new SwapChainProxyFixture(terminal.Address);
        using var result = SwapChainInspection.Inspect(proxy.Address, ReShade, (chain, method) =>
        {
            if (chain == proxy.Address)
                return proxy.Resolve(chain, method);

            if (method == terminal.GetSlot(13))
                terminal.SetSlot(8, proxy.GetSlot(0));

            return (Native, Dxgi);
        });

        Assert.False(result.TerminalMethods.Verified);
        Assert.False(result.DisplayMethodsVerified);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(65)]
    public void SelfReferencesCyclesAndExcessiveDepthStopOnOwnedInterfaces(int count)
    {
        var chain = Enumerable.Range(0, count).Select(_ => new SwapChainProxyFixture(0)).ToArray();
        try
        {
            for (var i = 0; i < count; ++i)
                chain[i].Inner = chain[(i + 1) % count].Address;

            using (var result = SwapChainInspection.Inspect(chain[0].Address, ReShade, (_, _) => (ReShade, "dxgi.dll")))
            {
                Assert.Equal(Math.Min(64, count), result.TraversalDepth);
                Assert.False(result.DisplayMethodsVerified);
            }

            Assert.All(chain, proxy => Assert.Equal(1, proxy.ReferenceCount));
            Assert.Equal(Math.Min(64, count) * 2, chain.Sum(proxy => proxy.Queries));
        }
        finally
        {
            foreach (var proxy in chain)
                proxy.Dispose();
        }
    }

    [Fact]
    public void UnknownInterfacesAndInvalidTablesCannotIdentifyAProxy()
    {
        using var invalid = SwapChainInspection.Inspect((nint)1, ReShade, null);
        Assert.Equal(NvPresentDetector.DetectionResult.Unknown, invalid.NvPresent);
        Assert.True(invalid.UseGamePresentation);
        Assert.False(invalid.RequestProtection);
        using var proxy = new SwapChainProxyFixture(0);
        proxy.SetSlot(17, 0);
        using var noTable = proxy.Inspect();
        Assert.Equal(0, proxy.Queries);
        Assert.Equal(NvPresentDetector.DetectionResult.Unknown, noTable.NvPresent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SystemChainWithoutASingleReShadeProxyCannotBeUnwrapped(bool nested)
    {
        using var terminal = new SwapChainProxyFixture(0);
        using var inner = new SwapChainProxyFixture(terminal.Address);
        using var outer = new SwapChainProxyFixture(inner.Address);
        using var result = SwapChainInspection.Inspect(nested ? outer.Address : terminal.Address, ReShade, (chain, _) =>
            chain == terminal.Address ? (Native, Dxgi) : (ReShade, @"C:\Game\dxgi.dll"));

        Assert.Equal(NvPresentDetector.DetectionResult.NotDetected, result.NvPresent);
        Assert.Equal(nested ? 2 : 0, result.TraversalDepth);
        Assert.Equal(nested, result.UseGamePresentation);
        Assert.False(result.RequestProtection);
        Assert.False(result.DisplayMethodsVerified);
        Assert.Equal(0, terminal.Queries);
    }

    [Fact]
    public void RedirectedDisplayEntriesAreRejected()
    {
        Assert.True(SwapChainMethods.IsDirectEntry([0x48, 0x89, 0x5c, 0x24, 0x08]));
        Assert.False(SwapChainMethods.IsDirectEntry([0xeb, 0x00, 0x90]));
        Assert.False(SwapChainMethods.IsDirectEntry([0xe9, 0x00, 0x00, 0x00, 0x00]));
        Assert.False(SwapChainMethods.IsDirectEntry([0xff, 0x25, 0x00, 0x00, 0x00, 0x00]));
    }
}
