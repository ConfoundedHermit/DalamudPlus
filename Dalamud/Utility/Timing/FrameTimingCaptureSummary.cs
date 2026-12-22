using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>The inclusive endpoints of a known or suspected cadence entry loss.</summary>
internal readonly record struct FrameTimingCaptureCadenceLoss(FrameTimingSource Source, long StartTick, long EndTick);

/// <summary>The earliest possible tick of an unresolved entry for one source.</summary>
internal readonly record struct FrameTimingCadenceBound(FrameTimingSource Source, long FromTick);

/// <summary>Builds the live analysis input for a frozen capture, including captures loaded offline.</summary>
internal static class FrameTimingCaptureSummary
{
    private const int CancellationCheckMask = 1023;
    private static readonly FrameTimingSource[] Sources = Enum.GetValues<FrameTimingSource>();

    /// <summary>Builds a frozen summary from committed records and sampled loss metadata.</summary>
    /// <param name="sessionId">The recording session that supplied the capture.</param>
    /// <param name="startTick">The inclusive start of the measured range after lead-in.</param>
    /// <param name="cutoffTick">The exclusive end of the measured range.</param>
    /// <param name="clockFrequency">The recording clock's ticks per second.</param>
    /// <param name="capacity">The number of record slots allocated for the measured range.</param>
    /// <param name="droppedRecords">The number of confirmed write losses.</param>
    /// <param name="unreadRecords">The number of reserved slots the read could not validate.</param>
    /// <param name="readValidated">Whether the read supports checking record coverage of subranges.</param>
    /// <param name="records">The caller's records to copy before filtering and sorting.</param>
    /// <param name="nonCadenceLosses">Endpoint bounds for lost spans and events.</param>
    /// <param name="cadenceLosses">Inclusive bounds for lost callback entries by source.</param>
    /// <param name="cadenceReadValidated">Whether cadence remains verifiable even if other records are uncertain.</param>
    /// <param name="cadenceUncertainFromTick">The legacy uncertainty bound shared by all cadence sources, if present.</param>
    /// <param name="cadenceUncertainty">Per-source bounds that override the shared bound for the listed sources.</param>
    /// <param name="routes">Measured route history, when recorded by this collector.</param>
    /// <returns>A final summary of the records wholly within the measured range, their coverage and outstanding operations.</returns>
    internal static FrameTimingSummary Create(
        long sessionId, long startTick, long cutoffTick, long clockFrequency, int capacity, long droppedRecords,
        int unreadRecords, bool readValidated, FrameTimingRecord[] records,
        ImmutableArray<FrameTimingRecordLoss> nonCadenceLosses = default,
        ImmutableArray<FrameTimingCaptureCadenceLoss> cadenceLosses = default, bool cadenceReadValidated = false,
        long? cadenceUncertainFromTick = null, ImmutableArray<FrameTimingCadenceBound> cadenceUncertainty = default,
        FrameTimingRoutes? routes = null) =>
        CreateOwned(
            sessionId, startTick, cutoffTick, clockFrequency, capacity, droppedRecords, unreadRecords, readValidated, records.AsSpan().ToArray(),
            nonCadenceLosses, cadenceLosses, cadenceReadValidated, cadenceUncertainFromTick, cadenceUncertainty, CancellationToken.None, routes: routes);

