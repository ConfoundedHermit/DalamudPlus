using System;
using System.Collections.Immutable;

namespace Dalamud.Utility.Timing;

/// <summary>Conditions that limit interpretation of observed comparisons.</summary>
internal enum FrameTimingComparisonLimit
{
    /// <summary>The captures have different collector provenance despite compatible metric definitions.</summary>
    CollectorVersionsDiffer,

    /// <summary>The reader skipped collector-specific validation for the baseline's unrecognized collector.</summary>
    BaselineCollectorValidationReduced,

    /// <summary>The reader skipped collector-specific validation for the candidate's unrecognized collector.</summary>
    CandidateCollectorValidationReduced,

    /// <summary>The baseline withholds operator notes.</summary>
    BaselineSanitized,

    /// <summary>The candidate withholds operator notes.</summary>
    CandidateSanitized,

    /// <summary>At least one build lacks revision metadata.</summary>
    RevisionUnavailable,

    /// <summary>The effective presentation hooks or events differ.</summary>
    PresentationSourcesDiffer,

    /// <summary>Neither capture identified an effective presentation source.</summary>
    PresentationSourceUnknown,

    /// <summary>Over-budget counts use different target budgets.</summary>
    TargetRatesDiffer,

    /// <summary>Matching arm-time legacy tracking samples do not establish matching settings during measurement.</summary>
    LegacyTrackingNotRecordedDuringCapture,

    /// <summary>Legacy Draw or Framework tracking samples differ at arm time.</summary>
    LegacyTrackingSamplesDiffer,

    /// <summary>The capture record capacities differ.</summary>
    CapacitiesDiffer,

    /// <summary>The requested durations or lead-ins differ.</summary>
    RequestedTimingDiffers,

    /// <summary>The measured durations or stop reasons differ.</summary>
    ActualTimingDiffers,

    /// <summary>Observed samples are not a complete workload distribution for at least one capture.</summary>
    IncompleteCoverage,

    /// <summary>Closed-window qualification was not demonstrated for both captures.</summary>
    ClosedWindowNotQualified,

    /// <summary>At least one operator did not confirm closed controls.</summary>
    OperatorConfirmationMissing,

    /// <summary>The operator workload or machine notes differ.</summary>
    OperatorNotesDiffer,

    /// <summary>The selected contributor probes differ.</summary>
    ContributorGroupsDiffer,

    /// <summary>Contributor observations or owner mappings are incomplete in at least one capture.</summary>
    IncompleteContributorCoverage,

    /// <summary>Only one capture sampled GPU work.</summary>
    GpuTimingDiffers,

    /// <summary>GPU observations were lost independently of CPU recording.</summary>
    IncompleteGpuCoverage,

    /// <summary>Raw overlay entries and matched main deliveries have different denominators.</summary>
    CadenceMeasuresDiffer,

    /// <summary>At least one measured range used more than one route.</summary>
    MixedRoutes,

    /// <summary>Route boundaries or delivery attribution could not be established.</summary>
    RouteUncertain,

    /// <summary>Some callback measurements lack a comparable listener role.</summary>
    UnknownRoles,
}

/// <summary>The boundary and thread of an entry without a retained completion.</summary>
internal readonly record struct FrameTimingComparisonUnfinishedEntry(FrameTimingSpan Span, int ThreadId);

/// <summary>Observed inclusive elapsed spans for one source and boundary.</summary>
internal readonly record struct FrameTimingComparisonPhase(
    FrameTimingSource Source, FrameTimingSpan Span, FrameTimingStatistics Statistics, FrameTimingRole Role = FrameTimingRole.Unknown);

/// <summary>Observed Main UI age and aggregate replay counters in one capture.</summary>
internal readonly record struct FrameTimingComparisonReplay(
    FrameTimingStatistics MainUiAge, int UnknownAges, int ReadyAttempts, int Publications, int CompletedReplays, int UnknownSnapshots);

/// <summary>Comparison of elapsed samples grouped by source and inclusive span boundary.</summary>
internal readonly record struct FrameTimingComparisonPhaseRow(
    FrameTimingSource Source, FrameTimingSpan Span, FrameTimingComparedStatistics Statistics, FrameTimingRole Role = FrameTimingRole.Unknown);

