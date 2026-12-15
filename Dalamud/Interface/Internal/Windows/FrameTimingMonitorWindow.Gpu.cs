using System;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility.Timing;

namespace Dalamud.Interface.Internal.Windows;

/// <summary>Displays frozen query observations without touching the graphics context.</summary>
internal sealed partial class FrameTimingMonitorWindow
{
    private static void DrawGpu(string label, FrameTimingGpu gpu)
    {
        ImGui.TextWrapped($"{label} · GPU session #{gpu.SessionId} · {gpu.Records.Length:N0} attempts including lead-in · Skipped {gpu.Skipped:N0} · Dropped {gpu.Dropped:N0}");
        if (gpu.Records.IsEmpty)
        {
            ImGui.TextDisabled("GPU timing unavailable. No sampled commands were recorded."u8);
            return;
        }

        if (!gpu.Intervals.IsEmpty)
        {
            var last = gpu.Intervals[^1];
            ImGui.TextWrapped($"At cutoff · {last.Partial} partially issued · {last.Pending} pending · " +
                              $"Last poll {GpuTime(gpu, last.LastPollTick)} · Last completion {GpuTime(gpu, last.LastCompletionTick)} (ms from start)");
        }

        if (!ImGui.CollapsingHeader($"{label} · GPU evidence"))
            return;

        using var id = ImRaii.PushId(label);
        ImGui.TextWrapped("GPU ms uses valid timestamp pairs on the measured stream. All other times use the CPU clock in ms from capture start. Negative times fall in the lead-in. A dash means unavailable."u8);
        ImGui.TextWrapped("UnmapGeometry covers the unmap command. Blur and ViewportCopy cover resource copies only. CPU allocation, mapping, waits and work on other contexts have no separate GPU measurement."u8);
        ImGui.TextWrapped("Delayed or missing results alone cannot establish a GPU hang, a driver stall, generated frames or visible changes."u8);
        if (!gpu.Intervals.IsEmpty)
            DrawGpuIntervals(gpu);

        DrawGpuSubmissions(gpu);
    }

    private static void DrawGpuIntervals(FrameTimingGpu gpu)
    {
        ImGui.TextWrapped("Latest intervals first. Carry-in counts earlier open attempts. Issued counts pairs closed in the interval. Partial and pending show outstanding work at each boundary."u8);
        ImGui.TextWrapped("Polls show returns and entries still open at cutoff or invalidation. With pending work and neither observation, there was no observed polling opportunity."u8);
        using var table = ImRaii.Table(
            "GPU progress"u8, 11, TableFlags | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new Vector2(0, (2 + Math.Min(gpu.Intervals.Length, 6)) * ImGui.GetTextLineHeightWithSpacing()),
            Math.Max(ImGui.GetContentRegionAvail().X, 145 * ImGui.GetFontSize()));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(1, 1);
        ImGui.TableSetupColumn("Interval (ms)"u8);
        ImGui.TableSetupColumn("Carry-in / new"u8);
        ImGui.TableSetupColumn("Issued"u8);
        ImGui.TableSetupColumn("Partial / pending"u8);
        ImGui.TableSetupColumn("Polls / open"u8);
        ImGui.TableSetupColumn("Completed"u8);
        ImGui.TableSetupColumn("Disjoint"u8);
        ImGui.TableSetupColumn("Unsupported / skipped"u8);
        ImGui.TableSetupColumn("Expired / failed"u8);
        ImGui.TableSetupColumn("Invalidated / device lost"u8);
        ImGui.TableSetupColumn("Last poll / completion"u8);
        ImGui.TableHeadersRow();
        ImGuiClip.ClippedDraw(gpu.Intervals, (_, index) =>
        {
            var row = gpu.Intervals[^(index + 1)];
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{GpuTime(gpu, row.StartTick)} – {GpuTime(gpu, row.CutoffTick)}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.CarryIn} / {row.New}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Issued}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Partial} / {row.Pending}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Polls} / {row.OpenPolls}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Completed}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Disjoint}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Unsupported} / {row.Skipped}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Expired} / {row.Failed}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Invalidated} / {row.DeviceLost}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{GpuTime(gpu, row.LastPollTick)} / {GpuTime(gpu, row.LastCompletionTick)}");
        }, -1f);
    }

    private static void DrawGpuSubmissions(FrameTimingGpu gpu)
    {
        ImGui.TextWrapped("Latest submissions first. Each row identifies the original CPU operation and issuing thread. Age runs from issue to the observed result or cutoff. Unknown ownership stays unassigned."u8);
        using var table = ImRaii.Table(
            "GPU submissions"u8, 9, TableFlags | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new Vector2(0, (2 + (2 * Math.Min(gpu.Records.Length, 6))) * ImGui.GetTextLineHeightWithSpacing()),
            Math.Max(ImGui.GetContentRegionAvail().X, 118 * ImGui.GetFontSize()));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(1, 1);
        ImGui.TableSetupColumn("Submission / device"u8);
        ImGui.TableSetupColumn("Boundary / pass"u8);
        ImGui.TableSetupColumn("Result / GPU ms"u8);
        ImGui.TableSetupColumn("Operation / thread"u8);
        ImGui.TableSetupColumn("Step / snapshot"u8);
        ImGui.TableSetupColumn("Issue / pair end"u8);
        ImGui.TableSetupColumn("Polls / last poll"u8);
        ImGui.TableSetupColumn("Result time / age"u8);
        ImGui.TableSetupColumn("Owner"u8);
        ImGui.TableHeadersRow();
        ImGuiClip.ClippedDraw(gpu.Records, (_, index) =>
        {
            var row = gpu.Records[^(index + 1)];
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"#{row.Id}");
            ImGui.TextUnformatted($"Generation {row.Generation}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Phase.ToString());
            ImGui.TextUnformatted(row.Pass == DetailPass.Unknown ? "—" : row.Pass.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Status.ToString());
            ImGui.TextUnformatted(row.Milliseconds is { } duration ? $"{duration:G6}" : "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"#{row.OperationId}");
            ImGui.TextUnformatted($"T{row.ThreadId}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.StepId > 0 ? $"#{row.StepId}" : "—");
            ImGui.TextUnformatted(row.SnapshotId > 0 ? $"#{row.SnapshotId}" : "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GpuTime(gpu, row.IssueTick));
            ImGui.TextUnformatted(GpuTime(gpu, row.EndTick));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.OpenPollTick == 0 ? $"{row.Polls}" : $"{row.Polls} · Open at {GpuTime(gpu, row.OpenPollTick)}");
            ImGui.TextUnformatted(GpuTime(gpu, row.LastPollTick));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GpuTime(gpu, row.ResultTick));
            var through = row.ResultTick == 0 ? gpu.CutoffTick : row.ResultTick;
            ImGui.TextUnformatted($"{(through - row.IssueTick) * 1000d / gpu.ClockFrequency:F3}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Owner > 0 ? $"#{row.Owner}" : "Unknown");
        }, -1f);
    }

    private static string GpuTime(FrameTimingGpu gpu, long tick) =>
        tick == 0 ? "—" : $"{(tick - gpu.StartTick) * 1000d / gpu.ClockFrequency:F3}";
}
