using System;
using System.Runtime.InteropServices;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Support;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class ReShadeModuleTests
{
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
