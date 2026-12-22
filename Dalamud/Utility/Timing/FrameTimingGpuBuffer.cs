using System;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading;

using Serilog;

namespace Dalamud.Utility.Timing;

/// <summary>CPU observations of the renderer device, independent of sampled GPU query ranges.</summary>
internal enum RendererDeviceCheck
{
    /// <summary>No successful query has been observed in this capture.</summary>
    Unknown,

    /// <summary>Before invoking a custom draw command.</summary>
    CallbackEntry,

    /// <summary>After a custom draw command returned.</summary>
    CallbackReturn,

    /// <summary>After restoring the graphics state used for callback capture.</summary>
    CaptureComplete,

    /// <summary>After secondary presentation and retirement, before publishing the snapshot.</summary>
    BeforePublication,

    /// <summary>After Step released its guards and before handing off to native Present.</summary>
    KernelHandoff,

    /// <summary>Before polling or issuing GPU queries for the first replay of the snapshot.</summary>
    FirstReplay,

    /// <summary>After a graphics operation or native Present reported failure.</summary>
    FailureCheck,

    /// <summary>On the next game call without an observed display result, before target acquisition and Step.</summary>
    BeforeStep,
}

/// <summary>A revocable device generation shared by all of its submissions, including a blocked issue or poll.</summary>
internal sealed class FrameTimingGpuGeneration
{
    private static long nextId;
    private long invalidation;

    /// <summary>Gets the process-local identity of these query resources.</summary>
    internal long Id { get; } = Interlocked.Increment(ref nextId);

    /// <summary>Gets the first invalidation tick, negative for device loss, or zero while valid.</summary>
    internal long Invalidation => Volatile.Read(ref this.invalidation);

    /// <summary>Revokes every association without touching an immediate context or waiting for the renderer.</summary>
    /// <param name="tick">The CPU observation time.</param>
    /// <param name="lost">Whether the device itself was lost.</param>
    internal void Invalidate(long tick, bool lost) => Interlocked.CompareExchange(ref this.invalidation, lost ? -tick : tick, 0);
}

/// <summary>
/// Append-only CPU observations. The graphics owner publishes only short markers. It holds neither
/// a writer reservation nor a reference to the arrays across a call into the driver or plugin.
/// </summary>
internal sealed class FrameTimingGpuBuffer(long sessionId, TimeProvider clock)
{
    private static readonly int CheckCount = Enum.GetValues<RendererDeviceCheck>().Length;
    private static long nextSubmission;
    private readonly long[] healthyTicks = new long[CheckCount];
    private Entry[]? entries = new Entry[FrameTimingGpu.Capacity];
    private long deadline = long.MaxValue;
    private int count;
    private long dropped;
    private int writers;
    private long publishedStep;
    private long publishedSnapshot;
    private DeviceFailure? deviceFailure;

    /// <summary>Gets a value indicating whether this capture still accepts observations.</summary>
    internal bool IsOpen => Volatile.Read(ref this.writers) >= 0;

    /// <summary>Gets a CPU observation tick, failing closed on a broken diagnostic clock.</summary>
    internal long Now
    {
        get
        {
            try
            {
                return clock.GetTimestamp();
            }
            catch (Exception)
            {
                Interlocked.Increment(ref this.dropped);
                return long.MaxValue;
            }
        }
    }

    /// <summary>Records renderer observations without writing to a log sink under graphics locks.</summary>
    /// <param name="check">The CPU boundary where the query returned.</param>
    /// <param name="reason">The result of GetDeviceRemovedReason, separate from a Present or query HRESULT.</param>
    internal void ObserveDevice(RendererDeviceCheck check, int reason)
    {
        if (!this.IsOpen || Volatile.Read(ref this.deviceFailure) is not null)
            return;

        var tick = this.Now;
        if (tick <= 0 || tick >= Volatile.Read(ref this.deadline))
            return;

        // Game and presentation threads may overlap. Keep each boundary and its timestamp
        // together without a lock or allocating a new record on every successful check.
        if (reason == 0)
            Volatile.Write(ref this.healthyTicks[(int)check], tick);
        else if (reason < 0)
            Interlocked.CompareExchange(ref this.deviceFailure, new(check, reason, tick), null);
    }

    /// <summary>Sets the exclusive clock boundary as soon as the capture is armed.</summary>
    /// <param name="tick">The nominal deadline, or the maximum tick for manual capture.</param>
    internal void SetDeadline(long tick)
    {
        if (this.deadline != tick)
            Volatile.Write(ref this.deadline, tick);
    }

    /// <summary>Closes every outstanding association immediately on stop, disable or shutdown.</summary>
    internal void Seal() => Interlocked.Or(ref this.writers, int.MinValue);

    /// <summary>Detaches the arrays on an abandoned capture.</summary>
    internal void Discard() => Interlocked.Exchange(ref this.entries, null);

    /// <summary>Checks the capture and generation before issuing another command or accepting a result.</summary>
    /// <param name="generation">The original resource lifetime.</param>
    /// <param name="tick">The CPU observation time.</param>
    /// <returns>Whether a marker can be recorded now.</returns>
    internal bool Accepts(FrameTimingGpuGeneration generation, long tick) =>
        this.IsOpen && generation.Invalidation == 0 && tick > 0 && tick < Volatile.Read(ref this.deadline);

