using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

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
            Assert.Equal(nvidia ? SwapChainOrder.ReShadeAboveNvPresent : SwapChainOrder.ReShadeAboveSystem, result.Order);
            Assert.Equal(nvidia ? NvPresentDetector.DetectionResult.Detected : NvPresentDetector.DetectionResult.NotDetected, result.NvPresent);
            Assert.True(result.ReShadeRecognized);
            Assert.Equal(1, result.TraversalDepth);
            Assert.Equal(!nvidia, result.DisplayMethodsVerified);
            Assert.Equal(proxy.GetSlot(8), result.GameMethods.Present);
            Assert.Equal(proxy.GetSlot(13), result.GameMethods.ResizeBuffers);
            Assert.Equal(("ReShade", "ReShade"), result.GameOwners);
            Assert.Equal(nvidia ? null : "dxgi.dll", result.SystemOwners.Present);
            Assert.Equal(nvidia ? null : "dxgi.dll", result.SystemOwners.ResizeBuffers);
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
    public void NvidiaOutsideReShadeNeverQueriesItsInnerChain()
    {
        using var proxy = new SwapChainProxyFixture(0);
        using var nvidia = new SwapChainProxyFixture(proxy.Address);
        nvidia.SetSlot(12, 0); // Detection must not depend on GetDesc.
        using var result = SwapChainInspection.Inspect(nvidia.Address, ReShade, (_, _) => (Nvidia, @"C:\Graphics\NVPRESENT64.DLL"));
        Assert.Equal(SwapChainOrder.NvPresent, result.Order);
        Assert.Equal(NvPresentDetector.DetectionResult.Detected, result.NvPresent);
        Assert.False(result.ReShadeRecognized);
        Assert.False(result.GameMethods.Verified);
        Assert.False(result.TerminalMethods.Verified);
        Assert.Null(result.GameOwners.Present);
        Assert.Null(result.GameOwners.ResizeBuffers);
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
        Assert.Equal(SwapChainOrder.Unknown, result.Order);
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
        Assert.Equal(SwapChainOrder.Unknown, result.Order);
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
        Assert.True(result.ReShadeRecognized);
        Assert.Equal(SwapChainOrder.Unknown, result.Order);
        Assert.False(result.GameMethods.Verified);
        Assert.False(result.TerminalMethods.Verified);
        Assert.Equal(("NvPresent64.dll", "ReShade"), result.GameOwners);
        Assert.Equal(0, terminal.Queries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public void AbsentOrMismatchedModuleCannotProbeTheChain(int module)
    {
        using var proxy = new SwapChainProxyFixture(0);
        using var result = SwapChainInspection.Inspect(proxy.Address, module, proxy.Resolve);
        Assert.Equal(SwapChainOrder.Unknown, result.Order);
        Assert.False(result.ReShadeRecognized);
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

        Assert.Equal(SwapChainOrder.Unknown, result.Order);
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
        Assert.True(result.ReShadeRecognized);
        Assert.Equal(0, result.TraversalDepth);
        Assert.Equal(1, terminal.ReferenceCount);
        Assert.Equal(SwapChainOrder.Unknown, result.Order);
        Assert.False(result.DisplayMethodsVerified);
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

        Assert.Equal(SwapChainOrder.Unknown, result.Order);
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
                Assert.Equal(SwapChainOrder.Unknown, result.Order);
                Assert.False(result.DisplayMethodsVerified);
                Assert.Contains(count > 64 ? "limit" : "Cycle", result.Reason);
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
        Assert.Equal(SwapChainOrder.Unknown, invalid.Order);
        using var proxy = new SwapChainProxyFixture(0);
        proxy.SetSlot(17, 0);
        using var noTable = proxy.Inspect();
        Assert.Equal(0, proxy.Queries);
        Assert.Equal(SwapChainOrder.Unknown, noTable.Order);
        Assert.Equal(NvPresentDetector.DetectionResult.Unknown, noTable.NvPresent);
    }

    [Fact]
    public void InlineHookCannotFollowAnEntryJumpEvenWithinTheSameModule()
    {
        // The immediate operand starts with a short jump to two NOPs. Inspect it without executing it.
        using var module = new NativeModuleFixture(["Entry"], null, returnValue: unchecked((int)0x909000EB));
        Assert.True(SwapChainMethods.IsDirect(module.Address));
        Assert.False(SwapChainMethods.IsDirect(module.Address + 1));
    }

    [Fact]
    public void LiveModuleReferenceOutlastsFailedProxyRecognition()
    {
        // Every export is a Windows x64 stub returning zero, including a null QI response.
        // Slot ownership alone therefore cannot establish a ReShade proxy.
        using var module = new NativeModuleFixture(["Present", "Other"], null, returnValue: 0);
        using var fixture = new SwapChainProxyFixture(0);
        for (var slot = 0; slot < 18; ++slot)
            fixture.SetSlot(slot, NativeLibrary.GetExport(module.Handle, slot == 8 ? "Present" : "Other"));

        using (var result = SwapChainInspection.Inspect(fixture.Address, module.Handle, null))
        {
            Assert.Equal(SwapChainOrder.Unknown, result.Order);
            Assert.False(result.ReShadeRecognized);
            Assert.False(result.DisplayMethodsVerified);
            module.ReleaseOriginalReference();
            Assert.True(module.IsLoaded);
        }

        Assert.False(module.IsLoaded);
    }
}
