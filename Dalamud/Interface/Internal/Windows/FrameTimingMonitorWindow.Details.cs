using System;
using System.Buffers;
using System.Numerics;
using System.Text;
using System.Text.Json;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility.Timing;

namespace Dalamud.Interface.Internal.Windows;

/// <summary>Capture-only probe selection and the compact per-thread evidence shown after cutoff.</summary>
internal sealed partial class FrameTimingMonitorWindow
{
    /// <summary>Formats the complete local ranking, including rows outside the visible table.</summary>
    /// <param name="callbacks">The frozen rows and counts.</param>
    /// <param name="retainedFromTick">Start of the measured capture range.</param>
    /// <param name="clockFrequency">Capture clock ticks per second.</param>
    /// <returns>A JSON report with inclusive durations in milliseconds.</returns>
    internal static string FormatSlowCallbacks(SlowCallbackSummary callbacks, long retainedFromTick, long clockFrequency)
    {
        var scale = 1000d / clockFrequency;
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new() { Indented = true });
        writer.WriteStartObject();
        writer.WriteNumber("capacityPerGroup", callbacks.CapacityPerGroup);
        writer.WriteNumber("discarded", callbacks.Discarded);
        writer.WriteNumber("lost", callbacks.Lost);
        writer.WriteStartArray("records");
        foreach (ref readonly var row in callbacks.Records.AsSpan())
        {
            writer.WriteStartObject();
            writer.WriteString("phase", row.Phase.ToString());
            writer.WriteString("result", row.Result.ToString());
            writer.WriteNumber("startMs", (row.StartTick - retainedFromTick) * scale);
            writer.WriteNumber("inclusiveMs", (row.EndTick - row.StartTick) * scale);
            writer.WriteString("plugin", OwnerLabel(row.Owner));
            WriteOptionalNumber("load", row.Owner.Generation);
            WriteOptionalNumber("ordinal", row.Ordinal, minimum: 0);
            writer.WriteNumber("id", row.Id);
            WriteOptionalNumber("parentId", row.ParentId);
            WriteOptionalNumber("rootId", row.RootId);
            WriteOptionalNumber("operationId", row.OperationId);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);

