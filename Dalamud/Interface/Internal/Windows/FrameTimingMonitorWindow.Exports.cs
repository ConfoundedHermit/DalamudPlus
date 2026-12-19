using System;
using System.IO;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility.Timing;

namespace Dalamud.Interface.Internal.Windows;

/// <summary>Separate local destinations for each capture source and export mode.</summary>
internal sealed partial class FrameTimingMonitorWindow
{
    private static string ExportMode(bool sanitize) => sanitize ? "Sanitized" : "Standard";

    private static void DrawSharingHelp()
    {
        ImGui.SameLine();
        if (ImGui.SmallButton("What is shared?"u8))
            ImGui.OpenPopup("Sharing a capture"u8);

        if (!ImGui.IsPopupOpen("Sharing a capture"u8))
            return;

        using var popup = ImRaii.Popup("Sharing a capture"u8);
        if (!popup)
            return;

        using var wrap = ImRaii.TextWrapPos(32 * ImGui.GetFontSize());
        ImGui.TextUnformatted("Sanitized files omit workload, machine and graphics notes, local build timestamps and custom build text. Original IDs are replaced within each file. Your local original and earlier files keep their details."u8);
        ImGui.TextUnformatted("The file keeps the qualification explanation, recorded plugin names, Dalamud version, recognized release tags and Git hashes. A unique revision can identify a private build. Clock frequencies and timing patterns can link runs. Filenames, logs and screenshots can also identify you."u8);
        ImGui.TextUnformatted("For plugin diagnosis, open Contributor probes and select Plugin Draw and Update before starting. Summary with probes off shows cadence and elapsed times without plugin attribution."u8);
        ImGui.TextUnformatted("Check the Sanitized v1 label, presentation routes, build and plugins in Inspect before sharing. Recipients need a reader that supports the recorded collector version."u8);
        if (ImGui.Button("Close"u8))
            ImGui.CloseCurrentPopup();
    }

    private static void DrawSanitizedDisclosure() =>
        ImGui.TextWrapped("Sanitized copies omit user notes and replace original IDs. They keep recorded plugin names, presentation routes, the Dalamud version, recognized release tags, Git hashes, qualification and timings. Review the build and plugins before sharing."u8);

