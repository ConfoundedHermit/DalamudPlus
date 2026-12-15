using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>An entry without a retained return in the measured range. Its age is separate from elapsed statistics.</summary>
internal readonly record struct FrameTimingOutstandingOperation(
    long OperationId, long? ParentOperationId, FrameTimingSource Source, FrameTimingSpan Span, int ThreadId,
    long? SnapshotId, long EntryTick, double MillisecondsToCutoff, bool CompletionUnknown);

/// <summary>Compact cutoff evidence shared by frozen review, single-file inspection and comparison.</summary>
internal sealed record FrameTimingRecovery(
    ImmutableArray<FrameTimingOutstandingOperation> Operations, bool Truncated, bool HasReplayEvidence, bool CoverageComplete)
{
    /// <summary>Limits the displayed operations. The capture file retains every recorded entry and return.</summary>
    internal const int MaximumOperations = 256;

    /// <summary>Represents a readout with no cutoff evidence available.</summary>
    internal static readonly FrameTimingRecovery Empty = new([], false, false, false);

    /// <inheritdoc/>
    public bool Equals(FrameTimingRecovery? other) =>
        other is not null && this.Truncated == other.Truncated && this.HasReplayEvidence == other.HasReplayEvidence &&
        this.CoverageComplete == other.CoverageComplete && this.Operations.AsSpan().SequenceEqual(other.Operations.AsSpan());

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.Truncated, this.HasReplayEvidence, this.CoverageComplete, this.Operations.Length);

    /// <summary>Finds the most recent callback and renderer entries without a retained return at cutoff.</summary>
    /// <param name="records">Committed records in chronological order within the measured range.</param>
    /// <param name="cutoff">The exclusive end tick used to calculate the age of each unmatched entry.</param>
    /// <param name="frequency">The recording clock's ticks per second.</param>
    /// <param name="complete">Whether record coverage is complete across the measured range.</param>
    /// <param name="validated">Whether the read can rule out missing completions outside known loss bounds.</param>
    /// <param name="losses">Endpoint bounds for lost spans and events that could hide a completion.</param>
    /// <param name="hasReplayEvidence">Whether the collector recorded outcomes for individual replay entries.</param>
    /// <param name="cancellationToken">Cancels the scan of captured records.</param>
    /// <returns>Up to <see cref="MaximumOperations"/> unmatched entries, newest first, with coverage and truncation flags.</returns>
    internal static FrameTimingRecovery Create(
        ReadOnlySpan<FrameTimingRecord> records, long cutoff, long frequency, bool complete, bool validated,
        ImmutableArray<FrameTimingRecordLoss> losses, bool hasReplayEvidence, CancellationToken cancellationToken)
    {
        // In reverse time order a completion precedes its cadence, including ties. Remove IDs as
        // soon as they pair so ordinary captures need space only for overlapping callbacks.
        var completed = new HashSet<long>();
        var operations = ImmutableArray.CreateBuilder<FrameTimingOutstandingOperation>();
        var truncated = false;
        var lastPossibleLoss = long.MinValue;
        foreach (ref readonly var loss in losses.AsSpan())
        {
            if (loss.EarliestEndTick < cutoff)
                lastPossibleLoss = Math.Max(lastPossibleLoss, loss.LatestStartTick);
        }

        for (var i = records.Length - 1; i >= 0; i--)
        {
            if ((i & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            ref readonly var row = ref records[i];
            if (row.Kind == FrameTimingRecordKind.Elapsed &&
                row.Span is FrameTimingSpan.FrameworkUpdate or FrameTimingSpan.KernelPresent or FrameTimingSpan.OverlayCallback)
            {
                if (!row.CadenceBeforeCaptureTick.HasValue)
                    completed.Add(row.OperationId);
                continue;
            }

            if (row.Kind == FrameTimingRecordKind.Cadence)
            {
                if (completed.Remove(row.OperationId))
                    continue;
            }
            else if (!hasReplayEvidence || row.Span != FrameTimingSpan.CaptureReplayEntry || row.Outcome != FrameTimingOutcome.Unknown)
            {
                continue;
            }

            if (operations.Count == MaximumOperations)
            {
                truncated = true;
                break;
            }

            var uncertain = !validated || lastPossibleLoss >= row.StartTick;
            operations.Add(new(row.OperationId, row.ReplayParentId == 0 ? null : row.ReplayParentId, row.Source, row.Span,
                               row.ThreadId, row.SnapshotId, row.StartTick, (cutoff - row.StartTick) * 1000d / frequency, uncertain));
        }

        return new(operations.DrainToImmutable(), truncated, hasReplayEvidence, complete);
    }
}
