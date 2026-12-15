using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Dalamud.Utility.Timing;

/// <summary>The last CPU observation of a sampled range. Only Completed carries GPU timestamps.</summary>
internal enum FrameTimingGpuStatus : byte
{
    /// <summary>The range was entered but both end markers have not been observed.</summary>
    Partial,

    /// <summary>Both end markers were issued, without a result yet.</summary>
    Pending,

    /// <summary>Two increasing timestamps in a valid clock interval.</summary>
    Completed,

    /// <summary>The timestamps or their clock interval were unreliable.</summary>
    Disjoint,

    /// <summary>The stack does not support the requested queries.</summary>
    Unsupported,

    /// <summary>No free query set was available.</summary>
    Skipped,

    /// <summary>The association exceeded its lifetime or polling budget.</summary>
    Expired,

    /// <summary>A graphics operation or diagnostic probe failed.</summary>
    Failed,

    /// <summary>The device was lost.</summary>
    DeviceLost,

    /// <summary>Resize or teardown revoked the generation.</summary>
    Invalidated,
}

/// <summary>
/// One sampled range, including its original invocation and its CPU observations. Zero denotes
/// an unknown identity or unobserved CPU timestamp. Only Start, End and Frequency use the GPU clock.
/// </summary>
[method: JsonConstructor]
internal readonly record struct FrameTimingGpuRecord(
    long Id, long Generation, long OperationId, long StepId, long SnapshotId, int ThreadId, int Owner,
    DetailPhase Phase, DetailPass Pass, long IssueTick, long EndTick, ImmutableArray<long> PollTicks,
    long ResultTick, FrameTimingGpuStatus Status, ulong Start, ulong End, ulong Frequency)
{
    /// <summary>Gets the CPU entry of a poll with no observed return before cutoff or invalidation.</summary>
    public long OpenPollTick { get; init; }

    /// <summary>Gets the number of observed poll returns for this range.</summary>
    internal int Polls => this.PollTicks.Length;

    /// <summary>Gets the latest poll return on the capture clock.</summary>
    internal long LastPollTick => this.Polls == 0 ? 0 : this.PollTicks[^1];

    /// <summary>Gets the elapsed GPU time for a reliable pair, otherwise no sample.</summary>
    internal double? Milliseconds => this.Status == FrameTimingGpuStatus.Completed && this.Frequency > 0 && this.End > this.Start
                                         ? (this.End - this.Start) * 1000d / this.Frequency
                                         : null;
}

/// <summary>Counts in [StartTick, CutoffTick). Partial and Pending describe outstanding work at the end.</summary>
internal readonly record struct FrameTimingGpuInterval(
    long StartTick, long CutoffTick, long LastCompletionTick = 0, long LastPollTick = 0,
    int CarryIn = 0, int New = 0, int Issued = 0, int Partial = 0, int Pending = 0, int Polls = 0,
    int Completed = 0, int Disjoint = 0, int Unsupported = 0, int Skipped = 0, int Expired = 0,
    int Failed = 0, int Invalidated = 0, int DeviceLost = 0, int OpenPolls = 0);

