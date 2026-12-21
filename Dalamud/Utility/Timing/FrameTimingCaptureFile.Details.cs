using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>Streams and validates the optional contributor section of a frame timing capture.</summary>
internal static partial class FrameTimingCaptureFile
{
    // Collectors 5/6 use 92 bytes per row. Collectors 7/8 append the callback role, so a
    // 512-row base64 block fits in 63,492 characters including quotes and CRLF.
    private const int RowsPerBlock = 512;
    private const int LegacyRowBytes = (7 * sizeof(long)) + (8 * sizeof(int)) + 4;

    private static int DetailRowBytes(CaptureHeader header) =>
        SupportsRoutes(header.CollectorVersion) ? LegacyRowBytes + 1 : LegacyRowBytes;

    private static Dictionary<long, int>? WriteDetailBlocks(
        CaptureHeader header, ImmutableArray<DetailRecord> records, Sanitization? mapping,
        Action<ReadOnlyMemory<byte>> writeLine, CancellationToken cancellationToken)
    {
        var index = mapping is null ? null : new Dictionary<long, int>(records.Length, FrameTimingDetails.IdComparer);
        var hasRole = SupportsRoutes(header.CollectorVersion);
        var buffer = new byte[RowsPerBlock * DetailRowBytes(header)];
        using var stream = new MemoryStream(buffer);
        using var writer = new BinaryWriter(stream);
        for (var offset = 0; offset < records.Length; offset += RowsPerBlock)
        {
            stream.Position = 0;
            foreach (ref readonly var original in records.AsSpan(offset, Math.Min(RowsPerBlock, records.Length - offset)))
            {
                var row = mapping is null ? original : mapping.Map(original);
                if (index is not null)
                    ValidateDetailRow(header, row, index);

                writer.Write(row.Id);
                writer.Write(row.ParentId);
                writer.Write(row.RootId);
                writer.Write(row.StartTick);
                writer.Write(row.EndTick);
                writer.Write(row.SnapshotId);
                writer.Write(row.Link);
                writer.Write(row.ThreadId);
                writer.Write(row.EndThreadId);
                writer.Write(row.Target);
                writer.Write(row.Ordinal);
                writer.Write(row.Layer);
                writer.Write(row.Owner);
                writer.Write(row.Value);
                writer.Write(row.Count);
                writer.Write((byte)row.Phase);
                writer.Write((byte)row.Source);
                writer.Write((byte)row.Pass);
                writer.Write((byte)row.Result);
                if (hasRole)
                    writer.Write((byte)row.Role);
            }

            writeLine(buffer.AsMemory(0, (int)stream.Position));
        }

        if (index is not null)
            ValidateDetailLinks(records, index, cancellationToken, mapping);

        return index;
    }

