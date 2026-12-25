using System;
using System.Reflection;
using System.Runtime.InteropServices;

using Dalamud.Interface.Internal;

using Xunit;

namespace Dalamud.Test.Interface;

public class GamePresentationBindingTests
{
    [Theory]
    [InlineData("Present")]
    [InlineData("Resize")]
    public void GameBindingsRejectMissingAmbiguousAndModifiedCode(string name)
    {
        Assert.Throws<InvalidOperationException>(() => GamePresentationBindings.Single([], name));
        Assert.Throws<InvalidOperationException>(() => GamePresentationBindings.Single([0], name));
        Assert.Throws<InvalidOperationException>(() => GamePresentationBindings.Single([1, 2], name));
        Assert.Equal(7, GamePresentationBindings.Single([7], name));
        Assert.False(GamePresentationBindings.Matches(new byte[0x1e2], new byte[0x374]));
        Assert.False(GamePresentationBindings.Matches([], []));
    }

    [Fact]
    public void GamePresentationChangesRevokeFullFrameProof()
    {
        var function = Marshal.AllocHGlobal(0x1e2);
        try
        {
            // Model the unhooked body and the call through IDXGISwapChain slot 8.
            Marshal.Copy(new byte[0x1e2], 0, function, 0x1e2);
            Marshal.WriteByte(function, 0x1e1, 8 * 8);
            var bindings = (GamePresentationBindings)Activator.CreateInstance(
                typeof(GamePresentationBindings), BindingFlags.Instance | BindingFlags.NonPublic, null, [function, (nint)1], null)!;
            Marshal.WriteByte(function, 0, 0xe9); // Our hook owns the prologue.
            Assert.True(bindings.HasFullFramePresent());
            Marshal.WriteByte(function, 0x1e1, 0); // Changed dispatch, no coverage proof.
            Assert.False(bindings.HasFullFramePresent());
            Marshal.WriteByte(function, 0x1e1, 8 * 8);
            Marshal.WriteByte(function, 0x90, 0x74); // The call site alone cannot authorize the path.
            Assert.False(bindings.HasFullFramePresent());
        }
        finally
        {
            Marshal.FreeHGlobal(function);
        }
    }
}
