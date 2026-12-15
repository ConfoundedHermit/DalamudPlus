using System;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>Tracks aggregate visibility of the once-per-frame capture controls without taking a graphics lock.</summary>
/// <param name="recorder">The recorder that owns the visibility evidence.</param>
/// <param name="afterObservationAcquired">An optional callback before mutating state, for ordering tests.</param>
internal sealed class FrameTimingCaptureControls(FrameTimingRecorder recorder, Action? afterObservationAcquired = null)
{
    private const long Monitor = 1;
    private const long DebugMenu = 2;
    private const long ControlsMask = Monitor | DebugMenu;
    private const long Known = 4;
    private const long StateMask = ControlsMask | Known;
    private long state;

    /// <summary>Gets the controls tracker shared by the internal UI and the backend.</summary>
    internal static FrameTimingCaptureControls Instance { get; } = new(FrameTimingRecorder.Instance);

    /// <summary>Gets the state and visibility generation in a single atomic sample. Zero means unknown.</summary>
    internal long State => Volatile.Read(ref this.state);

    /// <summary>Gets a value indicating whether the Debug menu should be drawn.</summary>
    internal bool IsDebugMenuOpen => (this.State & DebugMenu) != 0;

    /// <summary>Checks whether the sampled controls state was known hidden.</summary>
    /// <param name="sample">A value of <see cref="State"/>.</param>
    /// <returns>Whether both controls were hidden at the sample.</returns>
    internal static bool IsHidden(long sample) => (sample & StateMask) == Known;

    /// <summary>Checks whether the sampled controls state was known visible.</summary>
    /// <param name="sample">A value of <see cref="State"/>.</param>
    /// <returns>Whether at least one control was visible at the sample.</returns>
    internal static bool IsVisible(long sample) => (sample & ControlsMask) != 0;

    /// <summary>Gets the generation of a sampled state, without its control flags.</summary>
    /// <param name="sample">A value of <see cref="State"/>.</param>
    /// <returns>The monotonic generation, or zero for an unknown state.</returns>
    internal static long GetGeneration(long sample) => sample & ~StateMask;

    /// <summary>Initializes the controls with the monitor closed.</summary>
    /// <param name="debugMenuOpen">Whether startup settings open the Debug menu.</param>
    internal void Initialize(bool debugMenuOpen) => this.Update(ControlsMask, debugMenuOpen ? DebugMenu : 0);

    /// <summary>Updates the authoritative Debug menu state, independently of the monitor.</summary>
    /// <param name="open">Whether to open the Debug menu.</param>
    internal void SetDebugMenuOpen(bool open) => this.Update(DebugMenu, open ? DebugMenu : 0);

    /// <summary>Observes the monitor opening or closing on the draw thread.</summary>
    /// <param name="open">Whether the monitor is open.</param>
    internal void SetMonitorOpen(bool open) => this.Update(Monitor, open ? Monitor : 0);

    private void Update(long mask, long open)
    {
        var knownMask = mask | Known;
        var desired = open | Known;
        if ((this.State & knownMask) == desired)
            return;

        // The timer must see a potentially unpublished visibility observation if it freezes during this change.
        using var observation = recorder.BeginControlsCapturePoint(out var unboundChange);
        using var change = unboundChange;
        afterObservationAcquired?.Invoke();
        long previous;
        long next;
        long beforeTick;
        bool visibilityChanged;
        do
        {
            previous = this.State;
            if ((previous & knownMask) == desired)
                return;

            // Update only the caller's bits. Another thread may open the menu while the monitor closes.
            next = ((previous & ~StateMask) + (StateMask + 1)) | (previous & StateMask & ~mask) | desired;
            visibilityChanged = previous == 0 || IsVisible(previous) != IsVisible(next);
            // Re-sample on retry, after reading the state this successful attempt will replace.
            beforeTick = visibilityChanged ? observation.SampleTick() : 0;
        }
        while (Interlocked.CompareExchange(ref this.state, next, previous) != previous);

        if (visibilityChanged)
        {
            observation.RecordControlsTransition(IsVisible(next) ? FrameTimingSpan.CaptureControlsVisible : FrameTimingSpan.CaptureControlsHidden,
                                                 GetGeneration(next), beforeTick, IsVisible(previous));
        }
    }
}
