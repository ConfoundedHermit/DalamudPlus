using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>Projects frozen captures into compact data for comparison without retaining their raw records.</summary>
internal static class FrameTimingCaptureComparison
{
    /// <summary>Loads a validated capture and returns its metadata and exact full-range statistics.</summary>
    /// <param name="path">The saved capture path.</param>
    /// <param name="cancellationToken">Cancels import and analysis between bounded operations.</param>
    /// <returns>The compact capture projection.</returns>
    internal static FrameTimingCaptureProjection Read(string path, CancellationToken cancellationToken) =>
        Analyze(FrameTimingCaptureFile.Read(path, cancellationToken), cancellationToken);

    /// <summary>Inspects one file and binds any later conversion to the bytes validated here.</summary>
    /// <param name="path">The saved capture path.</param>
    /// <param name="cancellationToken">Cancels import and analysis between bounded operations.</param>
    /// <returns>The preview and, for an eligible source, its local conversion information.</returns>
    internal static FrameTimingCaptureProjection Inspect(string path, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        var (document, digest) = FrameTimingCaptureFile.ReadForInspection(fullPath, cancellationToken);
        var preview = Analyze(document, cancellationToken);
        return document.CanSanitize ? preview with { InspectedPath = fullPath, Digest = digest } : preview;
    }

    /// <summary>Analyzes a capture frozen by the current collector.</summary>
    /// <param name="capture">The frozen capture.</param>
    /// <param name="notes">Optional post-run notes, as used by export.</param>
    /// <returns>The compact capture projection.</returns>
    internal static FrameTimingCaptureProjection Analyze(FrameTimingFrozenCapture capture, FrameTimingCaptureNotes? notes = null) =>
        Analyze(capture, notes, CancellationToken.None);

    /// <summary>Analyzes a capture frozen by the current collector.</summary>
    /// <param name="capture">The frozen capture.</param>
    /// <param name="notes">Optional post-run notes, as used by export.</param>
    /// <param name="cancellationToken">Cancels analysis between bounded operations.</param>
    /// <returns>The compact capture projection.</returns>
    internal static FrameTimingCaptureProjection Analyze(
        FrameTimingFrozenCapture capture, FrameTimingCaptureNotes? notes, CancellationToken cancellationToken) =>
        Analyze(
            capture, FrameTimingCaptureFile.VersionFor(capture), hasReducedCollectorValidation: false,
            notes ?? capture.Options.Notes, isSanitized: false, cancellationToken) with { IsLocalOriginal = true };

    /// <summary>Compares two compact capture projections.</summary>
    /// <param name="baseline">The reference capture.</param>
    /// <param name="candidate">The capture measured against the reference.</param>
    /// <returns>Side-by-side statistics, deltas, and limits on their interpretation.</returns>
    internal static FrameTimingCaptureComparisonResult Compare(FrameTimingCaptureProjection baseline, FrameTimingCaptureProjection candidate)
    {
        var left = baseline.Metadata.Presentation;
        var right = candidate.Metadata.Presentation;
        var unknownRoute = (left.Measure == FrameTimingMeasure.Matched && left.Uncertain) ||
                           (right.Measure == FrameTimingMeasure.Matched && right.Uncertain);
        var baselineCadence = baseline.Cadence.ToDictionary(static series => (series.Source, series.Measure));
        var candidateCadence = candidate.Cadence.ToDictionary(static series => (series.Source, series.Measure));
        var cadence = baselineCadence.Keys.Union(candidateCadence.Keys).Order()
                                     .Select(key => new FrameTimingComparisonCadenceRow(
                                         key.Source, baselineCadence.GetValueOrDefault(key), candidateCadence.GetValueOrDefault(key),
                                         key.Measure, key.Measure == FrameTimingMeasure.Matched && unknownRoute))
                                     .ToImmutableArray();

        var baselinePhases = baseline.Phases.ToDictionary(static phase => (phase.Source, phase.Span, phase.Role), static phase => phase.Statistics);
        var candidatePhases = candidate.Phases.ToDictionary(static phase => (phase.Source, phase.Span, phase.Role), static phase => phase.Statistics);
        var phases = baselinePhases.Keys.Union(candidatePhases.Keys).Order()
                                   .Select(key => new FrameTimingComparisonPhaseRow(
                                       key.Source,
                                       key.Span,
                                       new(
                                           baselinePhases.TryGetValue(key, out var a) ? a : null,
                                           candidatePhases.TryGetValue(key, out var b) ? b : null,
                                           SuppressDeltas: key.Source >= FrameTimingSource.DxgiPresent &&
                                                           (key.Role is FrameTimingRole.Unknown or FrameTimingRole.Excluded || unknownRoute)),
                                       key.Role))
                                   .ToImmutableArray();

        return new(
            baseline.Metadata,
            candidate.Metadata,
            cadence,
            phases,
            new(baseline.Replay, candidate.Replay, unknownRoute || left.Mixed || right.Mixed || left.Measure != right.Measure),
            GetLimits(baseline.Metadata, candidate.Metadata, phases).ToImmutableArray())
        {
            CandidateIsLocalOriginal = candidate.IsLocalOriginal,
        };
    }

