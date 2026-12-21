using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

using Dalamud.Interface.ImGuiBackend.Helpers;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Support;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class ReShadeModuleTests
{
    private static readonly string[] GraphicsExports =
    [
        "CreateDXGIFactory", "D2D1CreateDevice", "D3D10CreateDevice", "D3D11CreateDevice",
        "D3D12CreateDevice", "glBegin", "vkCreateDevice",
    ];

    public static TheoryData<string> MissingGraphicsExports => new(GraphicsExports);

    [Fact]
    public void StartupMissDoesNotFreezeDiscoveryAndAnUnknownBinaryCannotRegister()
    {
        using var early = ReShadeModule.Discover();
        Assert.Equal(0, early.Candidates);

        // Even matching exports that return success and plausible metadata cannot authorize calls.
        using var fixture = new NativeModuleFixture(
            ["ReShadeRegisterAddon", "ReShadeRegisterEventForAddon", "ReShadeVersion"], "ReShade", returnValue: 1);
        using var later = ReShadeModule.Discover();
        Assert.Equal(1, later.Candidates);
        Assert.Equal(fixture.Handle, later.Handle);
        Assert.Equal(NativeLibrary.GetExport(fixture.Handle, "ReShadeRegisterAddon"), later.RegisterAddon);
        Assert.Equal(NativeLibrary.GetExport(fixture.Handle, "ReShadeRegisterEventForAddon"), later.RegisterEventForAddon);
        Assert.Null(later.Build);
        Assert.Equal(0, later.LegacyAddress());
        var window = new RejectCalls();
        Assert.False(ReShadeAddonInterface.TryRegisterAtStartup(later, ReShadeHandlingMode.Default, window));
        Assert.Equal(0, window.Calls);

        fixture.ReleaseOriginalReference();
        Assert.True(fixture.IsLoaded);
        later.Dispose();
        Assert.False(fixture.IsLoaded);
        Assert.Equal(0, later.Handle);
        Assert.Equal(0, later.RegisterAddon);
        Assert.Equal(0, later.RegisterEventForAddon);
    }

    [Fact]
    public void ConflictingAndPartialExportsCannotBeCombinedAcrossModules()
    {
        using var first = new NativeModuleFixture(["ReShadeRegisterAddon"], null);
        using var second = new NativeModuleFixture(["ReShadeRegisterEventForAddon"], null);
        using var ambiguous = ReShadeModule.Inspect([0, first.Address, first.Handle, second.Handle]);
        Assert.Equal(2, ambiguous.Candidates);
        Assert.Null(ambiguous.Build);
        Assert.Equal(0, ambiguous.Handle);
        Assert.Equal(0, ambiguous.RegisterAddon);
        Assert.Equal(0, ambiguous.RegisterEventForAddon);
        first.ReleaseOriginalReference();
        second.ReleaseOriginalReference();
        Assert.False(first.IsLoaded || second.IsLoaded);
    }

    [Fact]
    public void SameAddressReloadCannotReuseOldExportsAfterAnIndependentModuleRead()
    {
        using var fixture = new NativeModuleFixture(["ReShadeRegisterAddon"], null);
        using var original = ReShadeModule.Inspect([fixture.Handle]);
        fixture.ReleaseOriginalReference();
        var address = original.Handle;
        original.Dispose();
        Assert.False(fixture.IsLoaded);
        using var replacement = new NativeModuleFixture(["ReShadeVersion"], null, preferredBase: address);
        using var otherReader = ReShadeModule.Discover();
        using var current = ReShadeModule.Discover();
        Assert.Equal(address, replacement.Handle);
        Assert.Equal(replacement.Handle, current.Handle);
        Assert.Null(current.Build);
        Assert.Equal(0, current.RegisterAddon);
        Assert.Equal(0, current.RegisterEventForAddon);
        Assert.Equal(0, original.Handle);
    }

    [Fact]
    public void ExportLookupRetainsTheOwnerAndRequiresATerminator()
    {
        using var fixture = new NativeModuleFixture(["ReShadeRegisterAddon"], null);
        using var reference = ModuleReference.FromAddress(fixture.Address)!;
        fixture.ReleaseOriginalReference();
        Assert.True(fixture.IsLoaded);
        Assert.Equal(0, reference.GetExport("ReShadeRegisterAddon"u8));
        Assert.Equal(fixture.Address, reference.GetExport("ReShadeRegisterAddon\0"u8));
        reference.Dispose();
        Assert.Throws<ObjectDisposedException>(() => reference.GetExport("ReShadeRegisterAddon\0"u8));
        Assert.False(fixture.IsLoaded);
    }

    [Theory]
    [InlineData("Renamed ReShade proxy", true)]
    [InlineData("GShade 1.0", true)]
    [InlineData("reshade", false)]
    [InlineData("gshade", false)]
    [InlineData("Ordinary graphics proxy", false)]
    [InlineData(null, false)]
    public void SecondaryProxyRecognitionUsesTheDescriptionIndependentOfFileName(string? description, bool expected)
    {
        using var fixture = new NativeModuleFixture(GraphicsExports, description);
        Assert.Equal("module-proxy.dll", Path.GetFileName(fixture.FileName));
        Assert.Equal(expected, IsSecondaryProxy(fixture.Address));
        fixture.ReleaseOriginalReference();
        Assert.False(fixture.IsLoaded);
    }

    [Theory]
    [MemberData(nameof(MissingGraphicsExports))]
    public void SecondaryProxyRequiresEveryGraphicsExport(string missing)
    {
        using var fixture = new NativeModuleFixture(GraphicsExports.Where(name => name != missing), "ReShade");
        Assert.False(IsSecondaryProxy(fixture.Address));
        fixture.ReleaseOriginalReference();
        Assert.False(fixture.IsLoaded);
    }

    [Fact]
    public void SecondaryProxyReusesMetadataOnlyWhileHoldingTheOwner()
    {
        using var fixture = new NativeModuleFixture(GraphicsExports, "ReShade");
        using var proxy = new SwapChainProxyFixture(0);
        for (var slot = 0; slot < 3; slot++)
            proxy.SetSlot(slot, fixture.Address);

        using (var inspection = new ReShadePeeler.ProxyInspection())
        {
            Assert.True(inspection.IsProxy(proxy.Address));

            // Different methods from this module should still match after its original path disappears.
            File.Move(fixture.FileName, fixture.FileName + ".moved");
            for (var slot = 0; slot < 3; slot++)
                proxy.SetSlot(slot, NativeLibrary.GetExport(fixture.Handle, GraphicsExports[slot + 1]));

            fixture.ReleaseOriginalReference();
            Assert.True(fixture.IsLoaded);
            Assert.True(inspection.IsProxy(proxy.Address));
            Assert.False(IsSecondaryProxy(fixture.Address));
        }

        Assert.False(fixture.IsLoaded);
    }

    [Fact]
    public void SecondaryProxyClassificationDoesNotSurviveAddressReuse()
    {
        using var original = new NativeModuleFixture(GraphicsExports, "ReShade");
        Assert.True(IsSecondaryProxy(original.Address));
        original.ReleaseOriginalReference();
        Assert.False(original.IsLoaded);

        using var replacement = new NativeModuleFixture(GraphicsExports, "Ordinary proxy", preferredBase: original.Handle);
        Assert.Equal(original.Address, replacement.Address);
        Assert.False(IsSecondaryProxy(replacement.Address));
        replacement.ReleaseOriginalReference();
        Assert.False(replacement.IsLoaded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void EverySecondaryProxySlotNeedsAnExecutableMethodFromARecognizedOwner(int slot)
    {
        using var fixture = new NativeModuleFixture(GraphicsExports, "GShade");
        using var proxy = new SwapChainProxyFixture(0);
        var callback = proxy.GetSlot(1);
        for (var i = 0; i < 3; i++)
            proxy.SetSlot(i, NativeLibrary.GetExport(fixture.Handle, GraphicsExports[i]));

        var dxgi = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "dxgi.dll"));
        try
        {
            using var inspection = new ReShadePeeler.ProxyInspection();
            Assert.True(inspection.IsProxy(proxy.Address));

            proxy.SetSlot(slot, fixture.Handle); // Non-executable header of an already recognized module.
            Assert.False(inspection.IsProxy(proxy.Address));
            proxy.SetSlot(slot, callback); // Managed callback with no proxy module.
            Assert.False(inspection.IsProxy(proxy.Address));
            proxy.SetSlot(slot, NativeLibrary.GetExport(dxgi, "CreateDXGIFactory"));
            Assert.False(inspection.IsProxy(proxy.Address));
        }
        finally
        {
            NativeLibrary.Free(dxgi);
        }
    }

    private static bool IsSecondaryProxy(nint method)
    {
        using var proxy = new SwapChainProxyFixture(0);
        for (var slot = 0; slot < 3; slot++)
            proxy.SetSlot(slot, method);

        using var inspection = new ReShadePeeler.ProxyInspection();
        return inspection.IsProxy(proxy.Address);
    }

    private sealed class RejectCalls : ReShadeAddonInterface.IRegistrationWindow
    {
        internal int Calls { get; private set; }

        public IDisposable? TryEnter(nint module, uint apiVersion)
        {
            ++this.Calls;
            return null;
        }
    }
}
