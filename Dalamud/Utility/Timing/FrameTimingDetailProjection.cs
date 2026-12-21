using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>Observed elapsed time or an interval from a linked submission or UI finalization.</summary>
internal enum DetailMeasurement
{
    /// <summary>Inclusive elapsed time of an operation with two in-range endpoints.</summary>
    Elapsed,

    /// <summary>From enqueue or retirement request to the explicitly linked work.</summary>
    QueueDelay,

    /// <summary>From UI finalization to secondary rendering or presentation in the same Step.</summary>
    SecondaryAge,

    /// <summary>From a staging submission through the successful read and unmap on a later frame.</summary>
    ReadbackLatency,
}

/// <summary>A single contributor distribution with its longest observed sample.</summary>
internal readonly record struct DetailDistribution(DetailMeasurement Measurement, DetailRecord Longest, FrameTimingStatistics Statistics);

/// <summary>Bounded contributor evidence shared by frozen review, Inspect and Compare. No reference to raw history survives.</summary>
internal sealed record FrameTimingDetailProjection(
    DetailGroup Groups, int RecordCount, long Dropped, long Evicted, int Pending, long Unmapped,
    long StartTick, long RetainedFromTick, long CutoffTick, long Frequency, bool Truncated, int MissingLinks,
    ImmutableArray<DetailOwner> Owners, ImmutableArray<DetailRecord> Progress,
    ImmutableArray<FrameTimingRecord> Snapshots, ImmutableArray<DetailDistribution> Distributions)
{
    private const int MaximumProgress = 256;
    private const int MaximumDistributions = 4096;

    /// <summary>Gets the first callback with a healthy device at entry and a removal reason on return.</summary>
    internal DetailRecord? CallbackDeviceLoss { get; private init; }

    /// <summary>Gets a value indicating whether the full measured window has contributor and attribution coverage.</summary>
    internal bool Complete => this.Dropped == 0 && this.Evicted == 0 && this.Pending == 0 && this.Unmapped == 0 &&
                              this.RetainedFromTick == this.StartTick && this.CutoffTick > this.StartTick && this.MissingLinks == 0;

    /// <summary>Builds the compact view off the render thread. Detail slots can appear in any order.</summary>
    /// <param name="details">Frozen contributor records.</param>
    /// <param name="summary">The enclosing capture with its own independently measured progress.</param>
    /// <param name="cancellationToken">Cancels import analysis between bounded operations.</param>
    /// <param name="validatedIndex">Positions of these rows already indexed during file validation, if available.</param>
    /// <returns>Observed progress, open operations, snapshot evidence and completed distributions.</returns>
    internal static FrameTimingDetailProjection Create(
        FrameTimingDetails details, FrameTimingSummary summary, CancellationToken cancellationToken = default,
        Dictionary<long, int>? validatedIndex = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rows = details.Records;
        var start = summary.RetainedFromTick;
        var last = new Dictionary<int, DetailRecord>();
        var open = new List<DetailRecord>();
        var samples = new Dictionary<(DetailMeasurement, DetailPhase, DetailPass, int, DetailResult, FrameTimingSource, FrameTimingRole), Samples>();
        var truncated = false;
        var missingLinks = 0;
        var needSubmissions = false;
        var needSecondary = false;
        bool? filterChildren = null;
        Links? parents = null;
        DetailRecord? callbackDeviceLoss = null;
        for (var i = 0; i < rows.Length; i++)
        {
            if ((i & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            ref readonly var row = ref rows.ItemRef(i);
            if (row.EndTick == 0)
            {
                if (open.Count < MaximumProgress)
                    open.Add(row);
                else
                    truncated = true;
            }
            else
            {
                if (last.TryGetValue(row.EndThreadId, out var previous))
                {
                    if ((row.EndTick, row.Id).CompareTo((previous.EndTick, previous.Id)) > 0)
                        last[row.EndThreadId] = row;
                }
                else if (last.Count < MaximumProgress)
                {
                    last.Add(row.EndThreadId, row);
                }
                else
                {
                    truncated = true;
                }

                if (row.StartTick >= start && row.Phase != DetailPhase.Publication)
                    Add(DetailMeasurement.Elapsed, in row, row.EndTick - row.StartTick);

                // The longest callback can be unrelated to the first device loss.
                if (row is { Phase: DetailPhase.CustomCallback, Result: DetailResult.Completed, Value: < 0 } &&
                    row.StartTick >= start && (callbackDeviceLoss is null || row.EndTick < callbackDeviceLoss.Value.EndTick))
                    callbackDeviceLoss = row;
            }

            needSubmissions |= UsesSubmission(in row);
            needSecondary |= IsSecondary(in row) && (details.Groups & DetailGroup.Secondary) != 0;
        }

        if (needSubmissions || needSecondary)
        {
            var links = parents ?? new Links(rows, needSecondary, validatedIndex, cancellationToken);
            if (needSecondary)
                parents = links;
            for (var i = 0; i < rows.Length; i++)
            {
                if ((i & 1023) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                ref readonly var row = ref rows.ItemRef(i);
                if (row.StartTick < start || (!UsesSubmission(in row) && !(needSecondary && IsSecondary(in row))))
                    continue;

                var origin = links.FindOrigin(in row, out var measurement);
                if (origin is { } tick && tick >= start && tick <= row.StartTick)
                    Add(measurement, in row, (measurement == DetailMeasurement.ReadbackLatency ? row.EndTick : row.StartTick) - tick);
                else
                    missingLinks++;
            }
        }

        var distributions = ImmutableArray.CreateBuilder<DetailDistribution>(samples.Count);
        foreach (var (key, series) in samples.OrderBy(static pair => pair.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            distributions.Add(series.Build(key.Item1, summary.ClockFrequency));
        }

        // Keep open parents with their children and the last return on each thread. A return can occur on a different thread.
        var progress = open.Concat(last.Values).OrderBy(static row => row.EndTick == 0 ? row.ThreadId : row.EndThreadId)
                           .ThenBy(static row => row.Id).ToImmutableArray();
        return new(details.Groups, rows.Length, details.Dropped, details.Evicted, details.Pending, details.Unmapped,
                   start, details.RetainedFromTick, summary.CutoffTick, summary.ClockFrequency, truncated, missingLinks,
                   details.Owners, progress, SnapshotProgress(summary, cancellationToken), distributions.MoveToImmutable())
        {
            CallbackDeviceLoss = callbackDeviceLoss,
        };

        void Add(DetailMeasurement measurement, in DetailRecord row, long ticks)
        {
            var role = row.Role == FrameTimingRole.Draw && summary.Routes != null ? DrawRole(in row) : row.Role;
            var key = (measurement, row.Phase, row.Pass, row.Owner, row.Result, row.Source, role);
            if (!samples.TryGetValue(key, out var series))
            {
                if (samples.Count >= MaximumDistributions)
                {
                    truncated = true;
                    return;
                }

                samples.Add(key, series = new());
            }

            series.Add(in row, ticks, role);
        }

        FrameTimingRole DrawRole(in DetailRecord row)
        {
            ref readonly var current = ref row;
            for (var depth = 0; depth < 32; depth++)
            {
                if (current.Phase == DetailPhase.OverlayCallback)
                    return summary.DrawRole(current.Source, current.Link);
                // Only an admitted invocation enters the renderer. Its callback can predate measurement.
                if (current.Phase is DetailPhase.MainRender or DetailPhase.MainReplay)
                    return current.Role;

                // Only children need an index, and only if a rejected callback or missing
                // parent could make their inherited draw role misleading.
                filterChildren ??= details.Evicted != 0 || details.Pending != 0 || details.Dropped != 0 ||
                                   HasUnmatchedDraws(rows, summary, cancellationToken);
                if (!filterChildren.Value)
                    return row.Role;

                parents ??= new Links(rows, true, validatedIndex, cancellationToken);
                if (!parents.TryGetPosition(current.ParentId, out var position))
                    break;
                current = ref rows.ItemRef(position);
            }

            return FrameTimingRole.Unknown;
        }
    }

    /// <summary>Finds an observed holder on another thread overlapping a still-open wait at cutoff.</summary>
    /// <param name="wait">The acquisition to check.</param>
    /// <returns>One possible holder's managed thread ID, or null if overlap cannot be established.</returns>
    internal int? PossibleHolder(in DetailRecord wait)
    {
        if (this.Pending != 0 || wait.EndTick != 0)
            return null;

        foreach (ref readonly var hold in this.Progress.AsSpan())
        {
            if (hold.EndTick != 0 || hold.ThreadId == wait.ThreadId || hold.Target != wait.Target)
                continue;

            if (wait.Phase switch
                {
                    DetailPhase.FrameworkWait or DetailPhase.FrameworkReacquire => hold.Phase == DetailPhase.FrameworkHold,
                    DetailPhase.InterfaceRenderWait => hold.Phase == DetailPhase.InterfaceRenderHold,
                    DetailPhase.BackendRenderWait => wait.Target != 0 && hold.Phase == DetailPhase.BackendRenderHold,
                    DetailPhase.SnapshotReadWait => wait.Target != 0 && hold.Phase == DetailPhase.SnapshotWriteHold,
                    DetailPhase.SnapshotWriteWait => wait.Target != 0 && hold.Phase is DetailPhase.SnapshotReadHold or DetailPhase.SnapshotWriteHold,
                    DetailPhase.DeviceEnter => wait.Target != 0 && hold.Phase == DetailPhase.DeviceHold,
                    _ => false,
                })
                return hold.ThreadId;
        }

        return null;
    }

    private static bool HasUnmatchedDraws(ImmutableArray<DetailRecord> rows, FrameTimingSummary summary, CancellationToken token)
    {
        if (summary.Routes == null)
            return false;

        for (var i = 0; i < rows.Length; i++)
        {
            if ((i & 1023) == 0)
                token.ThrowIfCancellationRequested();
            ref readonly var row = ref rows.ItemRef(i);
            if (row is { Phase: DetailPhase.OverlayCallback, Role: FrameTimingRole.Draw } &&
                summary.DrawRole(row.Source, row.Link) != FrameTimingRole.Draw)
                return true;
        }

        return false;
    }

    private static bool UsesSubmission(in DetailRecord row) =>
        row.Phase is DetailPhase.ExecuteBefore or DetailPhase.ExecuteAfter or DetailPhase.RetireAction or DetailPhase.RetirePromotion ||
        row is { Phase: DetailPhase.ReadbackTexture, Result: DetailResult.Completed, Link: > 0, EndTick: > 0 };

    private static bool IsSecondary(in DetailRecord row) =>
        row.Phase is DetailPhase.SecondaryViewport or DetailPhase.SecondaryPresent && row.Result != DetailResult.Skipped;

    private static ImmutableArray<FrameTimingRecord> SnapshotProgress(FrameTimingSummary summary, CancellationToken cancellationToken)
    {
        // Take independent tails so repeated replays cannot hide the last known publication.
        const int perKind = 12;
        var publications = 0;
        var entries = 0;
        var snapshots = ImmutableArray.CreateBuilder<FrameTimingRecord>();
        for (var i = summary.Records.Blocks.Length - 1; i >= 0 && (publications < perKind || entries < perKind); i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = summary.Records.Blocks[i].Span;
            for (var j = block.Length - 1; j >= 0; j--)
            {
                ref readonly var row = ref block[j];
                if ((row.Kind == FrameTimingRecordKind.Publication && publications++ < perKind) ||
                    (row.Span == FrameTimingSpan.CaptureReplayEntry && entries++ < perKind))
                    snapshots.Add(row);
            }
        }

        return snapshots.DrainToImmutable();
    }

    private sealed class Samples
    {
        private readonly List<long> ticks = [];
        private DetailRecord longest;
        private long maximum;

        public void Add(in DetailRecord row, long value, FrameTimingRole role)
        {
            if (this.ticks.Count == 0 || value > this.maximum)
            {
                this.longest = row with { Role = role };
                this.maximum = value;
            }

            this.ticks.Add(value);
        }

        public DetailDistribution Build(DetailMeasurement measurement, long frequency)
        {
            this.ticks.Sort();
            return new(measurement, this.longest, new(this.ticks.Count, Rank(50), Rank(95), Rank(99), Rank(100), 0));

            double Rank(int percentile) => this.ticks[(((this.ticks.Count * percentile) + 99) / 100) - 1] * 1000d / frequency;
        }
    }

    private sealed class Links
    {
        private readonly ImmutableArray<DetailRecord> rows;
        private readonly Dictionary<long, int> index;
        private readonly Dictionary<long, long> finalized = new(FrameTimingDetails.IdComparer);

        public Links(ImmutableArray<DetailRecord> rows, bool fullIndex, Dictionary<long, int>? validatedIndex, CancellationToken cancellationToken)
        {
            this.rows = rows;
            this.index = validatedIndex ?? new(fullIndex ? rows.Length : 0, FrameTimingDetails.IdComparer);
            if (validatedIndex is not null && !fullIndex)
                return;

            for (var i = 0; i < rows.Length; i++)
            {
                if ((i & 1023) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                ref readonly var row = ref rows.ItemRef(i);
                if (!fullIndex && row.Phase is not (DetailPhase.EnqueueBefore or DetailPhase.EnqueueAfter or DetailPhase.RetireRequest) &&
                    row is not { Phase: DetailPhase.ReadbackTexture, Result: DetailResult.Created })
                    continue;

                if (row.Phase == DetailPhase.UiFinalize && row.ParentId != 0 && row.Result == DetailResult.Completed)
                    this.finalized[row.ParentId] = row.EndTick;

                if (validatedIndex is null)
                    this.index.Add(row.Id, i);
            }
        }

        public bool TryGetPosition(long id, out int position) => this.index.TryGetValue(id, out position);

        public long? FindOrigin(in DetailRecord row, out DetailMeasurement measurement)
        {
            if (row.Phase is DetailPhase.SecondaryViewport or DetailPhase.SecondaryPresent)
            {
                measurement = DetailMeasurement.SecondaryAge;
                var ancestor = row.ParentId;
                // Bound traversal for malformed or unusually deep imports. No fallback based on timing proximity.
                for (var depth = 0; depth < 32 && this.index.TryGetValue(ancestor, out var position); depth++)
                {
                    ref readonly var parent = ref this.rows.ItemRef(position);
                    if (parent.Phase == DetailPhase.Step)
                        return this.finalized.TryGetValue(parent.Id, out var tick) ? tick : null;
                    ancestor = parent.ParentId;
                }

                return null;
            }

            measurement = row.Phase == DetailPhase.ReadbackTexture ? DetailMeasurement.ReadbackLatency : DetailMeasurement.QueueDelay;
            if (this.index.TryGetValue(row.Link, out var index))
            {
                ref readonly var origin = ref this.rows.ItemRef(index);
                var expected = row.Phase switch
                {
                    DetailPhase.ExecuteBefore => DetailPhase.EnqueueBefore,
                    DetailPhase.ExecuteAfter => DetailPhase.EnqueueAfter,
                    DetailPhase.ReadbackTexture => DetailPhase.ReadbackTexture,
                    _ => DetailPhase.RetireRequest,
                };
                if (origin.Phase == expected)
                    return origin.StartTick;
            }

            return null;
        }
    }
}
