using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

using Dalamud.Game;

using Iced.Intel;

namespace Dalamud.Interface.Internal;

/// <summary>Resolves the game's presentation and resize entry points from the current client.</summary>
internal sealed unsafe class GamePresentationBindings
{
    // The hook owns the entry prologue. Monitor the remaining instructions for this session.
    private const int HookPrologue = 0x20;

    private readonly byte[] presentBody;

    private GamePresentationBindings(nint present, nint resize, ReadOnlySpan<byte> code)
    {
        this.Present = present;
        this.Resize = resize;
        this.presentBody = code[HookPrologue..].ToArray();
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
        if (!scanner.IsCopy)
            throw new InvalidOperationException("Game presentation requires the original game code.");

        var module = scanner.Module;
        var call = Single(scanner.ScanAllText("E8 ?? ?? ?? ?? C6 46 79 00 EB 40"), "Present");
        var marker = Single(scanner.ScanAllText("48 8B F9 45 33 E4 48 8B 49 68 48 85 C9 74 ?? 48 8B 01"), "Resize");
        using var pe = new PEReader((byte*)scanner.SearchBase, module.ModuleMemorySize, isLoadedImage: true);
        var directory = pe.PEHeaders.PEHeader!.ExceptionTableDirectory;
        var image = new ReadOnlySpan<byte>((void*)scanner.SearchBase, module.ModuleMemorySize);
        return Bind(
            module.BaseAddress, image, image.Slice(directory.RelativeVirtualAddress, directory.Size),
            (int)scanner.TextSectionOffset, scanner.TextSectionSize,
            checked((int)(call - module.BaseAddress)), checked((int)(marker - module.BaseAddress)));
    }

    /// <summary>Requires unique binding evidence, including when signature caches are available.</summary>
    /// <param name="matches">All text matches.</param>
    /// <param name="name">Name of the binding.</param>
    /// <returns>The sole matching address.</returns>
    internal static nint Single(ReadOnlySpan<nint> matches, string name) =>
        matches is [var address] && address != 0
            ? address
            : throw new InvalidOperationException($"Expected one game {name} binding, found {matches.Length}.");

    /// <summary>Checks the call sites and live code against this launch's unmodified image.</summary>
    /// <param name="module">Base address of the running client.</param>
    /// <param name="image">Original image in memory layout.</param>
    /// <param name="table">Windows x64 runtime function table.</param>
    /// <param name="text">Start of the code section relative to the module.</param>
    /// <param name="size">Code section size.</param>
    /// <param name="call">Relative address of the call to kernel Present.</param>
    /// <param name="marker">Relative address of the swap chain access inside resize.</param>
    /// <returns>The matching live entry points.</returns>
    internal static GamePresentationBindings Bind(
        nint module, ReadOnlySpan<byte> image, ReadOnlySpan<byte> table, int text, int size, int call, int marker)
    {
        var original = image.Slice(text, size);
        var live = new ReadOnlySpan<byte>((void*)(module + text), size);
        var site = original.Slice(call - text, 5);
        if (site[0] != 0xE8 || !site.SequenceEqual(live.Slice(call - text, site.Length)))
            throw new InvalidOperationException("The kernel Present call site changed.");

        var target = checked(call + 5 + BitConverter.ToInt32(site[1..]));
        var functions = MemoryMarshal.Cast<byte, RuntimeFunction>(table);
        var present = FindFunction(image, functions, target);
        var resize = FindFunction(image, functions, marker);
        if (present.Start != target || present == resize)
            throw new InvalidOperationException("Invalid game presentation entry points.");

        var code = original.Slice(target - text, present.End - target);
        if (!HasSinglePresent(code))
            throw new InvalidOperationException("Unrecognized game Present dispatch.");

        var body = original.Slice(resize.Start - text, resize.End - resize.Start);
        if (!CoversResize(body[(marker - resize.Start)..]))
            throw new InvalidOperationException("Unrecognized game resize boundary.");

        if (!code.SequenceEqual(live.Slice(target - text, code.Length)) ||
            !body.SequenceEqual(live.Slice(resize.Start - text, body.Length)))
            throw new InvalidOperationException("The game presentation or resize code changed before hook installation.");

        return new(module + target, module + resize.Start, code);
    }

