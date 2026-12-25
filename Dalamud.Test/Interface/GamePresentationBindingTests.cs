using System;
using System.Runtime.InteropServices;

using Dalamud.Interface.Internal;

using Xunit;

namespace Dalamud.Test.Interface;

public class GamePresentationBindingTests
{
    private const int Call = 0x10;
    private const int Present = 0x40;
    private const int Resize = 0x100;
    private const int Marker = Resize + 0x38;

    [Theory]
    [InlineData(0x7F, "49 7F")]
    [InlineData(0x80, "89 80 00 00 00")]
    [InlineData(0x108, "89 08 01 00 00")]
    public void ResizeSignatureUsesSignedDisplacements(int offset, string address)
    {
        Assert.Contains($"48 8B {address} 48 85 C9", GamePresentationBindings.ResizeSignature(offset));
    }

    [Theory]
    [InlineData("Present")]
    [InlineData("Resize")]
    public void GameBindingsRejectMissingAndAmbiguousMatches(string name)
    {
        Assert.Throws<InvalidOperationException>(() => GamePresentationBindings.Single([], name));
        Assert.Throws<InvalidOperationException>(() => GamePresentationBindings.Single([0], name));
        Assert.Throws<InvalidOperationException>(() => GamePresentationBindings.Single([1, 2], name));
        Assert.Equal(7, GamePresentationBindings.Single([7], name));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(19, true)]
    public void CurrentClientCanMoveDispatchAndChangeUnrelatedInstructions(int padding, bool split)
    {
        var image = CreateImage(padding);
        image[Present + 0x28] = padding == 0 ? (byte)0x90 : (byte)0x91;
        using var client = new Client(image);
        var bindings = client.Bind(split);
        Assert.Equal(client.Address + Present, bindings.Present);
        Assert.Equal(client.Address + Resize, bindings.Resize);
        Marshal.WriteByte(bindings.Present, 0, 0xe9); // Our hook owns the prologue.
        Assert.True(bindings.HasFullFramePresent());
        Marshal.WriteByte(bindings.Present, 0x40 + padding + 14, 0); // Changed dispatch.
        Assert.False(bindings.HasFullFramePresent());
        Marshal.WriteByte(bindings.Present, 0x40 + padding + 14, 0x40);
        Marshal.WriteByte(bindings.Present, 0x28, 0x74); // Changed pacing path.
        Assert.False(bindings.HasFullFramePresent());
    }

    [Theory]
    [InlineData(Present + 0x40 + 5, "31C0")] // xor r8d,r8d
    [InlineData(Present + 0x40 + 7, "89FA")] // mov edx,edi
    [InlineData(Marker + 1, "89CF")] // mov rdi,rcx
    [InlineData(Marker + 4, "31E4")] // xor r12d,r12d
    [InlineData(Marker + 0x40, "31D2")] // xor edx,edx
    [InlineData(Present + 0x40 + 12, "FF9040000000")] // Same slot with a wider displacement.
    public void EquivalentEncodingsPreserveTheDispatch(int offset, string encoding)
    {
        var image = CreateImage();
        Convert.FromHexString(encoding).CopyTo(image, offset);
        using var client = new Client(image);
        Assert.True(client.Bind().HasFullFramePresent());
    }

    [Theory]
    [InlineData(Present + 0x40 + 5, "31C8")] // Flags depend on another register.
    [InlineData(Present + 0x40 + 7, "89FE")] // Interval written to the wrong register.
    [InlineData(Present + 0x40 + 9, "488B02")] // Table read from the wrong object.
    [InlineData(Present + 0x40 + 12, "FF6040")] // Jump instead of call.
    [InlineData(Marker + 1, "89F9")] // Wrong destination for the swap chain.
    [InlineData(Marker + 4, "09E4")] // Does not clear r12d.
    [InlineData(Marker + 0x40, "31CA")] // Nonzero buffer index possible.
    [InlineData(Marker + 0x40 + 2, "488B02")] // GetBuffer on a different table.
    public void ChangedOperandsDoNotQualify(int offset, string encoding)
    {
        var image = CreateImage();
        Convert.FromHexString(encoding).CopyTo(image, offset);
        using var client = new Client(image);
        Assert.Throws<InvalidOperationException>(() => client.Bind());
    }

