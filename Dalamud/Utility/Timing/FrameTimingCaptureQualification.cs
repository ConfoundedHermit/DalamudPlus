using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>The automatic closed-window assessment of a frozen capture.</summary>
internal enum FrameTimingCaptureQualificationStatus
{
    /// <summary>The capture did not establish that the controls were hidden throughout the timed range.</summary>
    Unknown,

    /// <summary>The capture contains positive evidence of visible controls, monitor activity, or a stale replay.</summary>
    Affected,

    /// <summary>The controls and observed replays qualify with intact evidence.</summary>
    Qualified,
}

/// <summary>Closed-window evidence independent of operator confirmation.</summary>
/// <param name="Status">The automatic assessment.</param>
/// <param name="Reason">An explanation of the assessment.</param>
/// <param name="ObservedCloseTick">The observed controls closure, or an observed hidden build start when no transition was seen.</param>
/// <param name="VerifiedSnapshotId">The first observed successful hidden publication after closure.</param>
/// <param name="PublicationTick">The publication tick corresponding to <paramref name="VerifiedSnapshotId"/>.</param>
/// <param name="ReplayEntries">The number of renderer entries observed during the capture.</param>
internal sealed record FrameTimingCaptureQualification(
    FrameTimingCaptureQualificationStatus Status,
    string Reason,
    long? ObservedCloseTick,
    long? VerifiedSnapshotId,
    long? PublicationTick,
    int ReplayEntries)
{
    /// <summary>Assesses the immutable evidence without depending on frame or renderer completion.</summary>
    /// <param name="armedTick">The earliest observation tick for this capture, including its lead-in.</param>
    /// <param name="summary">The frozen records and coverage for the timed range.</param>
    /// <param name="leadInEvidence">Capture evidence before the timed range.</param>
    /// <param name="leadInCoverageComplete">Whether visibility and lead-in evidence were fully retained and placed in the range.</param>
    /// <param name="legacyAnalysisCarryover">Whether to reproduce the former handling of a start-tick idle point for import validation.</param>
    /// <returns>The assessment to display and export with the capture.</returns>
    internal static FrameTimingCaptureQualification Analyze(
        long armedTick,
        FrameTimingSummary summary,
        ImmutableArray<FrameTimingRecord> leadInEvidence,
        bool leadInCoverageComplete, bool legacyAnalysisCarryover = false) =>
        Analyze(armedTick, summary, leadInEvidence, leadInCoverageComplete, legacyAnalysisCarryover, CancellationToken.None);

    /// <summary>Assesses the immutable evidence without depending on frame or renderer completion.</summary>
    /// <param name="armedTick">The earliest observation tick for this capture, including its lead-in.</param>
    /// <param name="summary">The frozen records and coverage for the timed range.</param>
    /// <param name="leadInEvidence">Capture evidence before the timed range.</param>
    /// <param name="leadInCoverageComplete">Whether visibility and lead-in evidence were fully retained and placed in the range.</param>
    /// <param name="legacyAnalysisCarryover">Whether to reproduce the former handling of a start-tick idle point for import validation.</param>
    /// <param name="cancellationToken">Cancels analysis between bounded evidence passes.</param>
    /// <returns>The assessment to display and export with the capture.</returns>
    internal static FrameTimingCaptureQualification Analyze(
        long armedTick,
        FrameTimingSummary summary,
        ImmutableArray<FrameTimingRecord> leadInEvidence,
        bool leadInCoverageComplete, bool legacyAnalysisCarryover, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = summary.RetainedFromTick;
        var cutoff = summary.CutoffTick;
        FrameTimingRecord? visibleBeforeStart = null;
        var latestVisibleGeneration = 0L;
        var visibleInRange = false;
        var activityInRange = false;
        var analysisIdleAtStart = false;
        FrameTimingRecord? analysisBeforeStart = null;

        foreach (ref readonly var record in leadInEvidence.AsSpan())
        {
            if (record.Kind != FrameTimingRecordKind.Point || record.StartTick < armedTick || record.StartTick >= start)
                continue;

            if (record.Span == FrameTimingSpan.CaptureControlsVisible)
            {
                latestVisibleGeneration = Math.Max(latestVisibleGeneration, record.ControlsGeneration);
                if (visibleBeforeStart is not { } visible || CompareVisibility(record, record.StartTick, visible) > 0)
                    visibleBeforeStart = record;
            }

            if (record.Span is FrameTimingSpan.CaptureLiveAnalysisActive or FrameTimingSpan.CaptureLiveAnalysisIdle &&
                (analysisBeforeStart is null || (record.StartTick, record.OperationId).CompareTo(
                    (analysisBeforeStart.Value.StartTick, analysisBeforeStart.Value.OperationId)) > 0))
                analysisBeforeStart = record;
        }

        FrameTimingRecord? closure = null;
        FrameTimingRecord? publication = null;
        List<(FrameTimingRecord Record, long SnapshotId, long HiddenTick)>? publicationCandidates = null;
        Dictionary<long, long>? earliestFinalizations = null;
        cancellationToken.ThrowIfCancellationRequested();
        foreach (ref readonly var record in leadInEvidence.AsSpan())
        {
            ObserveClosure(record);
            CollectPublicationCandidate(record);
        }

        foreach (var block in summary.Records.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (ref readonly var record in block.Span)
            {
                if (record.Kind != FrameTimingRecordKind.Point || record.StartTick < start || record.StartTick >= cutoff)
                    continue;

                // A close strictly after the start proves visibility during measurement only when it replaced a visible state.
                visibleInRange |= record.Span == FrameTimingSpan.CaptureControlsVisible ||
                                  (record is { Span: FrameTimingSpan.CaptureControlsHidden, ControlsWereVisible: true } && record.StartTick > start);
                activityInRange |= record.Span is FrameTimingSpan.CaptureMonitorActivity or FrameTimingSpan.CaptureLiveAnalysisActive;
                analysisIdleAtStart |= record.Span == FrameTimingSpan.CaptureLiveAnalysisIdle && record.StartTick == start;
                ObserveClosure(record);
                CollectPublicationCandidate(record);
            }
        }

        if (publicationCandidates is not null)
        {
            // An age can establish finalization even when the hidden publication itself has no age.
            // Keep a bound only for snapshots that could provide hidden-build evidence.
            cancellationToken.ThrowIfCancellationRequested();
            foreach (ref readonly var record in leadInEvidence.AsSpan())
                ObserveFinalization(record);

            foreach (var block in summary.Records.Blocks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (ref readonly var record in block.Span)
                    ObserveFinalization(record);
            }

            for (var i = 0; i < publicationCandidates.Count; i++)
            {
                if ((i & 1023) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                var (record, snapshotId, hiddenTick) = publicationCandidates[i];
                if (hiddenTick > earliestFinalizations![snapshotId] ||
                    (closure is { } closed && !CanObserveAfter(record, hiddenTick, closed)))
                    continue;

                if (publication is null || record.StartTick < publication.Value.StartTick)
                    publication = record;
            }
        }

        var observedClose = closure?.StartTick;
        var replayEntries = 0;
        var unknownReplay = false;
        var staleReplay = false;
        foreach (var block in summary.Records.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (ref readonly var record in block.Span)
            {
                if (record is not { Kind: FrameTimingRecordKind.Point, Span: FrameTimingSpan.CaptureReplayEntry } ||
                    record.StartTick < start || record.StartTick >= cutoff)
                    continue;

                replayEntries++;
                unknownReplay |= record.SnapshotId is not > 0;

                // An explicitly observed close proves that UI finalized earlier was built before closure. The start of
                // a later hidden build alone cannot date closure closely enough for this comparison.
                staleReplay |= record.HasCaptureControls ||
                               (observedClose is { } close && close <= record.StartTick &&
                                record.SnapshotAgeTicks > record.StartTick - close) ||
                               (publication is { } fresh && fresh.StartTick <= record.StartTick &&
                                record.SnapshotId is > 0 && record.SnapshotId < fresh.SnapshotId);
            }
        }

        var complete = leadInCoverageComplete && summary.HasRecordCoverage(start, cutoff);
        cancellationToken.ThrowIfCancellationRequested();
        if (visibleInRange || (complete && visibleBeforeStart is not null &&
                               (observedClose ?? publication?.ControlsClosedTick ?? cutoff) > start))
            return Result(FrameTimingCaptureQualificationStatus.Affected, "The timing monitor or Debug menu was open during the capture.");
        // Idle records completion of the last analysis job. At the boundary it clears only the inferred carryover.
        if (activityInRange || (complete && (!analysisIdleAtStart || legacyAnalysisCarryover) &&
                               analysisBeforeStart is { Span: FrameTimingSpan.CaptureLiveAnalysisActive }))
            return Result(FrameTimingCaptureQualificationStatus.Affected, "Timing monitor draw or live analysis work was observed during the capture.");
        if (staleReplay)
            return Result(FrameTimingCaptureQualificationStatus.Affected, "A renderer entry used a snapshot from before the controls were verified hidden.");
        if (!complete)
            return Result(FrameTimingCaptureQualificationStatus.Unknown, "Lead-in or capture evidence may be incomplete.");
        if (publication is null || publication.Value.StartTick >= start)
            return Result(FrameTimingCaptureQualificationStatus.Unknown, "No snapshot built with the controls hidden was verified before the capture started.");
        if (replayEntries == 0 || unknownReplay)
            return Result(FrameTimingCaptureQualificationStatus.Unknown, "The capture does not identify every observed replay or contains no renderer entries.");

        return Result(FrameTimingCaptureQualificationStatus.Qualified, "The controls stayed hidden and observed renderer entries used verified fresh snapshots.");

        void ObserveClosure(in FrameTimingRecord record)
        {
            if (record is { Kind: FrameTimingRecordKind.Point, Span: FrameTimingSpan.CaptureControlsHidden } &&
                record.StartTick >= armedTick && record.StartTick < cutoff &&
                (visibleBeforeStart is not { } visible || CompareVisibility(record, record.StartTick, visible) >= 0) &&
                (closure is not { } closed || CompareVisibility(record, record.StartTick, closed) < 0))
                closure = record;
        }

        void CollectPublicationCandidate(in FrameTimingRecord record)
        {
            if (record is not { Kind: FrameTimingRecordKind.Point, Span: FrameTimingSpan.CaptureHiddenPublication, HasCaptureControls: false } ||
                record is not { SnapshotId: > 0 and var snapshotId, ControlsClosedTick: { } hiddenTick } ||
                hiddenTick < armedTick ||
                hiddenTick > record.StartTick || record.StartTick >= cutoff ||
                // A known generation describes one installed visibility state, regardless of clock order.
                (record.ControlsGeneration > 0 && record.ControlsGeneration <= latestVisibleGeneration) ||
                (visibleBeforeStart is { } visible && !CanObserveAfter(record, hiddenTick, visible)))
                return;

            (publicationCandidates ??= []).Add((record, snapshotId, hiddenTick));
            (earliestFinalizations ??= []).TryAdd(snapshotId, long.MaxValue);
        }

        void ObserveFinalization(in FrameTimingRecord record)
        {
            if (record is { StartTick: >= 0, SnapshotId: { } snapshotId, SnapshotAgeTicks: >= 0 and var age } &&
                record.StartTick >= armedTick && record.StartTick < cutoff &&
                earliestFinalizations!.TryGetValue(snapshotId, out var earliestTick))
                earliestFinalizations[snapshotId] = Math.Min(earliestTick, record.EffectiveSnapshotAgeSampleTick - age);
        }

        FrameTimingCaptureQualification Result(FrameTimingCaptureQualificationStatus status, string reason) =>
            new(status, reason, observedClose ?? publication?.ControlsClosedTick, publication?.SnapshotId, publication?.StartTick, replayEntries);
    }

    private static bool CanObserveAfter(in FrameTimingRecord publication, long hiddenTick, in FrameTimingRecord bound) =>
        // A later generation cannot make a build sample precede an earlier state's lower time bound.
        hiddenTick >= bound.StartTick && CompareVisibility(publication, hiddenTick, bound) >= 0;

    private static int CompareVisibility(in FrameTimingRecord left, long observedTick, in FrameTimingRecord right)
    {
        // Legacy captures have no generation. For new evidence, compare the installed state first, even when
        // the clock ticks tie or a transition was published late.
        if (left.ControlsGeneration > 0 && right.ControlsGeneration > 0 && left.ControlsGeneration != right.ControlsGeneration)
            return left.ControlsGeneration.CompareTo(right.ControlsGeneration);

        return observedTick.CompareTo(right.StartTick);
    }
}