/// <summary>Comparison of Main UI age and replay activity.</summary>
internal readonly record struct FrameTimingComparisonReplayRow(
    FrameTimingComparisonReplay Baseline, FrameTimingComparisonReplay Candidate, bool SuppressDeltas = false)
{
    /// <summary>Gets Main UI age statistics for completed replay measurements.</summary>
    internal FrameTimingComparedStatistics MainUiAge => new(this.Baseline.MainUiAge, this.Candidate.MainUiAge, SuppressDeltas: this.SuppressDeltas);

    /// <summary>Gets the counts of replay measurements with unknown age.</summary>
    internal FrameTimingComparedCount UnknownAges => new(this.Baseline.UnknownAges, this.Candidate.UnknownAges, this.SuppressDeltas);

    /// <summary>Gets the counts of observed ready attempts.</summary>
    internal FrameTimingComparedCount ReadyAttempts => new(this.Baseline.ReadyAttempts, this.Candidate.ReadyAttempts, this.SuppressDeltas);

    /// <summary>Gets the counts of observed publications.</summary>
    internal FrameTimingComparedCount Publications => new(this.Baseline.Publications, this.Candidate.Publications);

    /// <summary>Gets the counts of completed replays.</summary>
    internal FrameTimingComparedCount CompletedReplays => new(this.Baseline.CompletedReplays, this.Candidate.CompletedReplays, this.SuppressDeltas);

    /// <summary>Gets the counts of completed replays with unknown snapshot identity.</summary>
    internal FrameTimingComparedCount UnknownSnapshots => new(this.Baseline.UnknownSnapshots, this.Candidate.UnknownSnapshots, this.SuppressDeltas);
}

/// <summary>Comparison of the observed distribution of a timing series.</summary>
internal readonly record struct FrameTimingComparedStatistics(
    FrameTimingStatistics? Baseline, FrameTimingStatistics? Candidate, bool BudgetApplies = false, bool SuppressDeltas = false)
{
    /// <summary>Gets the observed sample counts.</summary>
    internal FrameTimingComparedCount Count => new(this.Baseline?.Count, this.Candidate?.Count, this.SuppressDeltas);

    /// <summary>Gets the median measurements in milliseconds.</summary>
    internal FrameTimingComparedMeasurement P50 => new(this.Baseline?.P50, this.Candidate?.P50, this.SuppressDeltas);

    /// <summary>Gets the 95th percentiles in milliseconds.</summary>
    internal FrameTimingComparedMeasurement P95 => new(this.Baseline?.P95, this.Candidate?.P95, this.SuppressDeltas);

    /// <summary>Gets the 99th percentiles in milliseconds.</summary>
    internal FrameTimingComparedMeasurement P99 => new(this.Baseline?.P99, this.Candidate?.P99, this.SuppressDeltas);

    /// <summary>Gets the maxima in milliseconds.</summary>
    internal FrameTimingComparedMeasurement Max => new(this.Baseline?.Max, this.Candidate?.Max, this.SuppressDeltas);

    /// <summary>Gets exceedance counts against each capture's own budget, when applicable to the series.</summary>
    internal FrameTimingComparedCount OverBudget =>
        this.BudgetApplies ? new(this.Baseline?.OverBudget, this.Candidate?.OverBudget, this.SuppressDeltas) : default;
}

/// <summary>Observed counts, with null distinguishing an unavailable or inapplicable count from zero.</summary>
internal readonly record struct FrameTimingComparedCount(int? Baseline, int? Candidate, bool SuppressDelta = false)
{
    /// <summary>Gets candidate minus baseline when both counts are available.</summary>
    internal int? Delta => this.SuppressDelta ? null : this.Candidate - this.Baseline;
}

/// <summary>Observed times in milliseconds, with null distinguishing unavailable data from zero.</summary>
internal readonly record struct FrameTimingComparedMeasurement(double? Baseline, double? Candidate, bool SuppressDelta = false)
{
    /// <summary>Gets candidate minus baseline in milliseconds when both measurements are available.</summary>
    internal double? Delta => this.SuppressDelta ? null : this.Candidate - this.Baseline;

    /// <summary>Gets the percentage change when both values are available and the baseline is nonzero.</summary>
    internal double? PercentChange => this.Baseline is { } baseline && baseline != 0 && this.Delta is { } delta
                                          ? (delta / baseline) * 100
                                          : null;
}

/// <summary>Capture metadata needed to interpret observed statistics without keeping the underlying capture.</summary>
/// <remarks>Reduced collector validation describes the import checks, independently of the recorded coverage.</remarks>
internal sealed record FrameTimingComparisonMetadata(
    int CollectorVersion,
    bool HasReducedCollectorValidation,
    long ClockFrequency,
    FrameTimingCaptureSettings Settings,
    FrameTimingCaptureNotes Notes,
    FrameTimingCaptureQualification Qualification,
    TimeSpan? RequestedDuration,
    TimeSpan LeadIn,
    double DurationSeconds,
    double BudgetMilliseconds,
    FrameTimingCaptureStopReason StopReason,
    bool CoverageComplete,
    int RecordCount,
    int Capacity,
    long DroppedRecords,
    int UnreadRecords)
{
    /// <summary>Gets a value indicating whether this file passed sanitized v1 validation.</summary>
    internal bool IsSanitized { get; init; }

    /// <summary>Gets measured route evidence separately from the source at arming.</summary>
    internal FrameTimingPresentation Presentation { get; init; } = FrameTimingPresentation.Legacy;

    /// <summary>Gets the observed native display Present failures in the measured range, if any.</summary>
    internal FrameTimingDisplayPresentFailures? DisplayPresentFailures { get; init; }

    /// <summary>Gets the compact cutoff evidence retained after releasing the raw records.</summary>
    internal FrameTimingRecovery Recovery { get; init; } = FrameTimingRecovery.Empty;

    /// <summary>Gets bounded contributor evidence when captured, independent of Summary coverage.</summary>
    internal FrameTimingDetailProjection? Details { get; init; }

    /// <summary>Gets the bounded GPU submissions and status at cutoff, if requested.</summary>
    internal FrameTimingGpu? Gpu { get; init; }
}