    [Theory]
    [InlineData(Call + 1)]
    [InlineData(Present)]
    [InlineData(Present + 0x32)]
    [InlineData(Resize)]
    [InlineData(Resize + 0x90)]
    public void RejectsChangesBetweenDiskAndLiveCode(int offset)
    {
        using var client = new Client(CreateImage());
        Marshal.WriteByte(client.Address, offset, 0xCC);
        Assert.Throws<InvalidOperationException>(() => client.Bind());
    }

    [Theory]
    [InlineData(Call + 1)] // Call into the middle of Present.
    [InlineData(Present + 0x40 + 6)] // Nonzero flags.
    [InlineData(Present + 0x40 + 14)] // Different Present slot.
    [InlineData(Marker + 0x20 + 2)] // Missing ResizeBuffers.
    [InlineData(Marker + 0x40 + 7)] // Missing GetBuffer.
    [InlineData(0x200)] // Adjacent function without chained unwind information.
    [InlineData(0x208)] // Chained to a different function.
    public void RejectsIncompatibleClientEvenWhenLiveCodeMatches(int offset)
    {
        var image = CreateImage();
        image[offset] ^= offset == 0x200 ? (byte)0x20 : (byte)1;

        using var client = new Client(image);
        Assert.Throws<InvalidOperationException>(() => client.Bind());
    }

