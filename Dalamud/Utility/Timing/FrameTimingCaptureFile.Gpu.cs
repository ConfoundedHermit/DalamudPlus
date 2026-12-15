using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;

namespace Dalamud.Utility.Timing;

/// <summary>Reads the bounded GPU section appended after collector 5's CPU evidence.</summary>
internal static partial class FrameTimingCaptureFile
{
    private static FrameTimingGpu? ReadGpu(
        CaptureLines lines, CaptureHeader header, FrameTimingDetails? details, Dictionary<long, int>? index)
    {
        if (header.Gpu is not { } info)
            return null;

        if (details is null || index is null)
            throw new InvalidDataException("Missing GPU contributor evidence.");

        var records = ImmutableArray.CreateBuilder<FrameTimingGpuRecord>(info.RecordCount);
        var lastId = 0L;
        while (records.Count < info.RecordCount)
        {
            var row = ReadLine<FrameTimingGpuRecord>(lines);
            ValidateGpuRow(row, lastId, header, details, index, null);
            records.Add(row);
            lastId = row.Id;
        }

        return new(header.SessionId, header.StartTick, header.CutoffTick, header.ClockFrequency, info.Dropped, records.MoveToImmutable());
    }

    private static void ValidateGpuRow(
        in FrameTimingGpuRecord row, long lastId, CaptureHeader header,
        FrameTimingDetails details, Dictionary<long, int> index, Sanitization? mapping)
    {
        if (row.Id <= lastId || row.Generation <= 0 || row.OperationId <= 0 ||
            row.StepId < 0 || row.SnapshotId < 0 || row.ThreadId <= 0 || row.Owner < -3 || row.Owner > header.Details!.OwnerCount ||
            row.Phase is not (DetailPhase.MainReplay or DetailPhase.LayerDraw or DetailPhase.CustomCallback or
                              DetailPhase.CompositeLayer or DetailPhase.UnmapGeometry or DetailPhase.Blur or DetailPhase.ViewportCopy))
            throw new InvalidDataException("Invalid GPU submission identity.");

        ValidateGpuProgress(in row, header);

        // Completed lead-in operations and evicted contributors can be absent. When retained,
        // match the issuing invocation, never the callback that happened to poll the result.
        if (index.TryGetValue(row.OperationId, out var position))
        {
            var operation = DetailAt(details.Records, position, mapping);
            if (operation.Phase != row.Phase || operation.ThreadId != row.ThreadId || operation.StartTick > row.IssueTick ||
                (operation.EndTick != 0 && operation.EndTick < row.IssueTick) ||
                (row.Owner > 0 && operation.Owner != row.Owner) ||
                (operation.Phase != DetailPhase.MainReplay && operation.Pass != DetailPass.Unknown && operation.Pass != row.Pass) ||
                (operation.SnapshotId != 0 && row.SnapshotId != 0 && operation.SnapshotId != row.SnapshotId))
                throw new InvalidDataException("GPU submission disagrees with its issuing operation.");
        }

        if (row.StepId != 0 && index.TryGetValue(row.StepId, out var stepPosition))
        {
            var step = DetailAt(details.Records, stepPosition, mapping);
            if (step.Phase != DetailPhase.Step || (row.SnapshotId != 0 && step.SnapshotId != row.SnapshotId))
                throw new InvalidDataException("GPU submission disagrees with its publishing Step.");
        }
    }

    private static void ValidateGpuProgress(in FrameTimingGpuRecord row, CaptureHeader header)
    {
        if (row.IssueTick <= 0 || row.IssueTick < header.ArmedTick || row.IssueTick >= header.CutoffTick ||
            (row.EndTick != 0 && (row.EndTick < row.IssueTick || row.EndTick >= header.CutoffTick)) ||
            row.PollTicks.IsDefault || row.PollTicks.Length > FrameTimingGpu.MaxPolls || (row.EndTick == 0 && row.Polls != 0))
            throw new InvalidDataException("Invalid GPU issue or poll bounds.");

        var previous = row.EndTick != 0 ? row.EndTick : row.IssueTick;
        foreach (var tick in row.PollTicks)
        {
            if (tick < previous || tick >= header.CutoffTick)
                throw new InvalidDataException("GPU poll outside the observed interval.");
            previous = tick;
        }

        var open = row.Status is FrameTimingGpuStatus.Partial or FrameTimingGpuStatus.Pending;
        if (row.OpenPollTick != 0 && (row.EndTick == 0 || row.OpenPollTick < previous || row.OpenPollTick >= header.CutoffTick ||
            row.Polls >= FrameTimingGpu.MaxPolls || (row.ResultTick != 0 && row.OpenPollTick > row.ResultTick) ||
            row.Status is not (FrameTimingGpuStatus.Pending or FrameTimingGpuStatus.Invalidated or FrameTimingGpuStatus.DeviceLost or FrameTimingGpuStatus.Expired)))
            throw new InvalidDataException("Invalid GPU poll entry.");

        if ((open ? row.ResultTick != 0 : row.ResultTick < previous || row.ResultTick >= header.CutoffTick) ||
            (row.Status is FrameTimingGpuStatus.Partial or FrameTimingGpuStatus.Skipped && row.EndTick != 0) ||
            (row.Status == FrameTimingGpuStatus.Pending && row.EndTick == 0) ||
            (row.Status is FrameTimingGpuStatus.Completed or FrameTimingGpuStatus.Disjoint &&
             (row.Polls == 0 || row.ResultTick != row.LastPollTick)))
            throw new InvalidDataException("GPU status disagrees with the observed query progress.");

        if (row.Status == FrameTimingGpuStatus.Completed
                ? row.Frequency == 0 || row.End <= row.Start
                : row.Frequency != 0 || row.Start != 0 || row.End != 0)
            throw new InvalidDataException("Only complete GPU timestamp pairs can carry a measured duration.");
    }

    private sealed record GpuHeader(int RecordCount, long Dropped)
    {
        internal static GpuHeader? FromCapture(FrameTimingFrozenCapture capture)
        {
            if (capture.Gpu is not { } gpu)
                return null;

            var summary = capture.Summary;
            if (gpu.SessionId != summary.SessionId || gpu.StartTick != summary.RetainedFromTick ||
                gpu.CutoffTick != summary.CutoffTick || gpu.ClockFrequency != summary.ClockFrequency)
                throw new InvalidDataException("GPU evidence belongs to another session or capture interval.");

            return new(gpu.Records.Length, gpu.Dropped);
        }

        internal void Validate(CaptureHeader header)
        {
            if (header.Details is not { } details || ((DetailGroup)details.Groups & FrameTimingGpu.RequiredGroups) != FrameTimingGpu.RequiredGroups ||
                this.RecordCount is < 0 or > FrameTimingGpu.Capacity || this.Dropped < 0)
                throw new InvalidDataException("Invalid GPU capture metadata.");
        }
    }
}