    /// <summary>Checks that the pacing and dispatch path still matches, including after chain replacement.</summary>
    /// <returns>False if the code beyond the hook prologue has changed.</returns>
    internal bool HasFullFramePresent() =>
        new ReadOnlySpan<byte>((void*)(this.Present + HookPrologue), this.presentBody.Length).SequenceEqual(this.presentBody);

    private static bool HasSinglePresent(ReadOnlySpan<byte> code)
    {
        // self->DXGISwapChain->Present(interval, 0), using IDXGISwapChain slot 8.
        // Imports use RIP-relative calls. A second indirect dispatch could present a partial frame.
        ReadOnlySpan<byte> dispatch = [0x49, 0x8B, 0x4F, 0x68, 0x45, 0x33, 0xC0, 0x8B, 0xD7, 0x48, 0x8B, 0x01, 0xFF, 0x50, 0x40];
        var found = false;
        foreach (var instruction in Decoder.Create(64, code.ToArray()))
        {
            if (instruction.IsInvalid)
                return false;
            if (instruction.FlowControl is not (FlowControl.IndirectCall or FlowControl.IndirectBranch) || instruction.IsIPRelativeMemoryOperand)
                continue;

            var end = (int)instruction.NextIP;
            if (found || end < HookPrologue + dispatch.Length || !code[..end].EndsWith(dispatch))
                return false;
            found = true;
        }

        return found;
    }

    private static bool CoversResize(ReadOnlySpan<byte> code)
    {
        // The resize hook must cover both ResizeBuffers (slot 13) and GetBuffer(0, ...) (slot 9).
        ReadOnlySpan<byte> getBuffer = [0x33, 0xD2, 0x48, 0x8B, 0x01, 0xFF, 0x50, 0x48];
        var resized = false;
        foreach (var instruction in Decoder.Create(64, code.ToArray()))
        {
            if (instruction.IsInvalid)
                return false;
            if (instruction.FlowControl != FlowControl.IndirectCall || instruction.Op0Kind != OpKind.Memory ||
                instruction.MemoryBase != Register.RAX || instruction.MemoryIndex != Register.None)
                continue;

            if (instruction.MemoryDisplacement64 == 13 * sizeof(ulong))
                resized = true;
            else if (resized && code[..(int)instruction.NextIP].EndsWith(getBuffer))
                return true;
        }

        return false;
    }

    private static RuntimeFunction FindFunction(ReadOnlySpan<byte> image, ReadOnlySpan<RuntimeFunction> functions, int address)
    {
        for (var i = 0; i < functions.Length; i++)
        {
            var entry = functions[i];
            if (address < entry.Start || address >= entry.End)
                continue;

            // Never enter after the prologue, even if the resize signature is in a chained range.
            if (entry.Parent(image) is { } parent)
            {
                if (i == 0 || functions[i - 1] != parent || parent.End != entry.Start || parent.Parent(image) != null)
                    throw new InvalidOperationException("Unrecognized chained game function.");
                return parent with { End = entry.End };
            }

            // The compiler can also split Present between its entry point and its DXGI call.
            if (i + 1 < functions.Length)
            {
                var next = functions[i + 1];
                if (next.Start == entry.End && next.Parent(image) == entry)
                    return entry with { End = next.End };
            }

            return entry;
        }

        throw new InvalidOperationException("Missing game presentation function boundary.");
    }

    private readonly record struct RuntimeFunction(int Start, int End, int Unwind)
    {
        internal RuntimeFunction? Parent(ReadOnlySpan<byte> image)
        {
            // UNW_FLAG_CHAININFO stores the parent after the DWORD-aligned array of two-byte unwind codes.
            var info = image[this.Unwind..];
            if ((info[0] & 0x20) == 0)
                return null;

            var slots = (info[2] + 1) & ~1;
            return MemoryMarshal.Read<RuntimeFunction>(info[(4 + (slots * 2))..]);
        }
    }
}
