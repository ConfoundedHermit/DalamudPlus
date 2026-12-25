using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

using Dalamud.Game;

using Iced.Intel;

using KernelSwapChain = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.SwapChain;

namespace Dalamud.Interface.Internal;

/// <summary>Resolves the game's presentation and resize entry points from the current client.</summary>
internal sealed unsafe class GamePresentationBindings
{
    // The hook owns the entry prologue. Monitor the remaining instructions for this session.
    private const int HookPrologue = 0x20;

    private static readonly int DxgiOffset = (int)Marshal.OffsetOf<KernelSwapChain>(nameof(KernelSwapChain.DXGISwapChain));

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
        var call = Single(scanner.ScanAllText("E8 ?? ?? ?? ?? C6 46 79 00 EB"), "Present");
        var marker = Single(scanner.ScanAllText(ResizeSignature(DxgiOffset)), "Resize");
        using var pe = new PEReader((byte*)scanner.SearchBase, module.ModuleMemorySize, isLoadedImage: true);
        var directory = pe.PEHeaders.PEHeader!.ExceptionTableDirectory;
        var image = new ReadOnlySpan<byte>((void*)scanner.SearchBase, module.ModuleMemorySize);
        return Bind(
            module.BaseAddress, image, image.Slice(directory.RelativeVirtualAddress, directory.Size),
            (int)scanner.TextSectionOffset, scanner.TextSectionSize,
            checked((int)(call - module.BaseAddress)), checked((int)(marker - module.BaseAddress)));
    }

    /// <summary>Builds the resize signature for the current swap chain layout.</summary>
    /// <param name="offset">Offset of the DXGI pointer in the game swap chain.</param>
    /// <returns>The signature with a signed byte or a four-byte displacement.</returns>
    internal static string ResizeSignature(int offset)
    {
        var address = offset <= sbyte.MaxValue
                          ? $"49 {offset:X2}"
                          : "89 " + BitConverter.ToString(BitConverter.GetBytes(offset)).Replace('-', ' ');
        return $"48 ?? ?? 45 ?? E4 48 8B {address} 48 85 C9 74 ?? 48 8B 01";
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
        // Imports use RIP-relative calls. Only a verified GetDesc may follow the single Present.
        Instruction chain = default, flags = default, interval = default, table = default;
        var found = false;
        var blockStart = 0;
        foreach (var instruction in Decoder.Create(64, code.ToArray()))
        {
            if (instruction.IsInvalid)
                return false;
            if (instruction.FlowControl is FlowControl.IndirectCall or FlowControl.IndirectBranch && !instruction.IsIPRelativeMemoryOperand)
            {
                if (!LoadsPointer(table, Register.RAX, Register.RCX, 0))
                    return false;

                if (found)
                {
                    if (!CallsSlot(instruction, 12) || !HasGetDescArguments(code[blockStart..(int)instruction.IP]))
                        return false;
                }
                else if (chain.IP < HookPrologue || !LoadsPointer(chain, Register.RCX, Register.R15, DxgiOffset) ||
                         !UsesRegisters(flags, Mnemonic.Xor, Register.R8D, Register.R8D) ||
                         !UsesRegisters(interval, Mnemonic.Mov, Register.EDX, Register.EDI) || !CallsSlot(instruction, 8))
                {
                    return false;
                }

                found = true;
            }

            if (instruction.FlowControl != FlowControl.Next)
                blockStart = (int)instruction.NextIP;

            chain = flags;
            flags = interval;
            interval = table;
            table = instruction;
        }

        return found;
    }

    private static bool HasGetDescArguments(ReadOnlySpan<byte> block)
    {
        // The occlusion path queries the same swap chain with a stack-local DXGI_SWAP_CHAIN_DESC.
        // Independent arithmetic may be interleaved, but a write to either argument invalidates it.
        var info = new InstructionInfoFactory();
        var chain = false;
        var output = false;
        foreach (var op in Decoder.Create(64, block.ToArray()))
        {
            foreach (var use in info.GetInfo(op).GetUsedRegisters())
            {
                if (use.Access is OpAccess.Read or OpAccess.CondRead)
                    continue;

                if (use.Register.GetFullRegister() == Register.RCX)
                    chain = false;
                if (use.Register.GetFullRegister() == Register.RDX)
                    output = false;
            }

            chain |= LoadsPointer(op, Register.RCX, Register.R15, DxgiOffset);
            output |= op.Code == Code.Lea_r64_m && op.Op0Register == Register.RDX &&
                      op.MemoryBase == Register.RSP && op.MemoryIndex == Register.None;
        }

        return chain && output;
    }

    private static bool CoversResize(ReadOnlySpan<byte> code)
    {
        // Verify both register operations left open by the resize signature.
        var decoder = Decoder.Create(64, code.ToArray());
        if (!UsesRegisters(decoder.Decode(), Mnemonic.Mov, Register.RDI, Register.RCX) ||
            !UsesRegisters(decoder.Decode(), Mnemonic.Xor, Register.R12D, Register.R12D))
            return false;

        // The resize hook must cover both ResizeBuffers (slot 13) and GetBuffer(0, ...) (slot 9).
        Instruction index = default, table = default;
        var resized = false;
        foreach (var instruction in decoder)
        {
            if (instruction.IsInvalid)
                return false;
            if (CallsSlot(instruction, 13))
                resized = true;
            else if (resized && CallsSlot(instruction, 9) && LoadsPointer(table, Register.RAX, Register.RCX, 0) &&
                     UsesRegisters(index, Mnemonic.Xor, Register.EDX, Register.EDX))
                return true;

            index = table;
            table = instruction;
        }

        return false;
    }

    // Compare decoded operands so equivalent encodings of the same operation are interchangeable.
    private static bool UsesRegisters(in Instruction op, Mnemonic mnemonic, Register destination, Register source) =>
        op.Mnemonic == mnemonic && op.Op0Kind == OpKind.Register && op.Op0Register == destination &&
        op.Op1Kind == OpKind.Register && op.Op1Register == source;

    private static bool LoadsPointer(in Instruction op, Register destination, Register source, int offset) =>
        op.Code == Code.Mov_r64_rm64 && op.Op0Register == destination && op.Op1Kind == OpKind.Memory &&
        IsAddress(op, source, offset);

    private static bool CallsSlot(in Instruction op, int slot) =>
        op.Code == Code.Call_rm64 && op.Op0Kind == OpKind.Memory && IsAddress(op, Register.RAX, slot * sizeof(ulong));

    private static bool IsAddress(in Instruction op, Register source, int offset) =>
        op.MemoryBase == source && op.MemoryIndex == Register.None && op.MemorySegment == Register.DS &&
        op.MemoryDisplacement64 == (ulong)offset;

    private static RuntimeFunction FindFunction(ReadOnlySpan<byte> image, ReadOnlySpan<RuntimeFunction> functions, int address)
    {
        for (var i = 0; i < functions.Length; i++)
        {
            var entry = functions[i];
            if (address < entry.Start || address >= entry.End)
                continue;

            // The marker can be in any contiguous fragment. Start at the primary prologue.
            var first = i;
            while (functions[first].Parent(image) != null)
            {
                if (first == 0 || functions[first - 1].End != functions[first].Start)
                    throw new InvalidOperationException("Unrecognized chained game function.");

                first--;
            }

            // A fragment may chain to the primary or to any earlier fragment in this function.
            var end = first + 1;
            while (end < functions.Length && functions[end].Start == functions[end - 1].End &&
                   functions[end].Parent(image) is { } parent && functions[first..end].Contains(parent))
            {
                end++;
            }

            if (end <= i)
                throw new InvalidOperationException("Unrecognized chained game function.");

            return functions[first] with { End = functions[end - 1].End };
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