    private static FrameTimingCaptureProjection Analyze(FrameTimingCaptureDocument document, CancellationToken cancellationToken) =>
        Analyze(
            document.Capture, document.CollectorVersion, document.HasReducedCollectorValidation,
            document.Capture.Options.Notes, document.IsSanitized, cancellationToken);

    private static FrameTimingCaptureProjection Analyze(
        FrameTimingFrozenCapture capture, int collectorVersion, bool hasReducedCollectorValidation,
        FrameTimingCaptureNotes notes, bool isSanitized, CancellationToken cancellationToken)
    {
        var summary = capture.Summary;
        var options = capture.Options;
        var range = FrameTimingRange.Create(
            summary, summary.RetainedFromTick, summary.CutoffTick, options.Settings.TargetRate, plotBuckets: (1, 1, 1),
            cancellationToken: cancellationToken);
        var metadata = new FrameTimingComparisonMetadata(
            collectorVersion, hasReducedCollectorValidation, summary.ClockFrequency, options.Settings, notes,
            capture.Qualification, options.Duration, options.LeadIn,
            range.DurationSeconds, range.BudgetMilliseconds, capture.StopReason, range.CoverageComplete,
            summary.Records.Count, summary.Capacity, summary.DroppedRecords, summary.UnreadRecords)
        {
            IsSanitized = isSanitized,
            Presentation = range.Presentation,
            DisplayPresentFailures = range.DisplayPresentFailures,
            Recovery = capture.Recovery,
            Gpu = capture.Gpu,
            Details = capture.DetailView ?? (capture.Details is { } details ? FrameTimingDetailProjection.Create(details, summary, cancellationToken) : null),
        };

        // Retain only aggregate statistics and the small amount of evidence used to explain them.
        var cadence = range.Cadence.Where(view => view.Source is FrameTimingSource.FrameworkUpdate or FrameTimingSource.KernelPresent ||
                                                 view.Active || view.EntryCount > 0 ||
                                                 (view.Measure == FrameTimingMeasure.Raw && view.Source == options.Settings.EffectivePresentationSource))
                           .Select(static view => new FrameTimingComparisonCadence(
                               view.Source, view.Samples.Statistics, view.EntryCount, view.UnconfirmedIntervalCount, view.CoverageComplete,
                               view.TrailingGapMilliseconds, view.TrailingGapIsLowerBound,
                               view.UnfinishedEntry is { } entry ? new(entry.Span, entry.ThreadId) : null, view.Measure))
                           .ToImmutableArray();
        var phases = range.Phases.Select(static phase => new FrameTimingComparisonPhase(phase.Source, phase.Span, phase.Samples.Statistics, phase.Role))
                          .ToImmutableArray();
        return new(
            metadata,
            cadence,
            phases,
            new(range.MainUiAge.Statistics, range.UnknownReplayAges, range.ReadyAttempts, range.Publications,
                range.CompletedReplays, range.UnknownReplaySnapshots));
    }