/// <summary>The immutable comparison input for one capture.</summary>
internal sealed record FrameTimingCaptureProjection(
    FrameTimingComparisonMetadata Metadata,
    ImmutableArray<FrameTimingComparisonCadence> Cadence,
    ImmutableArray<FrameTimingComparisonPhase> Phases,
    FrameTimingComparisonReplay Replay)
{
    /// <summary>Gets a value indicating whether this is the original capture in the recorder's frozen slot.</summary>
    internal bool IsLocalOriginal { get; init; }

    /// <summary>Gets the resolved source path for conversion after Inspect.</summary>
    internal string? InspectedPath { get; init; }

    /// <summary>Gets the in-memory content digest for conversion after Inspect.</summary>
    internal byte[]? Digest { get; init; }

    /// <summary>Gets the reason this preview cannot be converted, or null if conversion is available.</summary>
    internal string? ConversionUnavailableReason => this.Metadata switch
    {
        { IsSanitized: true } => "This file is already sanitized. Removed details cannot be recovered.",
        { HasReducedCollectorValidation: true } => "The collector is unrecognized. Conversion requires full validation.",
        _ when !FrameTimingCaptureFile.SupportsSanitization(this.Metadata.CollectorVersion) =>
            "Conversion requires a standard file from collector 5, 6, 7 or 8.",
        _ when this.Digest is null || this.InspectedPath is null => "Inspect the saved capture before converting it.",
        _ => null,
    };
}

/// <summary>Observed cadence and endpoint evidence for one relevant source in a capture.</summary>
/// <remarks>A trailing gap is a lower bound only when endpoint coverage is intact. Otherwise it is time since the last observed entry.</remarks>
internal sealed record FrameTimingComparisonCadence(
    FrameTimingSource Source,
    FrameTimingStatistics Statistics,
    int EntryCount,
    int UnconfirmedIntervalCount,
    bool CoverageComplete,
    double? TrailingGapMilliseconds,
    bool TrailingGapIsLowerBound,
    FrameTimingComparisonUnfinishedEntry? UnfinishedEntry,
    FrameTimingMeasure Measure = FrameTimingMeasure.Raw);

/// <summary>Relative values and limits for a pair of captures, with no raw records or plot data.</summary>
internal sealed record FrameTimingCaptureComparisonResult(
    FrameTimingComparisonMetadata Baseline,
    FrameTimingComparisonMetadata Candidate,
    ImmutableArray<FrameTimingComparisonCadenceRow> Cadence,
    ImmutableArray<FrameTimingComparisonPhaseRow> Phases,
    FrameTimingComparisonReplayRow Replay,
    ImmutableArray<FrameTimingComparisonLimit> Limits)
{
    /// <summary>Gets a value indicating whether the candidate shows local details, regardless of export mode.</summary>
    internal bool CandidateIsLocalOriginal { get; init; }
}

/// <summary>Cadence for the same source in two captures, with an unavailable side represented by null.</summary>
internal sealed record FrameTimingComparisonCadenceRow(
    FrameTimingSource Source, FrameTimingComparisonCadence? Baseline, FrameTimingComparisonCadence? Candidate,
    FrameTimingMeasure Measure = FrameTimingMeasure.Raw, bool SuppressDeltas = false)
{
    /// <summary>Gets statistics for complete adjacent intervals, excluding the trailing gaps.</summary>
    internal FrameTimingComparedStatistics Statistics =>
        new(this.Baseline?.Statistics, this.Candidate?.Statistics, BudgetApplies: true, SuppressDeltas: this.SuppressDeltas);

    /// <summary>Gets measured entries in each capture.</summary>
    internal FrameTimingComparedCount Entries => new(this.Baseline?.EntryCount, this.Candidate?.EntryCount, this.SuppressDeltas);

    /// <summary>Gets expected adjacent pairs with incomplete evidence.</summary>
    internal FrameTimingComparedCount UnconfirmedIntervals =>
        new(this.Baseline?.UnconfirmedIntervalCount, this.Candidate?.UnconfirmedIntervalCount, this.SuppressDeltas);

    /// <summary>Gets the observed time from each last entry to its cutoff, separate from completed intervals.</summary>
    internal FrameTimingComparedMeasurement TrailingGap =>
        new(this.Baseline?.TrailingGapMilliseconds, this.Candidate?.TrailingGapMilliseconds, this.SuppressDeltas);
}