    [Theory]
    [InlineData("FF5040")] // A second call through the Present slot.
    [InlineData("FF90B0000000")] // IDXGISwapChain1::Present1.
    public void RejectsAnotherPresentationPath(string alternate)
    {
        var image = CreateImage();
        Convert.FromHexString(alternate).CopyTo(image, Present + 0x80);
        using var client = new Client(image);
        Assert.Throws<InvalidOperationException>(() => client.Bind());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PresentCanDispatchInAThirdContiguousRange(bool nested)
    {
        var image = CreateImage(0x38);
        using var client = new Client(image);
        Assert.True(client.BindThirdRange(nested).HasFullFramePresent());
    }

    [Fact]
    public void MonitorTheGetDescPathInAThirdRange()
    {
        var image = CreateImage();
        Convert.FromHexString("498B4F688BDA488D542430C1EB05488B01FF5060").CopyTo(image, Present + 0x80);
        using var client = new Client(image);
        var bindings = client.BindThirdRange();
        Assert.True(bindings.HasFullFramePresent());
        Marshal.WriteByte(bindings.Present, 0x93, 0x40);
        Assert.False(bindings.HasFullFramePresent());
        Assert.Throws<InvalidOperationException>(() => client.BindThirdRange());
    }

    [Theory]
    [InlineData("498B4F68488D542430488B01FF5040")] // Second Present.
    [InlineData("498B4F68488D542430488B01FF5068")] // ResizeBuffers.
    [InlineData("498B4F60488D542430488B01FF5060")] // Different swap chain field.
    [InlineData("498B4F68488D5424308BCA488B01FF5060")] // Overwrite ECX.
    [InlineData("498B4F68488D54243031D2488B01FF5060")] // Overwrite EDX.
    [InlineData("498B4F68488D542430EB00488B01FF5060")] // Cross a control transfer.
    public void RejectUnverifiedDispatchInAThirdRange(string operation)
    {
        var image = CreateImage();
        Convert.FromHexString(operation).CopyTo(image, Present + 0x80);
        using var client = new Client(image);
        Assert.Throws<InvalidOperationException>(() => client.BindThirdRange());
    }

    [Fact]
    public void NestedResizeMarkerRequiresAnUnbrokenChainToThePrimary()
    {
        var image = CreateImage();
        int[] table = [Present, 0xE0, 0x220, Resize, Resize + 0x10, 0x240,
                       Resize + 0x10, Resize + 0x30, 0x250, Resize + 0x30, 0x1F0, 0x270];
        image[0x250] = image[0x270] = 0x21;
        MemoryMarshal.AsBytes(table.AsSpan(3, 3)).CopyTo(image.AsSpan(0x254));
        MemoryMarshal.AsBytes(table.AsSpan(6, 3)).CopyTo(image.AsSpan(0x274));
        using var client = new Client(image);
        Assert.Equal(client.Address + Resize, client.Bind(table).Resize);
        image[0x27C] ^= 1; // Parent bounds match but its unwind record differs.
        Assert.Throws<InvalidOperationException>(() => client.Bind(table));
    }

    [Fact]
    public void ResizeSlotBytesInsideAnImmediateAreNotACall()
    {
        var image = CreateImage();
        image[Marker + 0x20 - 1] = 0xB8; // mov eax, imm32
        using var client = new Client(image);
        Assert.Throws<InvalidOperationException>(() => client.Bind());
    }

    [Fact]
    public void ResizeMarkerInChainedRangeRequiresThePrimaryEntry()
    {
        var image = CreateImage();
        int[] primary = [Resize, Resize + 0x30, 0x240];
        image[0x250] = 0x21;
        MemoryMarshal.AsBytes(primary.AsSpan()).CopyTo(image.AsSpan(0x254));
        using var client = new Client(image);
        Assert.Equal(client.Address + Resize, client.Bind(splitResize: true).Resize);
        image[0x254] ^= 1;
        Assert.Throws<InvalidOperationException>(() => client.Bind(splitResize: true));
    }

    private static byte[] CreateImage(int padding = 0)
    {
        var image = new byte[0x300];
        image.AsSpan(Present, 0x1F0 - Present).Fill(0x90);
        image[Call] = 0xE8;
        BitConverter.GetBytes(Present - Call - 5).CopyTo(image, Call + 1);
        byte[] dispatch = [0x49, 0x8B, 0x4F, 0x68, 0x45, 0x33, 0xC0, 0x8B, 0xD7, 0x48, 0x8B, 0x01, 0xFF, 0x50, 0x40];
        dispatch.CopyTo(image, Present + 0x40 + padding);
        new byte[] { 0x48, 0x8B, 0xF9, 0x45, 0x33, 0xE4 }.CopyTo(image, Marker);
        new byte[] { 0xFF, 0x50, 0x68 }.CopyTo(image, Marker + 0x20);
        new byte[] { 0x33, 0xD2, 0x48, 0x8B, 0x01, 0xFF, 0x50, 0x48 }.CopyTo(image, Marker + 0x40);

        // Chained unwind record with one unwind code and one alignment slot.
        image[0x200] = 0x21;
        image[0x202] = 1;
        int[] parent = [Present, Present + 0x30, 0x220];
        MemoryMarshal.AsBytes(parent.AsSpan()).CopyTo(image.AsSpan(0x208));
        return image;
    }

    private sealed class Client(byte[] image) : IDisposable
    {
        private readonly GCHandle live = GCHandle.Alloc(image.Clone(), GCHandleType.Pinned);

        internal nint Address => this.live.AddrOfPinnedObject();

        public void Dispose() => this.live.Free();

        internal GamePresentationBindings Bind(bool split = true, bool splitResize = false)
        {
            int[] present = split ? [Present, Present + 0x30, 0x220, Present + 0x30, 0xE0, 0x200] : [Present, 0xE0, 0x220];
            int[] resize = splitResize ? [Resize, Resize + 0x30, 0x240, Resize + 0x30, 0x1F0, 0x250] : [Resize, 0x1F0, 0x240];
            return this.Bind([.. present, .. resize]);
        }

        internal GamePresentationBindings BindThirdRange(bool nested = false)
        {
            int[] table = [Present, Present + 0x30, 0x220, Present + 0x30, Present + 0x70, 0x200,
                           Present + 0x70, 0xE0, 0x270, Resize, 0x1F0, 0x240];
            image[0x270] = 0x21;
            MemoryMarshal.AsBytes(table.AsSpan(nested ? 3 : 0, 3)).CopyTo(image.AsSpan(0x274));
            return this.Bind(table);
        }

        internal GamePresentationBindings Bind(int[] table) =>
            GamePresentationBindings.Bind(this.Address, image, MemoryMarshal.AsBytes(table.AsSpan()), 0, 0x200, Call, Marker);
    }
}