    /// <summary>Registers the attempted range before a potentially blocking query creation or issue.</summary>
    /// <param name="generation">The graphics lifetime at issue.</param>
    /// <param name="operation">The issuing CPU operation.</param>
    /// <param name="phase">The selected range.</param>
    /// <param name="pass">The actual renderer path.</param>
    /// <param name="expires">The exclusive association deadline on the capture clock.</param>
    /// <returns>A one-based storage index, or zero for a closed or saturated history.</returns>
    internal int Begin(FrameTimingGpuGeneration generation, DetailCursor operation, DetailPhase phase, DetailPass pass, out long expires)
    {
        expires = 0;
        Interlocked.Increment(ref this.writers);
        try
        {
            var tick = this.Now;
            if (!this.Accepts(generation, tick) || Volatile.Read(ref this.entries) is not { } storage)
                return 0;

            if (Volatile.Read(ref this.count) >= storage.Length)
            {
                Interlocked.Increment(ref this.dropped);
                return 0;
            }

            var id = Interlocked.Increment(ref this.count);
            if (id > storage.Length)
            {
                Interlocked.Increment(ref this.dropped);
                return 0;
            }

            var snapshot = operation.Buffer!.Snapshot(operation);
            var step = snapshot == 0 ? operation.StepId : snapshot == this.publishedSnapshot ? this.publishedStep : 0;
            ref var entry = ref storage[id - 1];
            entry.Generation = generation;
            entry.Expires = expires = FrameTimingCaptureTicks.Add(FrameTimingCaptureTicks.Add(tick, clock.TimestampFrequency), clock.TimestampFrequency);
            entry.Identity = new(Interlocked.Increment(ref nextSubmission), generation.Id, operation.Id, step, snapshot, Environment.CurrentManagedThreadId,
                                 0, phase, pass, tick, 0, [], 0, FrameTimingGpuStatus.Partial, 0, 0, 0);
            Volatile.Write(ref entry.Ready, true);
            return id;
        }
        finally
        {
            Interlocked.Decrement(ref this.writers);
        }
    }

    /// <summary>Links sampled pre-publication work under the existing snapshot writer exclusion.</summary>
    /// <param name="step">The successful Step invocation.</param>
    /// <param name="snapshot">The identity assigned at publication.</param>
    /// <param name="tick">The publication tick.</param>
    internal void Publish(long step, long snapshot, long tick)
    {
        // At most one range is sampled between safe points. A Step's ranges precede publication
        // under the same writer guard. No lookup through the rolling CPU history is needed.
        this.publishedStep = step;
        this.publishedSnapshot = snapshot;
        if (Volatile.Read(ref this.entries) is not { } storage)
            return;

        var index = Math.Min(Volatile.Read(ref this.count), storage.Length) - 1;
        if (index >= 0 && storage[index].Identity.StepId == step)
        {
            storage[index].PublishedSnapshot = snapshot;
            Volatile.Write(ref storage[index].Publication, tick);
        }
    }

    /// <summary>Publishes the end markers after both have been issued.</summary>
    /// <param name="id">The original submission.</param>
    /// <param name="tick">The CPU observation time.</param>
    internal void End(int id, long tick)
    {
        if (Volatile.Read(ref this.entries) is { } storage)
            Volatile.Write(ref storage[id - 1].EndTick, tick);
    }

    /// <summary>Records the opportunity independently so a blocked driver call differs from a stopped renderer.</summary>
    /// <param name="id">The original submission.</param>
    /// <param name="tick">The CPU tick before the poll.</param>
    internal void BeginPoll(int id, long tick)
    {
        if (Volatile.Read(ref this.entries) is not { } storage)
            return;

        ref var entry = ref storage[id - 1];
        entry.PollStart = tick;
        Volatile.Write(ref entry.Attempts, entry.Progress + 1);
    }

    /// <summary>Publishes one observed return. A terminal status and its last poll become visible together.</summary>
    /// <param name="id">The original submission.</param>
    /// <param name="tick">The CPU observation time.</param>
    /// <param name="status">The observed query outcome.</param>
    /// <param name="polled">Whether a poll returned.</param>
    /// <param name="start">The initial GPU timestamp.</param>
    /// <param name="end">The final GPU timestamp.</param>
    /// <param name="frequency">The frequency of this pair.</param>
    /// <returns>Whether the renderer should continue polling this association.</returns>
    internal bool Observe(
        int id, long tick, FrameTimingGpuStatus status, bool polled = false, ulong start = 0, ulong end = 0, ulong frequency = 0)
    {
        if (Volatile.Read(ref this.entries) is not { } storage)
            return false;

        ref var entry = ref storage[id - 1];
        var count = entry.Progress;
        if (polled)
            entry.PollTicks[count++] = tick;

        if (status == FrameTimingGpuStatus.Pending && count == FrameTimingGpu.MaxPolls)
            status = FrameTimingGpuStatus.Expired;
        if (status != FrameTimingGpuStatus.Pending)
        {
            entry.Result = new(tick, status, start, end, frequency);
            count |= int.MinValue;
        }

        Volatile.Write(ref entry.Progress, count);
        return count >= 0;
    }

