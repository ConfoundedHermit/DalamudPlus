using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dalamud.Utility.Timing;

/// <summary>Validates collector-specific presentation evidence and streams the bounded route history.</summary>
internal static partial class FrameTimingCaptureFile
{
    private static bool SupportsRoutes(int version) => version is CollectorVersion or GpuCollectorVersion;

    private static bool SupportsSource(int version, FrameTimingSource source) =>
        Enum.IsDefined(source) && (source <= FrameTimingSource.ReShadeOverlay || SupportsRoutes(version));

    private static bool IsOverlay(FrameTimingSource source) =>
        source is FrameTimingSource.DxgiPresent or FrameTimingSource.LegacyReShadePresent or FrameTimingSource.ReShadePresent or
            FrameTimingSource.ReShadeOverlay or FrameTimingSource.GameOverlay or FrameTimingSource.ReShadeLatePresent;

    private static bool ValidRole(FrameTimingSource source, FrameTimingRole role) => role switch
    {
        FrameTimingRole.Unknown => true,
        FrameTimingRole.Draw => IsOverlay(source),
        FrameTimingRole.Observation => source is FrameTimingSource.ReShadePresent or FrameTimingSource.ReShadeLatePresent or FrameTimingSource.ReShadeOverlay,
        FrameTimingRole.Correlation => source == FrameTimingSource.ReShadePresent,
        _ => false,
    };

    private static CaptureHeader ReadHeader(CaptureLines lines)
    {
        var json = ReadLine<JsonElement>(lines);
        try
        {
            var header = json.Deserialize<CaptureHeader>(JsonOptions) ?? throw new InvalidDataException("Missing capture header.");
            if ((header.Routes is null && json.TryGetProperty("routes", out _)) ||
                (header.Options.Settings.Route is null && json.GetProperty("options").GetProperty("settings").TryGetProperty("route", out _)))
                throw new InvalidDataException("Unexpected null presentation metadata.");
            return header;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed frame timing capture data.", ex);
        }
    }

    private static void ValidateRouteHeader(CaptureHeader header)
    {
        var settings = header.Options.Settings;
        if (!SupportsSource(header.CollectorVersion, settings.EffectivePresentationSource) ||
            (!SupportsRoutes(header.CollectorVersion) && (header.Routes != null || settings.Route != null)) ||
            (settings.Route is { } route && (route.Source != settings.EffectivePresentationSource || route.Strikes is < 0 or > 2)))
            throw new InvalidDataException("Invalid presentation metadata for this collector.");

        if (header.Routes is { } routes &&
            (routes.Count is < 0 or > FrameTimingRoutes.MaximumChanges ||
             (routes.UncertainFromTick is { } uncertain && (uncertain < header.StartTick || uncertain >= header.CutoffTick))))
            throw new InvalidDataException("Invalid presentation route bounds.");
    }

    private static FrameTimingRoutes? ReadRoutes(CaptureLines lines, CaptureHeader header)
    {
        if (!SupportsRoutes(header.CollectorVersion))
            return null;

        var rows = ImmutableArray.CreateBuilder<FrameTimingRouteChange>(header.Routes?.Count ?? 0);
        var previous = header.StartTick - 1;
        while (rows.Count < rows.Capacity)
        {
            var row = ReadLine<FrameTimingRouteChange>(lines);
            ValidateRouteChange(row, header, previous);
            rows.Add(row);
            previous = row.Tick;
        }

        return new(rows.MoveToImmutable(), header.Routes?.UncertainFromTick);
    }

    private static void ValidateRouteChange(FrameTimingRouteChange row, CaptureHeader header, long previous)
    {
        if (row.Tick <= previous || row.Tick >= header.CutoffTick || row.State is null || row.State.Strikes is < 0 or > 2)
            throw new InvalidDataException("Invalid presentation route change.");
    }

    private static JsonSerializerOptions CreateLegacyOptions()
    {
        var options = new JsonSerializerOptions(JsonOptions);
        options.Converters.Insert(0, new UnsupportedRole());
        return options;
    }

    private sealed record RouteHeader(int Count, long? UncertainFromTick)
    {
        internal static RouteHeader? FromSummary(FrameTimingSummary summary) =>
            summary.Routes is { } routes && (!routes.Changes.IsEmpty || routes.UncertainFromTick.HasValue)
                ? new(routes.Changes.Length, routes.UncertainFromTick)
                : null;
    }

    // A missing role in a legacy file is valid. An explicitly written default is not.
    private sealed class UnsupportedRole : JsonConverter<FrameTimingRole>
    {
        public override FrameTimingRole Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new JsonException("Callback roles are unavailable in this collector.");

        public override void Write(Utf8JsonWriter writer, FrameTimingRole value, JsonSerializerOptions options) =>
            throw new JsonException("Callback roles are unavailable in this collector.");
    }
}