/// <summary>Immutable capture evidence. Keep lead-in observations so carry-in and last progress survive import.</summary>
internal sealed record FrameTimingGpu(
    long SessionId, long StartTick, long CutoffTick, long ClockFrequency, long Dropped, ImmutableArray<FrameTimingGpuRecord> Records)
{
    /// <summary>CPU links required by the selected GPU ranges.</summary>
    internal const DetailGroup RequiredGroups = DetailGroup.Construction | DetailGroup.Renderer | DetailGroup.Blur | DetailGroup.Readback;

    /// <summary>Maximum number of sampled submissions, independent of the CPU history budget.</summary>
    internal const int Capacity = 8192;

    /// <summary>Maximum number of recorded poll returns per submission.</summary>
    internal const int MaxPolls = 128;

    /// <summary>Gets attempts lost to pool saturation, separate from evidence lost to storage limits.</summary>
    internal int Skipped { get; } = Records.Count(static row => row.Status == FrameTimingGpuStatus.Skipped);

    /// <summary>Gets the progress table computed once during freeze or import.</summary>
    internal ImmutableArray<FrameTimingGpuInterval> Intervals { get; } = Project(Records, StartTick, CutoffTick, ClockFrequency);

    private static ImmutableArray<FrameTimingGpuInterval> Project(
        ImmutableArray<FrameTimingGpuRecord> rows, long start, long cutoff, long frequency)
    {
        if (cutoff <= start)
            return [];

        // At least one second per bucket. Cap even a day-long manual capture at 256 intervals.
        var width = Math.Max(frequency, 1 + ((cutoff - start - 1) / 256));
        var intervals = new FrameTimingGpuInterval[1 + ((cutoff - start - 1) / width)];
        for (var i = 0; i < intervals.Length; i++)
        {
            var from = start + (i * width);
            intervals[i] = new(from, Math.Min(cutoff, FrameTimingCaptureTicks.Add(from, width)));
        }

        var partial = 0;
        var pending = 0;
        long lastPoll = 0;
        long lastCompletion = 0;
        foreach (ref readonly var row in rows.AsSpan())
        {
            if (row.OpenPollTick >= start && row.OpenPollTick != 0)
            {
                ref var attempt = ref At(row.OpenPollTick);
                attempt = attempt with { OpenPolls = attempt.OpenPolls + 1 };
            }

            foreach (var tick in row.PollTicks)
            {
                if (tick < start)
                {
                    lastPoll = Math.Max(lastPoll, tick);
                    continue;
                }

                ref var poll = ref At(tick);
                poll = poll with { Polls = poll.Polls + 1, LastPollTick = Math.Max(poll.LastPollTick, tick) };
            }

            if (row.ResultTick != 0 && row.ResultTick < start)
            {
                if (row.Status == FrameTimingGpuStatus.Completed)
                    lastCompletion = Math.Max(lastCompletion, row.ResultTick);
                continue;
            }

            if (row.IssueTick < start)
            {
                if (row.EndTick != 0 && row.EndTick < start)
                    pending++;
                else
                    partial++;
            }
            else
            {
                ref var issue = ref At(row.IssueTick);
                issue = issue with { New = issue.New + 1 };
            }

            if (row.EndTick >= start && row.EndTick != 0)
            {
                ref var end = ref At(row.EndTick);
                end = end with { Issued = end.Issued + 1 };
            }

            if (row.ResultTick == 0)
                continue;

            ref var result = ref At(row.ResultTick);
            // The two open counts temporarily hold the negative terminal deltas.
            result = result with
            {
                Partial = result.Partial - (row.EndTick == 0 ? 1 : 0),
                Pending = result.Pending - (row.EndTick != 0 ? 1 : 0),
            };
            result = row.Status switch
            {
                FrameTimingGpuStatus.Completed => result with
                {
                    Completed = result.Completed + 1,
                    LastCompletionTick = Math.Max(result.LastCompletionTick, row.ResultTick),
                },
                FrameTimingGpuStatus.Disjoint => result with { Disjoint = result.Disjoint + 1 },
                FrameTimingGpuStatus.Unsupported => result with { Unsupported = result.Unsupported + 1 },
                FrameTimingGpuStatus.Skipped => result with { Skipped = result.Skipped + 1 },
                FrameTimingGpuStatus.Expired => result with { Expired = result.Expired + 1 },
                FrameTimingGpuStatus.Failed => result with { Failed = result.Failed + 1 },
                FrameTimingGpuStatus.Invalidated => result with { Invalidated = result.Invalidated + 1 },
                FrameTimingGpuStatus.DeviceLost => result with { DeviceLost = result.DeviceLost + 1 },
                _ => result,
            };
        }

        foreach (ref var item in intervals.AsSpan())
        {
            var carry = partial + pending;
            partial += item.New - item.Issued + item.Partial;
            pending += item.Issued + item.Pending;
            lastPoll = Math.Max(lastPoll, item.LastPollTick);
            lastCompletion = Math.Max(lastCompletion, item.LastCompletionTick);
            item = item with { CarryIn = carry, Partial = partial, Pending = pending, LastPollTick = lastPoll, LastCompletionTick = lastCompletion };
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(intervals);

        ref FrameTimingGpuInterval At(long tick) => ref intervals[(tick - start) / width];
    }
}
