using System;
using System.Collections.Immutable;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>The event that ended the capture's exclusive timing range.</summary>
internal enum FrameTimingCaptureStopReason
{
    /// <summary>The operator requested Stop.</summary>
    Manual,

    /// <summary>The nominal timed deadline was reached.</summary>
    Deadline,

    /// <summary>Live collection was disabled.</summary>
    Disabled,

    /// <summary>The capture reached its record capacity.</summary>
    Capacity,

    /// <summary>The recorder began shutdown.</summary>
    Shutdown,
}

/// <summary>Status for the staged, recording, or finalizing capture.</summary>
internal readonly record struct FrameTimingCaptureStatus(
    long StartTick, long? DeadlineTick, long? CutoffTick, FrameTimingCaptureStopReason? StopReason, long CaptureId, bool Sanitize);

/// <summary>Settings fixed when a capture is armed. A null duration selects a manual capture.</summary>
internal sealed record FrameTimingCaptureOptions(
    TimeSpan LeadIn, TimeSpan? Duration, FrameTimingCaptureSettings Settings, FrameTimingCaptureNotes Notes)
{
    /// <summary>Gets the optional selection for this capture only. The file stores it with the detail bounds.</summary>
    internal DetailGroup Details { get; init; }

    /// <summary>Gets a value indicating whether this capture samples GPU command ranges.</summary>
    internal bool GpuTiming { get; init; }

    /// <summary>Gets a value indicating whether every export of this local capture must be sanitized.</summary>
    internal bool Sanitize { get; init; }
}

/// <summary>Defines the tick arithmetic shared by capture timing and file validation.</summary>
internal static class FrameTimingCaptureTicks
{
    /// <summary>Converts an interval to clock ticks, rounding a partial tick up.</summary>
    /// <param name="duration">The interval to convert.</param>
    /// <param name="frequency">The number of clock ticks per second.</param>
    /// <returns>The rounded number of clock ticks in the interval.</returns>
    internal static long FromDuration(TimeSpan duration, long frequency) =>
        checked((long)Math.Ceiling(duration.TotalSeconds * frequency));

    /// <summary>Adds a nonnegative interval to a clock tick without overflowing the clock range.</summary>
    /// <param name="tick">The starting clock tick.</param>
    /// <param name="delta">The nonnegative number of ticks to add.</param>
    /// <returns>The resulting tick, clamped to the maximum tick.</returns>
    internal static long Add(long tick, long delta) => tick > long.MaxValue - delta ? long.MaxValue : tick + delta;
}

/// <summary>Bounds capture allocation and estimates capacity across presentation routes.</summary>
internal static class FrameTimingCaptureLimits
{
    /// <summary>The record budget for manual and short timed captures.</summary>
    internal const int DefaultRecords = 256 * 1024;

    /// <summary>The largest record budget supported by the collector and file format.</summary>
    internal const int MaximumRecords = 640 * 1024;

    /// <summary>The default number of callback cycles per second used for storage planning.</summary>
    internal const int DefaultPlanningCyclesPerSecond = 144;

    /// <summary>The lower bound for the timed storage planning rate.</summary>
    internal const int MinimumPlanningCyclesPerSecond = 1;

    /// <summary>The upper bound for the timed storage planning rate.</summary>
    internal const int MaximumPlanningCyclesPerSecond = 1000;

    /// <summary>Allow for game fallback, both ReShade listeners and framework reacquisition, plus headroom.</summary>
    internal const int PlanningRecordsPerCycle = 42;

    /// <summary>Budgets timed storage for the busiest supported single-delivery path.</summary>
    /// <param name="duration">The measured duration, or null for a manual capture.</param>
    /// <param name="expectedCyclesPerSecond">The planning rate, not the chart's analysis target.</param>
    /// <returns>The fixed allocation for this capture, subject to the same hard cap at all rates.</returns>
    internal static int ForDuration(TimeSpan? duration, int expectedCyclesPerSecond = DefaultPlanningCyclesPerSecond)
    {
        if (duration is not { } timed)
            return DefaultRecords;

        var rate = Math.Clamp(expectedCyclesPerSecond, MinimumPlanningCyclesPerSecond, MaximumPlanningCyclesPerSecond);
        return (int)Math.Clamp(Math.Ceiling(timed.TotalSeconds * rate * PlanningRecordsPerCycle), DefaultRecords, MaximumRecords);
    }
}

