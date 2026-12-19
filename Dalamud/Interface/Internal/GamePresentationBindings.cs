using System.Security.Cryptography;

using Dalamud.Game;

namespace Dalamud.Interface.Internal;

/// <summary>
/// Presentation bindings for the inspected Windows x64 client (2026.11.25.0000.0000).
/// Refuse an unknown calling convention, a different presentation region or a partial resize boundary.
/// </summary>
internal sealed unsafe class GamePresentationBindings
{
    // Through the indirect call at +0x1DF. All pacing paths converge on
    // self->DXGISwapChain->Present(interval, 0), with no intervening writes to the target.
    private const int PresentLength = 0x1E2;
    private const int ResizeLength = 0x374;
    private const string PresentHash = "07C07B7764AE69694115FCAFCCA0154A4A274C5A74AE89AEBDD58B415DD36377";
    private const string ResizeHash = "505F292A5797D47F13FE0E035804409205B79D895C0CE874179B91E3FA11351E";

    private readonly byte[] presentBody;

    private GamePresentationBindings(nint present, nint resize)
    {
        this.Present = present;
        this.Resize = resize;
        this.presentBody = this.ReadPresentBody().ToArray();
    }

    /// <summary>Gets the validated kernel Present entry point.</summary>
    internal nint Present { get; }

    /// <summary>Gets the game routine covering ResizeBuffers and texture reacquisition.</summary>
    internal nint Resize { get; }

    /// <summary>Verifies both unique bindings before installing either hook.</summary>
    /// <param name="scanner">The game module scanner.</param>
    /// <returns>The two validated entry points in the live image.</returns>
    internal static GamePresentationBindings Resolve(TargetSigScanner scanner)
    {
        var text = scanner.Module.BaseAddress + (nint)scanner.TextSectionOffset;
        var size = scanner.TextSectionSize;
        var call = Single(scanner.ScanAllText("E8 ?? ?? ?? ?? C6 46 79 00 EB 40"), "Present");
        var marker = Single(scanner.ScanAllText("48 8B F9 45 33 E4 48 8B 49 68 48 85 C9 74 28 48 8B 01"), "Resize");
        if (!Contains(text, size, call, 5) || *(byte*)call != 0xE8)
            throw new InvalidOperationException("The kernel Present call site changed.");

        var present = call + 5 + *(int*)(call + 1);
        var resize = marker - 0x2C;
        if (!Contains(text, size, present, PresentLength) || !Contains(text, size, resize, ResizeLength) ||
            !Matches(new ReadOnlySpan<byte>((void*)present, PresentLength), new ReadOnlySpan<byte>((void*)resize, ResizeLength)))
            throw new InvalidOperationException("Unverified game presentation or resize routine. Check the client version.");

        return new(present, resize);

        static bool Contains(nint start, int size, nint address, int length) =>
            address >= start && address - start <= size - length;
    }

    /// <summary>Requires unique binding evidence, including when signature caches are available.</summary>
    /// <param name="matches">All text matches.</param>
    /// <param name="name">Name of the binding.</param>
    /// <returns>The sole matching address.</returns>
    internal static nint Single(ReadOnlySpan<nint> matches, string name) =>
        matches is [var address] && address != 0
            ? address
            : throw new InvalidOperationException($"Expected one game {name} binding, found {matches.Length}.");

    /// <summary>Checks the exact inspected code before any mutation by the hook library.</summary>
    /// <param name="present">Game code through the DXGI dispatch.</param>
    /// <param name="resize">Game code including failure exits.</param>
    /// <returns>Whether both boundaries are recognized.</returns>
    internal static bool Matches(ReadOnlySpan<byte> present, ReadOnlySpan<byte> resize) =>
        present.Length == PresentLength && resize.Length == ResizeLength &&
        Convert.ToHexString(SHA256.HashData(present)) == PresentHash &&
        Convert.ToHexString(SHA256.HashData(resize)) == ResizeHash;

    /// <summary>Checks that the pacing and dispatch path still matches, including after chain replacement.</summary>
    /// <returns>False for an unknown or changed call, including a switch to Present1.</returns>
    internal bool HasFullFramePresent() => this.ReadPresentBody().SequenceEqual(this.presentBody);

    // The hook owns the entry prologue. Compare the remaining instructions in place without rescanning the image.
    private ReadOnlySpan<byte> ReadPresentBody() => new((void*)(this.Present + 0x20), PresentLength - 0x20);
}