    private static void DrawSharedPluginNames(FrameTimingDetailProjection? data)
    {
        if (data is null || data.Owners.IsEmpty)
        {
            ImGui.TextWrapped("No plugin names in this file. For plugin attribution, select Plugin Draw and Update under Contributor probes before recording."u8);
            return;
        }

        ImGui.TextWrapped($"Review the plugin names before sharing. Recorded loads · {data.Owners.Length:N0}");
        using var table = ImRaii.Table(
            "Shared plugin names"u8, 2, TableFlags | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
            new Vector2(0, (3 + Math.Min(6, data.Owners.Length)) * ImGui.GetTextLineHeightWithSpacing()),
            Math.Max(ImGui.GetContentRegionAvail().X, (DetailOwner.MaxLabelLength + 8) * ImGui.GetFontSize()));
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(1, 1);
        ImGui.TableSetupColumn("Load ID"u8, ImGuiTableColumnFlags.WidthFixed, 6 * ImGui.GetFontSize());
        ImGui.TableSetupColumn("Plugin name"u8);
        ImGui.TableHeadersRow();
        ImGuiClip.ClippedDraw(data.Owners, static owner =>
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{owner.Generation}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(owner.Label);
        }, -1f);
    }

    private static void DrawExportResult(string source, bool sanitize, string? destination, string? saved, string? error)
    {
        if (error is not null)
        {
            ImGui.TextWrapped($"{source} · {ExportMode(sanitize)} · {destination}");
            ImGui.TextWrapped(error);
        }
        else if (saved is not null)
        {
            ImGui.TextWrapped($"{source} · {(sanitize ? "Saved sanitized copy" : "Saved capture")} · {saved}");
        }
        else if (destination is not null)
        {
            ImGui.TextWrapped($"{source} · Exporting · {ExportMode(sanitize)} · {destination}");
        }
    }

    private ExportDestination NewStandardAutomaticDestination() =>
        this.captureExportDirectory is { Length: > 0 } directory
            ? new(Path.Combine(directory, $"dalamud-frame-timing-{Guid.NewGuid():N}.frametime"))
            : new(string.Empty);

    private ExportDestination NewSanitizedDestination() =>
        new(Path.Combine(this.captureExportDirectory ?? string.Empty, $"dalamud-frame-timing-sanitized-{Guid.NewGuid():N}.frametime"));

    private void DrawExportControls(FrameTimingFrozenCapture capture)
    {
        if (!this.controller.IsExportingCapture)
        {
            if (!capture.Options.Sanitize)
            {
                var standard = this.standardExport ??= new(Path.Combine(
                    this.captureExportDirectory ?? string.Empty, $"dalamud-frame-timing-{capture.Summary.SessionId}-{capture.Summary.RetainedFromTick}.frametime"));
                if (standard.Draw("Export path"u8, sanitize: false))
                    this.controller.ClearExportResult();
                using (ImRaii.Disabled(this.controller.HasCaptureWork || this.controller.IsComparingCaptures || standard.Resolved is null))
                {
                    if (ImGui.Button("Export frozen capture"u8) && standard.Resolved is { } path)
                        this.controller.ExportCapture(capture, path, this.GetExportNotes());
                }
            }

            if (!this.controller.SanitizeCaptures)
                DrawSanitizedDisclosure();
            var sanitized = this.sanitizedExport ??= this.NewSanitizedDestination();
            if (sanitized.Draw("Sanitized export path"u8, sanitize: true))
                this.controller.ClearExportResult();
            using (ImRaii.Disabled(this.controller.HasCaptureWork || this.controller.IsComparingCaptures || sanitized.Resolved is null))
            {
                if (ImGui.Button(capture.Options.Sanitize ? "Export frozen capture"u8 : "Export sanitized copy"u8) && sanitized.Resolved is { } path)
                {
                    this.controller.ExportCapture(capture, path, this.GetExportNotes(), sanitize: true);
                    if (!sanitized.Edited)
                        this.sanitizedExport = null;
                }
            }
        }

        if (this.controller.ExportDestination is { } destination)
        {
            DrawExportResult($"Frozen capture #{capture.Identity}", this.controller.ExportSanitized, destination,
                             this.controller.ExportedCapturePath, this.controller.CaptureExportError);
        }
    }

    private void DrawConversionControls(FrameTimingCaptureProjection capture)
    {
        if (capture.ConversionUnavailableReason is { } reason)
        {
            ImGui.TextWrapped(reason);
            if (capture.Metadata.IsSanitized)
            {
                ImGui.TextWrapped("Inspect shows a limited preview. The label verifies the file format and cannot guarantee anonymity."u8);
                DrawSharedPluginNames(capture.Metadata.Details);
            }

            return;
        }

        if (!this.controller.IsConvertingInspection)
        {
            DrawSanitizedDisclosure();
            ImGui.TextWrapped("A unique build or timing pattern can identify a run. Check the copy in Inspect before sharing. Recipients need a reader that supports this collector version."u8);
            var destination = this.conversion ??= this.NewSanitizedDestination();
            if (destination.Draw("Sanitized copy path"u8, sanitize: true))
                this.controller.ClearConversionResult();
            using (ImRaii.Disabled(!this.controller.CanConvertInspection || destination.Resolved is null))
            {
                if (ImGui.Button("Export sanitized copy##Inspected"u8) && destination.Resolved is { } path &&
                    this.controller.TryConvertInspection(path) && !destination.Edited)
                    this.conversion = null;
            }
        }

        DrawExportResult("Inspected capture", true, this.controller.ConversionDestination,
                         this.controller.ConvertedCapturePath, this.controller.ConversionError);
        ImGui.Separator();
    }

    private sealed class ExportDestination(string initial)
    {
        private string text = initial;

        internal string? Resolved { get; private set; } = Resolve(initial);

        internal bool Edited { get; private set; }

        internal bool Draw(ReadOnlySpan<byte> label, bool sanitize)
        {
            var changed = ImGui.InputText(label, ref this.text, MaximumPathLength);
            if (changed)
            {
                this.Resolved = Resolve(this.text);
                this.Edited = true;
            }

            if (this.Resolved is { } path)
                ImGui.TextWrapped($"{ExportMode(sanitize)} destination · {path}");
            else
                ImGui.TextWrapped("Choose a new .frametime file in an existing folder."u8);
            return changed;
        }

        private static string? Resolve(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return null;

            // Bind relative names to the preview directory. Leave normalization to the worker.
            // On Windows even GetFullPath can consult a remote filesystem when expanding a short name.
            try
            {
                var path = Path.IsPathRooted(input) ? input : Path.Combine(Environment.CurrentDirectory, input);
                return path.Length <= MaximumPathLength && Path.IsPathFullyQualified(path) ? path : null;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                return null;
            }
        }
    }
}