/// <summary>A completed capture detached from all mutable writer storage.</summary>
internal sealed record FrameTimingFrozenCapture(
    FrameTimingCaptureOptions Options,
    FrameTimingCaptureStopReason StopReason,
    FrameTimingSummary Summary,
    long ArmedTick,
    ImmutableArray<FrameTimingRecord> LeadInEvidence,
    bool LeadInCoverageComplete,
    FrameTimingCaptureQualification Qualification)
{
    /// <summary>Initializes a new instance of the <see cref="FrameTimingFrozenCapture"/> class and qualifies its evidence.</summary>
    /// <param name="options">The options recorded when the capture was armed.</param>
    /// <param name="stopReason">The reason the capture ended.</param>
    /// <param name="summary">The retained measurements and coverage.</param>
    /// <param name="armedTick">The time at which capture began, including lead-in.</param>
    /// <param name="leadInEvidence">The retained evidence from the lead-in.</param>
    /// <param name="leadInCoverageComplete">Whether all lead-in evidence was retained.</param>
    internal FrameTimingFrozenCapture(
        FrameTimingCaptureOptions options, FrameTimingCaptureStopReason stopReason, FrameTimingSummary summary,
        long armedTick, ImmutableArray<FrameTimingRecord> leadInEvidence, bool leadInCoverageComplete)
        : this(
            options, stopReason, summary, armedTick, leadInEvidence, leadInCoverageComplete,
            FrameTimingCaptureQualification.Analyze(armedTick, summary, leadInEvidence, leadInCoverageComplete))
    {
    }

    // A record copy may be used to build a shared view. Keep local callback evidence
    // exclusively on the original instance published by the freeze worker.
    private FrameTimingFrozenCapture(FrameTimingFrozenCapture source)
    {
        this.Options = source.Options;
        this.StopReason = source.StopReason;
        this.Summary = source.Summary;
        this.ArmedTick = source.ArmedTick;
        this.LeadInEvidence = source.LeadInEvidence;
        this.LeadInCoverageComplete = source.LeadInCoverageComplete;
        this.Qualification = source.Qualification;
        this.Identity = source.Identity;
        this.CollectorVersion = source.CollectorVersion;
        this.Details = source.Details;
        this.Gpu = source.Gpu;
        this.DetailView = source.DetailView;
    }

    /// <summary>Gets the recorder's identity for this capture, or zero for a capture not frozen by the recorder.</summary>
    internal long Identity { get; init; }

    /// <summary>Gets the original file collector, or zero for a local capture.</summary>
    internal int CollectorVersion { get; init; }

    /// <summary>Gets the independently bounded contributor evidence, if requested.</summary>
    internal FrameTimingDetails? Details { get; init; }

    /// <summary>Gets the GPU submission evidence observed by the CPU before cutoff, when requested.</summary>
    internal FrameTimingGpu? Gpu { get; init; }

    /// <summary>Gets the compact analysis prepared by the freeze worker.</summary>
    internal FrameTimingDetailProjection? DetailView { get; init; }

    /// <summary>Gets the local monitor's slow callbacks, absent on imports and copies.</summary>
    internal SlowCallbackSummary? SlowCallbacks { get; init; }

    /// <summary>Gets the open operations and coverage at the accepted cutoff.</summary>
    internal FrameTimingRecovery Recovery => this.Summary.Recovery;
}

/// <summary>Holds the single export slot until writing succeeds or fails.</summary>
internal sealed class FrameTimingCaptureExportLease(FrameTimingFrozenCapture capture, Action release) : IDisposable
{
    private Action? release = release;

    /// <summary>Gets the frozen capture retained for export.</summary>
    internal FrameTimingFrozenCapture Capture { get; } = capture;

    /// <summary>Releases the slot without changing the frozen capture.</summary>
    public void Dispose() => Interlocked.Exchange(ref this.release, null)?.Invoke();
}