    private static IEnumerable<FrameTimingComparisonLimit> GetLimits(
        FrameTimingComparisonMetadata a, FrameTimingComparisonMetadata b, ImmutableArray<FrameTimingComparisonPhaseRow> phases)
    {
        var left = a.Settings;
        var right = b.Settings;
        if (a.CollectorVersion != b.CollectorVersion)
            yield return FrameTimingComparisonLimit.CollectorVersionsDiffer;

        if (a.Presentation.Measure != b.Presentation.Measure)
            yield return FrameTimingComparisonLimit.CadenceMeasuresDiffer;

        if (a.Presentation.Mixed || b.Presentation.Mixed)
            yield return FrameTimingComparisonLimit.MixedRoutes;

        if (a.Presentation.Uncertain || b.Presentation.Uncertain)
            yield return FrameTimingComparisonLimit.RouteUncertain;

        if (phases.Any(static phase => phase.Source >= FrameTimingSource.DxgiPresent && phase.Role == FrameTimingRole.Unknown))
            yield return FrameTimingComparisonLimit.UnknownRoles;

        if (a.HasReducedCollectorValidation)
            yield return FrameTimingComparisonLimit.BaselineCollectorValidationReduced;

        if (b.HasReducedCollectorValidation)
            yield return FrameTimingComparisonLimit.CandidateCollectorValidationReduced;

        if (a.IsSanitized)
            yield return FrameTimingComparisonLimit.BaselineSanitized;

        if (b.IsSanitized)
            yield return FrameTimingComparisonLimit.CandidateSanitized;

        if (string.IsNullOrWhiteSpace(left.Revision) || left.Revision == "N/A" || string.IsNullOrWhiteSpace(right.Revision) || right.Revision == "N/A")
            yield return FrameTimingComparisonLimit.RevisionUnavailable;

        if (left.EffectivePresentationSource != right.EffectivePresentationSource ||
            (a.Presentation.Source != FrameTimingSource.None && b.Presentation.Source != FrameTimingSource.None &&
             a.Presentation.Source != b.Presentation.Source))
            yield return FrameTimingComparisonLimit.PresentationSourcesDiffer;
        else if (left.EffectivePresentationSource == FrameTimingSource.None)
            yield return FrameTimingComparisonLimit.PresentationSourceUnknown;

        if (left.TargetRate != right.TargetRate)
            yield return FrameTimingComparisonLimit.TargetRatesDiffer;

        yield return FrameTimingComparisonLimit.LegacyTrackingNotRecordedDuringCapture;
        if (left.DrawTrackingEnabled != right.DrawTrackingEnabled || left.FrameworkTrackingEnabled != right.FrameworkTrackingEnabled)
            yield return FrameTimingComparisonLimit.LegacyTrackingSamplesDiffer;

        if (a.Capacity != b.Capacity)
            yield return FrameTimingComparisonLimit.CapacitiesDiffer;

        if (a.RequestedDuration != b.RequestedDuration || a.LeadIn != b.LeadIn)
            yield return FrameTimingComparisonLimit.RequestedTimingDiffers;

        if (a.DurationSeconds != b.DurationSeconds || a.StopReason != b.StopReason)
            yield return FrameTimingComparisonLimit.ActualTimingDiffers;

        if (!a.CoverageComplete || !b.CoverageComplete)
            yield return FrameTimingComparisonLimit.IncompleteCoverage;

        if (a.Details?.Groups != b.Details?.Groups)
            yield return FrameTimingComparisonLimit.ContributorGroupsDiffer;

        if (a.Details is { Complete: false } || b.Details is { Complete: false })
            yield return FrameTimingComparisonLimit.IncompleteContributorCoverage;

        if ((a.Gpu is null) != (b.Gpu is null))
            yield return FrameTimingComparisonLimit.GpuTimingDiffers;

        if (a.Gpu is { Dropped: > 0 } or { Skipped: > 0 } || b.Gpu is { Dropped: > 0 } or { Skipped: > 0 })
            yield return FrameTimingComparisonLimit.IncompleteGpuCoverage;

        if (a.Qualification.Status != FrameTimingCaptureQualificationStatus.Qualified || b.Qualification.Status != FrameTimingCaptureQualificationStatus.Qualified)
            yield return FrameTimingComparisonLimit.ClosedWindowNotQualified;

        if (!a.Notes.ConfirmClosedControls || !b.Notes.ConfirmClosedControls)
            yield return FrameTimingComparisonLimit.OperatorConfirmationMissing;

        if (!a.IsSanitized && !b.IsSanitized && (a.Notes.Workload != b.Notes.Workload || a.Notes.Machine != b.Notes.Machine))
            yield return FrameTimingComparisonLimit.OperatorNotesDiffer;
    }
}
