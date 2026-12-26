using System.Buffers.Binary;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

using FFXIVClientStructs.FFXIV.Client.Sound;

namespace Dalamud.Plugin.Internal.Loader;

/// <summary>Preserve API 15 field references compiled before ClientStructs modeled inline critical sections.</summary>
internal static class LegacyClientStructs
{
    /// <summary>Redirect old pointer signatures in the loader's private copy of an assembly.</summary>
    /// <param name="image">Image about to be loaded from memory.</param>
    /// <param name="context">Plugin context used to distinguish bundled and host ClientStructs.</param>
    internal static void RedirectFields(byte[] image, AssemblyLoadContext context)
    {
        if (image.AsSpan().IndexOf("CriticalSection\0"u8) < 0)
            return;

        using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
        if (!pe.HasMetadata)
            return;

        var reader = pe.GetMetadataReader();
        foreach (var handle in reader.MemberReferences)
        {
            var member = reader.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference || !reader.StringComparer.Equals(member.Name, "CriticalSection"))
                continue;

            var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference)
                continue;

            var assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
            if (!reader.StringComparer.Equals(assembly.Name, "FFXIVClientStructs"))
                continue;

            var legacy = reader.GetBlobBytes(member.Signature) switch
            {
                // FIELD I (nint) and FIELD PTR VOID (void*) respectively.
                [0x06, 0x18] => reader.StringComparer.Equals(type.Name, "SoundManager") &&
                                reader.StringComparer.Equals(type.Namespace, "FFXIVClientStructs.FFXIV.Client.Sound"),
                [0x06, 0x0f, 0x01] => reader.StringComparer.Equals(type.Name, "ThreadManager") &&
                                      reader.StringComparer.Equals(type.Namespace, "FFXIVClientStructs.FFXIV.Client.System.Threading"),
                _ => false,
            };
            if (!legacy || !UsesHostAssembly(context, assembly))
                continue;

            // A MemberRef ends with a string index and a blob index. ModuleRef and StandAloneSig
            // each contain exactly one such index, including when the heap requires four bytes.
            var nameSize = reader.GetTableRowSize(TableIndex.ModuleRef);
            var rowEnd = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.MemberRef) +
                         (MetadataTokens.GetRowNumber(handle) * reader.GetTableRowSize(TableIndex.MemberRef));
            var name = image.AsSpan(rowEnd - reader.GetTableRowSize(TableIndex.StandAloneSig) - nameSize, nameSize);

            // #Strings supports suffix sharing. Point this one row at "Section" inside
            // "CriticalSection", leaving current field references, IL and debug tokens intact.
            var section = MetadataTokens.GetHeapOffset(member.Name) + "Critical"u8.Length;
            if (nameSize == 2)
                BinaryPrimitives.WriteUInt16LittleEndian(name, checked((ushort)section));
            else
                BinaryPrimitives.WriteInt32LittleEndian(name, section);
        }
    }

    private static bool UsesHostAssembly(AssemblyLoadContext context, AssemblyReference assembly)
    {
        try
        {
            return context.LoadFromAssemblyName(assembly.GetAssemblyName()) == typeof(SoundManager).Assembly;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            // An unused method may reference an unavailable private dependency. Leave
            // that reference alone and let the runtime resolve it if the method runs.
            return false;
        }
    }
}