    /// <summary>Builds a frozen summary using an array owned by the freeze or import worker.</summary>
    /// <param name="sessionId">The recording session that supplied the capture.</param>
    /// <param name="startTick">The inclusive start of the measured range after lead-in.</param>
    /// <param name="cutoffTick">The exclusive end of the measured range.</param>
    /// <param name="clockFrequency">The recording clock's ticks per second.</param>
    /// <param name="capacity">The number of record slots allocated for the measured range.</param>
    /// <param name="droppedRecords">The number of confirmed write losses.</param>
    /// <param name="unreadRecords">The number of reserved slots the read could not validate.</param>
    /// <param name="readValidated">Whether the read supports checking record coverage of subranges.</param>
    /// <param name="records">A private freeze or import array. The caller relinquishes it for in-place filtering, sorting and retention.</param>
    /// <param name="nonCadenceLosses">Endpoint bounds for lost spans and events.</param>
    /// <param name="cadenceLosses">Inclusive bounds for lost callback entries by source.</param>
    /// <param name="cadenceReadValidated">Whether cadence remains verifiable even if other records are uncertain.</param>
    /// <param name="cadenceUncertainFromTick">The legacy uncertainty bound shared by all cadence sources, if present.</param>
    /// <param name="cadenceUncertainty">Per-source bounds that override the shared bound for the listed sources.</param>
    /// <param name="cancellationToken">Cancels processing of the capture.</param>
    /// <param name="hasReplayEvidence">Whether the collector recorded renderer outcomes for individual replay entries.</param>
    /// <param name="completionReadValidated">Whether return evidence can be validated despite pending cadence entries.</param>
    /// <param name="routes">Measured route history, when recorded by this collector.</param>
    /// <returns>A final summary of the records wholly within the measured range, their coverage and outstanding operations.</returns>
    internal static FrameTimingSummary CreateOwned(
        long sessionId, long startTick, long cutoffTick, long clockFrequency, int capacity, long droppedRecords,
        int unreadRecords, bool readValidated, FrameTimingRecord[] records,
        ImmutableArray<FrameTimingRecordLoss> nonCadenceLosses = default,
        ImmutableArray<FrameTimingCaptureCadenceLoss> cadenceLosses = default, bool cadenceReadValidated = false,
        long? cadenceUncertainFromTick = null, ImmutableArray<FrameTimingCadenceBound> cadenceUncertainty = default,
        CancellationToken cancellationToken = default, bool hasReplayEvidence = true, bool completionReadValidated = false,
        FrameTimingRoutes? routes = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (cadenceLosses.IsDefault)
            cadenceLosses = [];

        if (nonCadenceLosses.IsDefault)
            nonCadenceLosses = [];

        var recordCount = 0;
        for (var i = 0; i < records.Length; i++)
        {
            if ((i & CancellationCheckMask) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            ref readonly var record = ref records[i];
            if (record.StartTick >= startTick && record.EndTick < cutoffTick)
                records[recordCount++] = record;
        }

        if (records.Length != recordCount)
            Array.Resize(ref records, recordCount);
        var retained = records.AsSpan();
        cancellationToken.ThrowIfCancellationRequested();
        retained.Sort(CompareRecordTime);
        cancellationToken.ThrowIfCancellationRequested();
        var readComplete = readValidated && cutoffTick > startTick;
        var complete = readComplete && cadenceLosses.IsEmpty && nonCadenceLosses.IsEmpty;
        cadenceReadValidated |= readValidated;
        completionReadValidated |= readValidated;
        var cadence = BuildCadence(
            retained, cutoffTick, startTick, cadenceReadValidated, cadenceReadValidated,
            cadenceReadValidated && cutoffTick > startTick, cadenceLosses.AsSpan(), cadenceUncertainFromTick, cadenceUncertainty.AsSpan(),
            cancellationToken, routes);
        var recovery = FrameTimingRecovery.Create(retained, cutoffTick, clockFrequency, complete, completionReadValidated,
                                                  nonCadenceLosses, hasReplayEvidence, cancellationToken);
        return new(
            sessionId, startTick, startTick, cutoffTick, cutoffTick, false, capacity, droppedRecords, 0, unreadRecords,
            complete, FrameTimingHistory.TakeOwnership(records, cancellationToken), cadence)
        {
            ClockFrequency = clockFrequency,
            Routes = routes,
            Recovery = recovery,
            IsFinal = true,
            ReadValidated = readValidated,
            CompletionReadValidated = completionReadValidated,
            NonCadenceLosses = nonCadenceLosses,
            CadenceUncertainFromTick = cadenceUncertainFromTick,
        };
    }

    /// <summary>Orders live and captured records by start tick with the same tie breakers.</summary>
    /// <param name="left">The first record.</param>
    /// <param name="right">The second record.</param>
    /// <returns>A negative value if the first record sorts earlier, zero for a tie, or a positive value if it sorts later.</returns>
    internal static int CompareRecordTime(FrameTimingRecord left, FrameTimingRecord right)
    {
        var byStart = left.StartTick.CompareTo(right.StartTick);
        if (byStart != 0)
            return byStart;

        return (left.OperationId, left.EndTick, (byte)left.Kind, (byte)left.Source, (byte)left.Span, left.ThreadId,
                (byte)left.Outcome, (byte)left.Target, left.NativeStatus, left.SnapshotId, left.SnapshotAgeTicks, left.ControlsClosedTick,
                left.HasCaptureControls)
            .CompareTo((right.OperationId, right.EndTick, (byte)right.Kind, (byte)right.Source, (byte)right.Span, right.ThreadId,
                        (byte)right.Outcome, (byte)right.Target, right.NativeStatus, right.SnapshotId, right.SnapshotAgeTicks, right.ControlsClosedTick,
                        right.HasCaptureControls));
    }

    /// <summary>Builds intervals only within a single uninterrupted active period and outside known losses.</summary>
    /// <param name="entries">Time-ordered raw callbacks or matched deliveries.</param>
    /// <param name="losses">Ordered inclusive bounds on lost entries.</param>
    /// <param name="uncertainFromTick">The first tick of unresolved cadence.</param>
    /// <param name="canEstablishAdjacency">Whether the read can establish consecutive entries.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <param name="periods">Half-open active periods, or a default array for continuous cadence.</param>
    /// <returns>The confirmed adjacent intervals.</returns>
    internal static ImmutableArray<FrameTimingInterval> BuildIntervals(
        ImmutableArray<FrameTimingRecord> entries, ImmutableArray<FrameTimingInterval> losses, long? uncertainFromTick,
        bool canEstablishAdjacency, CancellationToken cancellationToken, ImmutableArray<FrameTimingInterval> periods = default)
    {
        if (!canEstablishAdjacency || entries.Length < 2)
            return [];

        var intervals = ImmutableArray.CreateBuilder<FrameTimingInterval>(entries.Length - 1);
        var nextLoss = 0;
        var period = 0;
        for (var i = 1; i < entries.Length; i++)
        {
            if ((i & CancellationCheckMask) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var previousTick = entries.ItemRef(i - 1).StartTick;
            var currentTick = entries.ItemRef(i).StartTick;
            if (currentTick >= uncertainFromTick)
                break;

            if (!periods.IsDefault)
            {
                while (period < periods.Length && periods[period].EndTick <= currentTick)
                    period++;
                if (period == periods.Length || periods[period].StartTick > previousTick)
                    continue;
            }

            while (nextLoss < losses.Length && losses[nextLoss].EndTick < previousTick)
            {
                if ((nextLoss & CancellationCheckMask) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                nextLoss++;
            }

            if (nextLoss == losses.Length || losses[nextLoss].StartTick > currentTick)
                intervals.Add(new(previousTick, currentTick));
        }

        return intervals.DrainToImmutable();
    }

    /// <summary>Builds cadence intervals only for adjacent entries observed in the same read.</summary>
    /// <param name="records">Retained records in chronological order.</param>
    /// <param name="cutoff">The exclusive upper bound for callback entries.</param>
    /// <param name="retainedFrom">The first retained tick used to exclude older losses.</param>
    /// <param name="canEstablishAdjacency">Whether the read can establish consecutive entries outside loss ranges.</param>
    /// <param name="readValidated">Whether the read supports checking cadence coverage of subranges.</param>
    /// <param name="readComplete">Whether the read covers the full range before accounting for per-source losses and uncertainty.</param>
    /// <param name="losses">Inclusive bounds for lost entries by source.</param>
    /// <param name="legacyUncertainFromTick">The first tick of uncertainty shared by all sources, if present.</param>
    /// <param name="uncertainty">Source-specific overrides for the first uncertain tick.</param>
    /// <param name="routes">Measured route history, when recorded by this collector.</param>
    /// <returns>Observed entries, confirmed intervals and coverage for each callback source.</returns>
    /// <remarks>A lost entry at either endpoint breaks adjacency.</remarks>
    internal static ImmutableArray<FrameTimingCadence> BuildCadence(
        ReadOnlySpan<FrameTimingRecord> records, long cutoff, long retainedFrom, bool canEstablishAdjacency,
        bool readValidated, bool readComplete, ReadOnlySpan<FrameTimingCaptureCadenceLoss> losses, long? legacyUncertainFromTick = null,
        ReadOnlySpan<FrameTimingCadenceBound> uncertainty = default, FrameTimingRoutes? routes = null) =>
        BuildCadence(
            records, cutoff, retainedFrom, canEstablishAdjacency, readValidated, readComplete, losses, legacyUncertainFromTick,
            uncertainty, CancellationToken.None, routes);

    private static ImmutableArray<FrameTimingCadence> BuildCadence(
        ReadOnlySpan<FrameTimingRecord> records, long cutoff, long retainedFrom, bool canEstablishAdjacency,
        bool readValidated, bool readComplete, ReadOnlySpan<FrameTimingCaptureCadenceLoss> losses, long? legacyUncertainFromTick,
        ReadOnlySpan<FrameTimingCadenceBound> uncertainty, CancellationToken cancellationToken, FrameTimingRoutes? routes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cadence = ImmutableArray.CreateBuilder<FrameTimingCadence>(Sources.Length - 1);
        Span<int> entryCounts = stackalloc int[(int)Sources[^1] + 1];
        entryCounts.Clear();
        Dictionary<long, FrameTimingRole>? decisions = null;
        var hasAttribution = routes is { Changes.IsEmpty: false } or { UncertainFromTick: not null };
        for (var i = 0; i < records.Length; i++)
        {
            if ((i & CancellationCheckMask) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            ref readonly var record = ref records[i];
            if (record.StartTick >= cutoff)
                break;

            if (record.Kind == FrameTimingRecordKind.Cadence && (int)record.Source < entryCounts.Length)
                entryCounts[(int)record.Source]++;

            // The first game call can contend before publishing a route. Its point is
            // measured evidence even though kernel calls have no overlay listener role.
            if (routes is null || (record.Role == FrameTimingRole.Unknown && record.Span != FrameTimingSpan.MainContention))
                continue;

            hasAttribution = true;
            if (record is { Role: FrameTimingRole.Draw, Kind: FrameTimingRecordKind.Point,
                            Span: FrameTimingSpan.MainDelivery or FrameTimingSpan.MainDuplicate or
                                  FrameTimingSpan.MainAmbiguousRepeat or FrameTimingSpan.MainRejected })
            {
                decisions ??= new();
                decisions[record.OperationId] = record switch
                {
                    { Target: FrameTimingTarget.Unknown } => FrameTimingRole.Unknown,
                    { Span: FrameTimingSpan.MainDelivery, Target: FrameTimingTarget.Display } => FrameTimingRole.Draw,
                    _ => FrameTimingRole.Excluded,
                };
            }
        }

        // Distribute entries in one pass, independent of the number of listeners that fired.
        var bySource = new ImmutableArray<FrameTimingRecord>.Builder?[entryCounts.Length];
        for (var i = 1; i < entryCounts.Length; i++)
        {
            if (entryCounts[i] > 0)
                bySource[i] = ImmutableArray.CreateBuilder<FrameTimingRecord>(entryCounts[i]);
        }

        for (var i = 0; i < records.Length; i++)
        {
            if ((i & CancellationCheckMask) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            ref readonly var record = ref records[i];
            if (record.StartTick >= cutoff)
                break;
            if (record.Kind == FrameTimingRecordKind.Cadence && (int)record.Source < bySource.Length)
                bySource[(int)record.Source]?.Add(record);
        }

        foreach (var source in Sources)
        {
            if (source == FrameTimingSource.None)
                continue;

            var uncertainFromTick = legacyUncertainFromTick;
            foreach (ref readonly var bound in uncertainty)
            {
                if (bound.Source == source)
                    uncertainFromTick = bound.FromTick;
            }

            var lossRanges = ImmutableArray<FrameTimingInterval>.Empty;
            if (!losses.IsEmpty && retainedFrom < cutoff)
            {
                var sourceLosses = ImmutableArray.CreateBuilder<FrameTimingInterval>();
                for (var i = 0; i < losses.Length; i++)
                {
                    if ((i & CancellationCheckMask) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    ref readonly var loss = ref losses[i];
                    if (loss.Source == source && loss.StartTick < cutoff && loss.EndTick >= retainedFrom)
                        sourceLosses.Add(new(loss.StartTick, loss.EndTick));
                }

                cancellationToken.ThrowIfCancellationRequested();
                sourceLosses.Sort(static (left, right) => left.StartTick.CompareTo(right.StartTick));
                cancellationToken.ThrowIfCancellationRequested();
                lossRanges = sourceLosses.ToImmutable();
            }

            var rawEntries = bySource[(int)source]?.MoveToImmutable() ?? [];
            var intervals = BuildIntervals(rawEntries, lossRanges, uncertainFromTick, canEstablishAdjacency, cancellationToken);
            var matched = hasAttribution && routes is not null && source >= FrameTimingSource.DxgiPresent
                              ? FrameTimingMatchedCadence.Create(source, rawEntries, decisions, routes, lossRanges, uncertainFromTick,
                                                                canEstablishAdjacency, cancellationToken)
                              : null;
            cadence.Add(new(source, readComplete && uncertainFromTick is null && lossRanges.IsEmpty, rawEntries, intervals)
            {
                Matched = matched,
                ReadValidated = readValidated,
                UncertainFromTick = uncertainFromTick,
                LossRanges = lossRanges,
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        return cadence.MoveToImmutable();
    }
}