    private static FrameTimingDetails? ReadDetails(
        CaptureLines lines, CaptureHeader header, out Dictionary<long, int>? index, CancellationToken cancellationToken)
    {
        index = null;
        if (header.Details is not { } info)
            return null;

        var owners = ImmutableArray.CreateBuilder<DetailOwner>(info.OwnerCount);
        while (owners.Count < info.OwnerCount)
        {
            var owner = ReadLine<DetailOwner>(lines);
            if (owner.Generation <= 0 || owner.Label is not { Length: > 0 and <= DetailOwner.MaxLabelLength })
                throw new InvalidDataException("Invalid contributor identity.");

            if (header.SanitizationVersion is 1)
                Sanitization.ValidateOwner(owner, owners.Count + 1);

            owners.Add(owner);
        }

        var records = ImmutableArray.CreateBuilder<DetailRecord>(info.RecordCount);
        var hasRole = SupportsRoutes(header.CollectorVersion);
        var rowBytes = DetailRowBytes(header);
        var buffer = new byte[RowsPerBlock * rowBytes];
        using var stream = new MemoryStream(buffer, writable: false);
        using var reader = new BinaryReader(stream);

        index = new(info.RecordCount, FrameTimingDetails.IdComparer);
        while (records.Count < info.RecordCount)
        {
            var count = Math.Min(RowsPerBlock, info.RecordCount - records.Count);
            var size = count * rowBytes;
            if (!lines.TryReadLine(out var line) || line.Length != (((size + 2) / 3) * 4) + 2 ||
                line[0] != '"' || line[^1] != '"' || !Convert.TryFromBase64Chars(line[1..^1], buffer, out var written) || written != size)
                throw new InvalidDataException("Invalid or truncated contributor block.");

            stream.Position = 0;
            for (var i = 0; i < count; i++)
            {
                var row = new DetailRecord(
                    reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(),
                    reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(),
                    reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt32(), reader.ReadInt32(),
                    reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
                    (DetailPhase)reader.ReadByte(), (FrameTimingSource)reader.ReadByte(), (DetailPass)reader.ReadByte(), (DetailResult)reader.ReadByte(),
                    hasRole ? (FrameTimingRole)reader.ReadByte() : default);
                ValidateDetailRow(header, row, index);
                records.Add(row);
            }
        }

        var rows = records.MoveToImmutable();
        ValidateDetailLinks(rows, index, cancellationToken, null);
        return new((DetailGroup)info.Groups, rows, owners.MoveToImmutable(),
                   info.Dropped, info.Evicted, info.Pending, info.RetainedFromTick, info.Unmapped);
    }

    private static DetailRecord DetailAt(ImmutableArray<DetailRecord> records, int position, Sanitization? mapping) =>
        mapping is null ? records[position] : mapping.Map(records.ItemRef(position));

    private static void ValidateDetailRow(CaptureHeader header, in DetailRecord row, Dictionary<long, int> index)
    {
        var info = header.Details!;
        if (row.Id <= 0 || !index.TryAdd(row.Id, index.Count) || row.ParentId < 0 || row.ParentId >= row.Id ||
            row.RootId <= 0 || (row.ParentId == 0 ? row.RootId != row.Id : row.RootId > row.ParentId) ||
            row.Link < 0 || row.SnapshotId < 0 || row.ThreadId <= 0 || row.Owner < -3 || row.Owner > info.OwnerCount ||
            row.Ordinal < -1 || row.Layer < -1 || row.StartTick < header.ArmedTick || row.StartTick >= header.CutoffTick ||
            !IsSelected(row.Phase, (DetailGroup)info.Groups) || !SupportsSource(header.CollectorVersion, row.Source) || !ValidRole(row.Source, row.Role) ||
            row is { Phase: DetailPhase.MainRender or DetailPhase.MainReplay, Role: FrameTimingRole.Observation or FrameTimingRole.Correlation } ||
            !Enum.IsDefined(row.Pass) || !Enum.IsDefined(row.Result))
            throw new InvalidDataException("Invalid contributor entry.");

        if (row.EndTick == 0
                ? row.EndThreadId != 0 || row.Result != DetailResult.Unknown
                : row.EndThreadId <= 0 || row.Result == DetailResult.Unknown || row.EndTick < row.StartTick ||
                  row.EndTick < header.StartTick || row.EndTick >= header.CutoffTick)
            throw new InvalidDataException("Invalid contributor completion.");
    }

