using Dalamud.Game;
using Dalamud.Interface;

namespace Dalamud.Utility.Timing;

internal sealed partial record FrameTimingCaptureSettings
{
    /// <summary>Samples legacy tracking toggles and provenance for the current capture options.</summary>
    /// <param name="targetRate">The analysis target rate in entries per second.</param>
    /// <param name="effectivePresentationSource">The current installed overlay callback source.</param>
    /// <returns>The sampled capture settings.</returns>
    internal static FrameTimingCaptureSettings FromRuntime(double targetRate, FrameTimingSource effectivePresentationSource) =>
        new(
            targetRate,
            effectivePresentationSource,
            UiBuilder.DoStats,
            Framework.StatsEnabled,
            Versioning.GetAssemblyVersion(),
            Versioning.GetGitHash(),
            Versioning.GetScmVersion());
}