        void WriteOptionalNumber(string name, long value, long minimum = 1)
        {
            if (value >= minimum)
                writer.WriteNumber(name, value);
            else
                writer.WriteNull(name);
        }
    }

    private static void DrawContributors(string label, FrameTimingDetailProjection? data, FrameTimingGpu? gpu)
    {
        if (gpu is not null)
            DrawGpu(label, gpu);

        if (data is null)
        {
            ImGui.TextDisabled($"{label} · Contributor detail and GPU timing off or unavailable");
            return;
        }

        var retained = (data.CutoffTick - data.RetainedFromTick) / (double)data.Frequency;
        var gpuMode = gpu is null ? "GPU timing off" : "GPU timing on";
        ImGui.TextWrapped($"{label} · {gpuMode} · {data.Groups} · {data.RecordCount:N0} operations · {retained:F2} s retained · " +
                          (data.Complete ? "Complete contributor coverage" : "Incomplete contributor coverage"));
        ImGui.TextWrapped($"Dropped {data.Dropped:N0} · Evicted {data.Evicted:N0} · Pending {data.Pending:N0} · " +
                          $"Unmapped {data.Unmapped:N0} · Missing or out-of-range links {data.MissingLinks:N0}");
        if (data.CallbackDeviceLoss is { } loss)
        {
            var seconds = (loss.EndTick - data.StartTick) / (double)data.Frequency;
            ImGui.TextWrapped($"Renderer device reported S_OK before custom draw command {loss.Ordinal} ({loss.Pass}) " +
                              $"and 0x{loss.Value:X8} on return at +{seconds:F6} s. Earlier GPU work may also cause device loss.");
        }

        if (data.Truncated)
            ImGui.TextWrapped("This view reached its display limit. The file retains additional contributor records."u8);
        if (data.RecordCount == 0)
        {
            ImGui.TextDisabled("No contributor entries retained."u8);
            return;
        }

        if (!ImGui.CollapsingHeader($"{label} · Contributor evidence"))
            return;

        using var id = ImRaii.PushId(label);
        ImGui.TextWrapped("Last return and open chains by managed thread. Times are in ms from capture start. A negative start indicates work observed during lead-in. Open durations stop at cutoff."u8);
        ImGui.TextWrapped("Root and renderer links refer to Summary operations. Queue and retirement links refer to requests. Handler ordinals describe a single dispatch."u8);
        ImGui.TextWrapped("Only overlapping observed holds identify possible holders. External ownership and native recursion can remain unknown. An open call alone cannot establish fault."u8);
        DrawContributorProgress(data);
        DrawSnapshotProgress(data);
        DrawContributorStatistics(data);
    }

    private static void DrawContributorProgress(FrameTimingDetailProjection data)
    {
        using var table = ImRaii.Table(
            "Contributor progress"u8, 10, TableFlags | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new Vector2(0, (2 + (2 * Math.Min(data.Progress.Length, 6))) * ImGui.GetTextLineHeightWithSpacing()),
            Math.Max(ImGui.GetContentRegionAvail().X, 142 * ImGui.GetFontSize()));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(1, 1);
        ImGui.TableSetupColumn("Thread in / out"u8);
        ImGui.TableSetupColumn("Boundary / pass"u8);
        ImGui.TableSetupColumn("Outcome / duration"u8);
        ImGui.TableSetupColumn("Owner / generation"u8);
        ImGui.TableSetupColumn("Operation / parent"u8);
        ImGui.TableSetupColumn("Root / link"u8);
        ImGui.TableSetupColumn("Source and role / snapshot"u8, ImGuiTableColumnFlags.WidthFixed, 24 * ImGui.GetFontSize());
        ImGui.TableSetupColumn("Start / end"u8);
        ImGui.TableSetupColumn("Target / possible holder"u8);
        ImGui.TableSetupColumn("Ordinal or depth / layer"u8);
        ImGui.TableHeadersRow();
        var scale = 1000d / data.Frequency;
        ImGuiClip.ClippedDraw(data.Progress, row =>
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"T{row.ThreadId}");
            ImGui.TextUnformatted(row.EndThreadId > 0 ? $"T{row.EndThreadId}" : "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Phase.ToString());
            ImGui.TextUnformatted(row.Pass == DetailPass.Unknown ? "—" : row.Pass.ToString());
            ImGui.TableNextColumn();
            if (row.EndTick == 0)
            {
                ImGui.TextUnformatted(data.Pending > 0 ? "Completion unknown"u8 : "Outstanding at cutoff"u8);
                ImGui.TextUnformatted($"{(data.CutoffTick - row.StartTick) * scale:G6} ms since entry");
            }
            else
            {
                ImGui.TextUnformatted($"Last · {row.Result}");
                ImGui.TextUnformatted($"{(row.EndTick - row.StartTick) * scale:G6} ms");
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(OwnerLabel(data, row.Owner));
            ImGui.TextUnformatted(row.Owner > 0 ? $"#{row.Owner} · Load {data.Owners[row.Owner - 1].Generation}" : "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"#{row.Id}");
            ImGui.TextUnformatted(row.ParentId == 0 ? "—" : $"Parent #{row.ParentId}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"Root #{row.RootId}");
            ImGui.TextUnformatted(row.Link == 0 ? "—" : $"Link #{row.Link}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(PhaseSource(row.Source, row.Role));
            ImGui.TextUnformatted(row.SnapshotId == 0 ? "Unknown snapshot" : $"Snapshot #{row.SnapshotId}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{(row.StartTick - data.StartTick) * scale:F3}");
            ImGui.TextUnformatted(row.EndTick == 0 ? "—" : $"{(row.EndTick - data.StartTick) * scale:F3}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Target == 0 ? "—" : $"#{row.Target}");
            ImGui.TextUnformatted(data.PossibleHolder(in row) is { } thread ? $"Possible T{thread}" : "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Ordinal < 0 ? "Unknown" : $"{row.Ordinal}");
            ImGui.TextUnformatted(row.Layer < 0 ? "—" : $"{row.Layer}");
        }, -1f);
    }

    private static void DrawSnapshotProgress(FrameTimingDetailProjection data)
    {
        if (data.Snapshots.IsEmpty)
        {
            ImGui.TextDisabled("No Summary publication or renderer entry observed."u8);
            return;
        }

        ImGui.TextWrapped("Recent Summary publications and renderer entries, newest first. Repeated replay can be normal. Advancing snapshots cannot prove a visible change."u8);
        using var table = ImRaii.Table(
            "Recent snapshots"u8, 8, TableFlags | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new Vector2(0, (2 + Math.Min(data.Snapshots.Length, 5)) * ImGui.GetTextLineHeightWithSpacing()),
            Math.Max(ImGui.GetContentRegionAvail().X, 95 * ImGui.GetFontSize()));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Time (ms)"u8);
        ImGui.TableSetupColumn("Operation"u8);
        ImGui.TableSetupColumn("Thread"u8);
        ImGui.TableSetupColumn("Boundary"u8);
        ImGui.TableSetupColumn("Source"u8, ImGuiTableColumnFlags.WidthFixed, 18 * ImGui.GetFontSize());
        ImGui.TableSetupColumn("Snapshot"u8);
        ImGui.TableSetupColumn("Age (ms)"u8);
        ImGui.TableSetupColumn("Outcome"u8);
        ImGui.TableHeadersRow();
        var scale = 1000d / data.Frequency;
        ImGuiClip.ClippedDraw(data.Snapshots, row =>
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{(row.StartTick - data.StartTick) * scale:F3}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"#{row.OperationId}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"T{row.ThreadId}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Kind == FrameTimingRecordKind.Publication ? "Publication"u8 : "Replay entry"u8);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(OperationSource(row.Source, row.Span));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.SnapshotId is { } snapshot ? $"#{snapshot}" : "Unknown");
            DrawStatistic(row.SnapshotAgeTicks * scale);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(OutcomeLabel(row.Outcome));
        }, -1f);
    }

    private static void DrawContributorStatistics(FrameTimingDetailProjection data)
    {
        if (data.Distributions.IsEmpty)
            return;

        ImGui.TextWrapped("Contributor measurements in ms with both endpoints in range. Elapsed spans include children. Queue delay runs from request entry to execution or promotion. Secondary age starts at UI finalization in the same Step."u8);
        ImGui.TextWrapped("The final columns describe the maximum sample. Scan values show ranges and commands. Geometry copy values show vertices and indices. Readback copy counts bytes."u8);
        using var table = ImRaii.Table(
            "Contributor distributions"u8, 14, TableFlags | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new Vector2(0, (2 + Math.Min(data.Distributions.Length, 8)) * ImGui.GetTextLineHeightWithSpacing()),
            Math.Max(ImGui.GetContentRegionAvail().X, 171 * ImGui.GetFontSize()));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(1, 1);
        ImGui.TableSetupColumn("Boundary"u8);
        ImGui.TableSetupColumn("Source and role"u8, ImGuiTableColumnFlags.WidthFixed, 24 * ImGui.GetFontSize());
        ImGui.TableSetupColumn("Measurement"u8);
        ImGui.TableSetupColumn("Pass"u8);
        ImGui.TableSetupColumn("Owner / load"u8);
        ImGui.TableSetupColumn("Result"u8);
        SetupDistributionColumns();
        ImGui.TableSetupColumn("Op / parent / thread"u8);
        ImGui.TableSetupColumn("Ordinal / layer"u8);
        ImGui.TableSetupColumn("Value / count"u8);
        ImGui.TableHeadersRow();
        ImGuiClip.ClippedDraw(data.Distributions, series =>
        {
            var row = series.Longest;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Phase.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(PhaseSource(row.Source, row.Role));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(series.Measurement.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Pass == DetailPass.Unknown ? "—" : row.Pass.ToString());
            ImGui.TableNextColumn();
            var owner = OwnerLabel(data, row.Owner);
            ImGui.TextUnformatted(row.Owner > 0 ? $"{owner} / {data.Owners[row.Owner - 1].Generation}" : owner);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Result.ToString());
            DrawDistributionColumns(series.Statistics);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"#{row.Id} / {row.ParentId} / T{row.ThreadId}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Ordinal} / {row.Layer}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{row.Value} / {row.Count}");
        }, -1f);
    }

    private static void DrawSlowCallbackTable(SlowCallbackSummary callbacks, FrameTimingSummary summary)
    {
        ImGui.TextWrapped("Start is relative to capture start. Inclusive times overlap because they include nested calls. Handler numbers start at zero. A dash means unavailable."u8);
        using var table = ImRaii.Table(
            "Slow callbacks"u8, 6, TableFlags | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new Vector2(0, (2 + (2 * Math.Min(callbacks.Records.Length, 6))) * ImGui.GetTextLineHeightWithSpacing()),
            Math.Max(ImGui.GetContentRegionAvail().X, 74 * ImGui.GetFontSize()));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(1, 1);
        ImGui.TableSetupColumn("Phase / outcome"u8);
        ImGui.TableSetupColumn("Inclusive / start (ms)"u8);
        ImGui.TableSetupColumn("Plugin / load"u8, ImGuiTableColumnFlags.WidthFixed, 14 * ImGui.GetFontSize());
        ImGui.TableSetupColumn("Handler"u8);
        ImGui.TableSetupColumn("Invocation / parent"u8);
        ImGui.TableSetupColumn("Root / Summary"u8);
        ImGui.TableHeadersRow();
        var scale = 1000d / summary.ClockFrequency;
        var start = summary.RetainedFromTick;
        ImGuiClip.ClippedDraw(callbacks.Records, row =>
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Phase.ToString());
            ImGui.TextUnformatted(row.Result.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{(row.EndTick - row.StartTick) * scale:G6} ms");
            ImGui.TextUnformatted($"+{(row.StartTick - start) * scale:F3} ms");
            ImGui.TableNextColumn();
            var label = OwnerLabel(row.Owner);
            ImGui.TextUnformatted(label);
            if (ImGui.IsItemHovered())
            {
                using var tooltip = ImRaii.Tooltip();
                ImGui.TextUnformatted(label);
            }

            ImGui.TextUnformatted(row.Owner.Generation > 0 ? $"Load {row.Owner.Generation}" : "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Ordinal >= 0 ? $"#{row.Ordinal}" : "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"#{row.Id}");
            ImGui.TextUnformatted(row.ParentId == 0 ? "—" : $"Parent #{row.ParentId}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.RootId == 0 ? "—" : $"Root #{row.RootId}");
            ImGui.TextUnformatted(row.OperationId == 0 ? "—" : $"Summary #{row.OperationId}");
        }, -1f);
    }

    private static string OwnerLabel(FrameTimingDetailProjection data, int owner) =>
        OwnerLabel(owner > 0 ? data.Owners[owner - 1] : new(string.Empty, owner));

    private static string OwnerLabel(DetailOwner owner) => owner.Generation switch
    {
        -3 => "Unloaded",
        -2 => "Unmapped",
        -1 => "Ambiguous",
        0 => "Unknown",
        _ => owner.Label.Replace('\r', ' ').Replace('\n', ' '),
    };

    private void DrawSlowCallbacks(FrameTimingFrozenCapture capture)
    {
        if (capture.SlowCallbacks is not { } callbacks)
        {
            ImGui.TextDisabled((capture.Options.Details & DetailGroup.Plugins) == 0
                                   ? "Slow callbacks disabled. Select Plugin Draw and Update for the next capture."u8
                                   : "Slow callbacks unavailable for this capture."u8);
            return;
        }

        if (callbacks.Records.IsEmpty)
            ImGui.TextDisabled("Slow callbacks · No completed callbacks retained."u8);
        else if (!ImGui.CollapsingHeader("Frozen capture · Slow callbacks"u8))
            return;

        ImGui.TextWrapped($"Local only · Up to {callbacks.CapacityPerGroup} calls per group, longest first (Draw dispatch, handlers, opening and framework stages).");
        ImGui.TextWrapped($"Discarded by rank {callbacks.Discarded:N0} · Lost observations {callbacks.Lost:N0} (includes unfinished calls and contention)");
        if (callbacks.Records.IsEmpty)
            return;

        var summary = capture.Summary;
        if (ImGui.Button("Copy slow callbacks"u8))
        {
            var report = FormatSlowCallbacks(callbacks, summary.RetainedFromTick, summary.ClockFrequency);
            try
            {
                this.clipboardWriter(report);
                this.slowCallbackCopyFailed = false;
            }
            catch (Exception)
            {
                // A clipboard exception may contain the report. Keep it out of diagnostics.
                this.slowCallbackCopyFailed = true;
            }
        }

        if (ImGui.GetContentRegionAvail().X >= ImGui.GetItemRectSize().X + (16 * ImGui.GetFontSize()))
            ImGui.SameLine();
        ImGui.TextWrapped("Copies plugin names and load IDs to the clipboard. Review before sharing."u8);
        if (this.slowCallbackCopyFailed)
            ImGui.TextWrapped("Could not copy slow callbacks. Try again."u8);

        DrawSlowCallbackTable(callbacks, summary);
    }

    private void DrawContributorSelection()
    {
        var popupId = "Select contributor probes"u8;
        if (ImGui.Button("Contributor probes"u8))
            ImGui.OpenPopup(popupId);
        ImGui.SameLine();
        ImGui.Checkbox("GPU timing"u8, ref this.captureGpuTiming);
        ImGui.SameLine();
        var required = this.captureGpuTiming ? FrameTimingGpu.RequiredGroups : DetailGroup.None;
        var selected = this.captureDetails | required;
        if (selected == DetailGroup.None)
        {
            ImGui.TextDisabled("Probes off"u8);
        }
        else
        {
            var perCycle = DetailBuffer.Capacity / ((double)this.captureExpectedCyclesPerSecond * this.captureDurationSeconds);
            ImGui.TextWrapped($"{selected} · {DetailBuffer.Capacity:N0} operations · ~{perCycle:F1} per cycle fit the timed window");
            if (this.controller.FrozenCapture?.DetailView is { RecordCount: > 0, Dropped: 0, Pending: 0 } prior && prior.Groups == selected)
            {
                var duration = (prior.CutoffTick - prior.StartTick) / (double)prior.Frequency;
                var estimate = duration * DetailBuffer.Capacity / (prior.RecordCount + (double)prior.Evicted);
                if (estimate < this.captureDurationSeconds)
                    ImGui.TextWrapped($"At the last capture's rate, detail history holds about {estimate:F1} s. Reduce the selected probes or shorten the timed run.");
            }
        }

        if (this.captureGpuTiming)
            ImGui.TextWrapped("GPU timing samples D3D11 commands and checks for device loss around custom callbacks. It requires CPU probes for construction, rendering, readbacks and blur. These checks can affect timing."u8);

        using var popup = ImRaii.Popup(popupId);
        if (!popup)
            return;

        if (ImGui.Button(this.captureGpuTiming ? "Required only"u8 : "Off"u8))
            this.captureDetails = DetailGroup.None;
        ImGui.SameLine();
        if (ImGui.Button("Core"u8))
            this.captureDetails = DetailGroup.Core;
        ImGui.SameLine();
        if (ImGui.Button("All"u8))
            this.captureDetails = DetailGroup.All;
        ImGui.Separator();
        using (ImRaii.Disabled((this.captureDetails & ~DetailGroup.Construction) != 0))
            Toggle("Construction and replay"u8, DetailGroup.Construction);
        Toggle("Plugin Draw and Update"u8, DetailGroup.Plugins);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Keeps slow callbacks, window opening stages and framework work in the local frozen capture."u8);

        Toggle("Renderer and callbacks"u8, DetailGroup.Renderer);
        Toggle("Synchronization"u8, DetailGroup.Synchronization);
        Toggle("Queue latency"u8, DetailGroup.Queue);
        Toggle("Secondary viewport freshness"u8, DetailGroup.Secondary);
        Toggle("Readbacks"u8, DetailGroup.Readback);
        Toggle("Blur"u8, DetailGroup.Blur);
        Toggle("Resource retirement"u8, DetailGroup.Retirement);
        using var wrap = ImRaii.TextWrapPos(28 * ImGui.GetFontSize());
        ImGui.TextUnformatted("All groups include construction and replay. Probes add overhead during capture. High callback counts shorten detail history independently of Summary."u8);
        if (ImGui.Button("Done"u8))
            ImGui.CloseCurrentPopup();

        void Toggle(ReadOnlySpan<byte> label, DetailGroup group)
        {
            using var disabled = (required & group) != 0 ? ImRaii.Disabled() : null;
            var enabled = ((this.captureDetails | required) & group) != 0;
            if (ImGui.Checkbox(label, ref enabled))
                this.captureDetails = enabled ? this.captureDetails | group | DetailGroup.Construction : this.captureDetails & ~group;
        }
    }
}
