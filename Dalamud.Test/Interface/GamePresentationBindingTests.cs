using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Dalamud.Interface.Internal;
using Dalamud.Utility;

using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class GamePresentationBindingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameSetupSamplesLiveFieldsOncePerTickUntilReadyOrShutdown(bool unload)
    {
        using var hooks = new InterfaceShutdownTests.ShutdownFixture();
        var sample = typeof(SwapChainHelper).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(m => m.Name == "GetGameTarget" && m.GetParameters().Length == 1);
        var calls = 0;
        nint live = 0;
        (nint, nint, nint) Current()
        {
            calls++;
            return ((nint, nint, nint))sample.Invoke(null, [live])!;
        }

        hooks.SetField("getGameTarget", (Func<(nint, nint, nint)>)Current);
        using var dxgi = new BackendConstructionTests.NativeComObject(18);
        var tick = hooks.BindDetour<Func<ComPtr<IDXGISwapChain>>>("TryStartGameSetup");

        // Some compilers require an unsafe context for nameof on pointer fields.
        var swapChainOffset = (int)Marshal.OffsetOf<Device>("SwapChain");
        var dxgiSwapChainOffset = (int)Marshal.OffsetOf<SwapChain>("DXGISwapChain");
        var backBufferOffset = (int)Marshal.OffsetOf<SwapChain>("BackBuffer");
        var textureOffset = (int)Marshal.OffsetOf<Texture>("D3D11Texture2D");
        var device = Marshal.AllocHGlobal(Marshal.SizeOf<Device>());
        var chain = Marshal.AllocHGlobal(Marshal.SizeOf<SwapChain>());
        var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<Texture>());
        try
        {
            Marshal.WriteIntPtr(device, swapChainOffset, 0);
            Marshal.WriteIntPtr(chain, dxgiSwapChainOffset, 0);
            Marshal.WriteIntPtr(chain, backBufferOffset, 0);
            Marshal.WriteIntPtr(buffer, textureOffset, 0);
            Assert.True(tick().IsEmpty());
            live = device;
            Assert.True(tick().IsEmpty());
            Marshal.WriteIntPtr(device, swapChainOffset, chain);
            Assert.True(tick().IsEmpty());
            Marshal.WriteIntPtr(chain, dxgiSwapChainOffset, dxgi.Address);
            // Standalone resize still needs the chain identity after the game drops its texture.
            Assert.Equal((chain, dxgi.Address, (nint)0), ((nint, nint, nint))sample.Invoke(null, [live])!);
            Assert.True(tick().IsEmpty());
            Marshal.WriteIntPtr(chain, backBufferOffset, buffer);
            Assert.Equal((chain, dxgi.Address, (nint)0), ((nint, nint, nint))sample.Invoke(null, [live])!);
            Assert.True(tick().IsEmpty());
            Assert.Equal(5, calls);
            if (unload)
                await hooks.ClearHooks();

            Marshal.WriteIntPtr(buffer, textureOffset, 2);
            using (var retained = tick())
            {
                live = 0; // The game can lose or replace the chain during font setup.
                Assert.Equal(unload, retained.IsEmpty());
                Assert.Equal(unload ? 1 : 2, dxgi.ReferenceCount);
                Assert.True(tick().IsEmpty());
            }

            Assert.Equal(1, dxgi.ReferenceCount);
            Assert.Equal(unload ? 5 : 6, calls);
            Assert.Null(hooks.Manager.Backend);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(chain);
            Marshal.FreeHGlobal(device);
        }
    }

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