    /// <summary>Freezes only evidence observed before the CPU cutoff. No D3D resource is accessed.</summary>
    /// <param name="start">The measured start following the lead-in.</param>
    /// <param name="cutoff">The exclusive accepted cutoff.</param>
    /// <returns>Independent immutable samples and interval progress.</returns>
    internal FrameTimingGpu Freeze(long start, long cutoff)
    {
        var pending = Interlocked.Or(ref this.writers, int.MinValue) & int.MaxValue;
        if (Volatile.Read(ref this.deviceFailure) is { } failure && failure.Tick < cutoff)
            this.LogDeviceFailure(failure, start);

        var storage = Interlocked.Exchange(ref this.entries, null)!;
        var count = Math.Min(Volatile.Read(ref this.count), storage.Length);
        var records = ImmutableArray.CreateBuilder<FrameTimingGpuRecord>(count);
        for (var i = 0; i < count; i++)
        {
            ref var entry = ref storage[i];
            if (!Volatile.Read(ref entry.Ready) || entry.Identity.IssueTick >= cutoff)
                continue;

            var row = entry.Identity;
            if (Volatile.Read(ref entry.Publication) is > 0 and var published && published < cutoff)
                row = row with { SnapshotId = entry.PublishedSnapshot };

            var progress = Volatile.Read(ref entry.Progress);
            var revoked = entry.Generation.Invalidation;
            var invalid = revoked == 0 ? long.MaxValue : Math.Max(row.IssueTick, Math.Abs(revoked));
            var bound = Math.Min(cutoff, entry.Expires);
            var limit = Math.Min(bound, invalid);
            var end = Volatile.Read(ref entry.EndTick);
            if (end != 0 && end < bound && end <= invalid)
            {
                var polls = progress & int.MaxValue;
                while (polls > 0 && (entry.PollTicks[polls - 1] >= bound || entry.PollTicks[polls - 1] > invalid))
                    polls--;

                row = row with { EndTick = end, Status = FrameTimingGpuStatus.Pending, PollTicks = [.. entry.PollTicks[..polls]] };
                if (Volatile.Read(ref entry.Attempts) > polls && entry.PollStart < limit)
                    row = row with { OpenPollTick = entry.PollStart };
            }

            if (progress < 0 && entry.Result.Tick < bound && entry.Result.Tick <= invalid)
            {
                var result = entry.Result;
                row = row with { Status = result.Status, ResultTick = result.Tick };
                if (result.Status == FrameTimingGpuStatus.Completed)
                    row = row with { Start = result.Start, End = result.End, Frequency = result.Frequency };
            }
            else if (limit < cutoff)
            {
                var status = limit == entry.Expires ? FrameTimingGpuStatus.Expired :
                             revoked < 0 ? FrameTimingGpuStatus.DeviceLost : FrameTimingGpuStatus.Invalidated;
                row = row with { Status = status, ResultTick = limit };
            }

            records.Add(row);
        }

        return new(sessionId, start, cutoff, clock.TimestampFrequency, Volatile.Read(ref this.dropped) + pending, records.DrainToImmutable());
    }

    private void LogDeviceFailure(DeviceFailure failure, long start)
    {
        var previous = RendererDeviceCheck.Unknown;
        var last = 0L;
        for (var i = 1; i < this.healthyTicks.Length; i++)
        {
            var observed = Volatile.Read(ref this.healthyTicks[i]);
            if (observed > last && observed < failure.Tick)
            {
                previous = (RendererDeviceCheck)i;
                last = observed;
            }
        }

        try
        {
            var scale = 1000d / clock.TimestampFrequency;
            Log.Error(
                "GPU timing renderer device checks. Last S_OK at {Previous} ({LastMs:F6} ms), " +
                "first failure 0x{Reason:X8} at {Check} ({FailureMs:F6} ms). Times relative to capture start.",
                previous, last == 0 ? null : (last - start) * scale, failure.Reason, failure.Check, (failure.Tick - start) * scale);
        }
        catch (Exception)
        {
            // A diagnostic sink must not prevent export.
        }
    }

    private readonly record struct Result(long Tick, FrameTimingGpuStatus Status, ulong Start, ulong End, ulong Frequency);

    [InlineArray(FrameTimingGpu.MaxPolls)]
    private struct PollHistory
    {
        private long first;
    }

    private struct Entry
    {
        internal FrameTimingGpuGeneration Generation;
        internal FrameTimingGpuRecord Identity;
        internal long Expires;
        internal bool Ready;
        internal long PublishedSnapshot;
        internal long Publication;
        internal long EndTick;
        internal long PollStart;
        internal int Attempts;
        internal PollHistory PollTicks;
        internal Result Result;
        internal int Progress;
    }

    private sealed record DeviceFailure(RendererDeviceCheck Check, int Reason, long Tick);
}
