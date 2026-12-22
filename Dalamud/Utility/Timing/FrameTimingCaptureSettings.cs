using System.Text.Json.Serialization;

using Dalamud.Interface.Internal.ReShadeHandling;

namespace Dalamud.Utility.Timing;

/// <summary>Analysis, presentation, legacy tracking and build metadata sampled for a capture.</summary>
/// <param name="TargetRate">The target callback rate used for the frame budget.</param>
/// <param name="EffectivePresentationSource">The active overlay hook or event, when known.</param>
/// <param name="DrawTrackingEnabled">Whether legacy per-plugin Draw timing was enabled.</param>
/// <param name="FrameworkTrackingEnabled">Whether legacy framework update timing was enabled.</param>
/// <param name="BuildVersion">The Dalamud assembly version.</param>
/// <param name="Revision">The revision reported by the build, when available.</param>
/// <param name="ScmVersion">The version or build description reported by the build.</param>
internal sealed partial record FrameTimingCaptureSettings(
    double TargetRate,
    FrameTimingSource EffectivePresentationSource,
    bool DrawTrackingEnabled,
    bool FrameworkTrackingEnabled,
    string BuildVersion,
    string? Revision,
    string? ScmVersion)
{
    /// <summary>Gets the session state at arming, independent of later measured changes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReShadeRoute? Route { get; init; }
}

/// <summary>Operator notes for matching capture conditions and recording deliberate control closure.</summary>
/// <param name="Workload">The workload, including settings and warmup as appropriate.</param>
/// <param name="Machine">The host, graphics stack and machine details relevant to comparison.</param>
/// <param name="ConfirmClosedControls">Whether the operator confirmed closing the monitor and its dialogs and hiding the Debug menu.</param>
internal sealed record FrameTimingCaptureNotes(string Workload, string Machine, bool ConfirmClosedControls);
