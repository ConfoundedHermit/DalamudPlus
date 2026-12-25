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
            int[] table = [.. present, .. resize];
            return GamePresentationBindings.Bind(this.Address, image, MemoryMarshal.AsBytes(table.AsSpan()), 0, 0x200, Call, Marker);
        }
    }
}