    private static void ValidateDetailLinks(
        ImmutableArray<DetailRecord> records, Dictionary<long, int> index, CancellationToken cancellationToken, Sanitization? mapping)
    {
        // A bounded history can lose a parent independently of a child. Check retained edges
        // in either row order. A detached lock hold can extend beyond the acquiring scope.
        for (var i = 0; i < records.Length; i++)
        {
            if ((i & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var row = DetailAt(records, i, mapping);
            if (row.Link != 0)
            {
                var origin = row.Phase switch
                {
                    DetailPhase.ExecuteBefore => DetailPhase.EnqueueBefore,
                    DetailPhase.ExecuteAfter => DetailPhase.EnqueueAfter,
                    DetailPhase.ReadbackTexture => DetailPhase.ReadbackTexture,
                    DetailPhase.RetireAction or DetailPhase.RetirePromotion => DetailPhase.RetireRequest,
                    _ => DetailPhase.None,
                };
                if (origin != DetailPhase.None)
                {
                    if (row.Link >= row.Id)
                        throw new InvalidDataException("A contributor cannot precede its linked submission.");

                    if (index.TryGetValue(row.Link, out var request))
                    {
                        var submission = DetailAt(records, request, mapping);
                        if (submission.Phase != origin || submission.StartTick > row.StartTick)
                            throw new InvalidDataException("A contributor disagrees with its linked submission.");
                    }
                }
            }

            if (row.ParentId == 0 || !index.TryGetValue(row.ParentId, out var position))
                continue;

            var parent = DetailAt(records, position, mapping);
            if (row.ThreadId != parent.ThreadId || row.RootId != parent.RootId || row.StartTick < parent.StartTick)
                throw new InvalidDataException("A contributor disagrees with its retained parent.");
        }
    }

    // All selections include the common construction and presentation ancestry.
    private static bool IsSelected(DetailPhase phase, DetailGroup groups) => phase switch
    {
        >= DetailPhase.FrameworkUpdate and <= DetailPhase.MainReplay => true,
        >= DetailPhase.PluginDraw and <= DetailPhase.FrameworkUpdateHandler => (groups & DetailGroup.Plugins) != 0,
        >= DetailPhase.CaptureCallbacks and <= DetailPhase.UnmapGeometry => (groups & DetailGroup.Renderer) != 0,
        DetailPhase.Blur => (groups & DetailGroup.Blur) != 0,
        >= DetailPhase.FrameworkWait and <= DetailPhase.DeviceProtection => (groups & DetailGroup.Synchronization) != 0,
        >= DetailPhase.EnqueueBefore and <= DetailPhase.ExecuteAfter => (groups & DetailGroup.Queue) != 0,
        >= DetailPhase.RetireRequest and <= DetailPhase.RetirePromotion => (groups & DetailGroup.Retirement) != 0,
        DetailPhase.SecondaryViewport => (groups & DetailGroup.Secondary) != 0,
        DetailPhase.ViewportReadback or (>= DetailPhase.ReadbackTexture and <= DetailPhase.ViewportCopy) => (groups & DetailGroup.Readback) != 0,
        _ => false,
    };

    private sealed record DetailHeader(
        int Groups, int RecordCount, int OwnerCount, long Dropped, long Evicted, int Pending, long RetainedFromTick, long Unmapped)
    {
        internal static DetailHeader? FromCapture(FrameTimingFrozenCapture capture)
        {
            if (capture.Options.Details != (capture.Details?.Groups ?? default))
                throw new InvalidDataException("The selected contributors do not match the frozen evidence.");

            return capture.Details is { } details
                       ? new((int)details.Groups, details.Records.Length, details.Owners.Length,
                             details.Dropped, details.Evicted, details.Pending, details.RetainedFromTick, details.Unmapped)
                       : null;
        }

        internal void Validate(CaptureHeader header)
        {
            if (!SupportsSanitization(header.CollectorVersion) ||
                this.Groups == 0 || (this.Groups & ~(int)DetailGroup.All) != 0 ||
                this.RecordCount is < 0 or > DetailBuffer.Capacity || this.OwnerCount is < 0 or > DetailBuffer.MaxOwners ||
                this.Dropped < 0 || this.Evicted < 0 || this.Pending < 0 || this.Unmapped < 0 ||
                this.RetainedFromTick < header.StartTick || this.RetainedFromTick > header.CutoffTick ||
                (header.StartTick == header.CutoffTick && this.RecordCount != 0))
                throw new InvalidDataException("Invalid or unsupported contributor metadata.");
        }
    }
}
