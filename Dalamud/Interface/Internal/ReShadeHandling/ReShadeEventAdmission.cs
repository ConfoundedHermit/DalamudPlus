using System.Threading;

using Serilog;

namespace Dalamud.Interface.Internal.ReShadeHandling;

/// <summary>
/// Correlates one receiver's selected event with an outer game Present. All identities are opaque.
/// Only the presenting thread may deliver a draw. Lifecycle notifications can revoke it from any thread.
/// </summary>
internal sealed class ReShadeEventAdmission
{
    private readonly Lock gate = new();
    private readonly bool presentOnly;
    private nint nativeChain;
    private nint swapChain;
    private nint queue;
    private nint runtime;
    private (nint Runtime, nint Queue) destroyed;
    private int generation;
    private int observerThread;
    private Frame frame;

    /// <summary>Initializes a new instance of the <see cref="ReShadeEventAdmission"/> class.</summary>
    /// <param name="mode">The verified registration's startup setting.</param>
    internal ReShadeEventAdmission(ReShadeHandlingMode mode)
    {
        this.presentOnly = mode switch
        {
            ReShadeHandlingMode.ReShadeAddonPresent => true,
            ReShadeHandlingMode.Default or ReShadeHandlingMode.ReShadeAddonReShadeOverlay => false,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
    }

    /// <summary>Result of the last completed observation or change of eligibility.</summary>
    internal enum Observation
    {
        /// <summary>The game draws until one complete observation succeeds.</summary>
        Observing,

        /// <summary>The execution probe could not be matched to the game Present.</summary>
        NoCapability,

        /// <summary>No selected runtime event followed a qualified Present.</summary>
        NoRuntime,

        /// <summary>Event order, identity or delivery count was ambiguous.</summary>
        Ambiguous,

        /// <summary>Writing the whole target was unsafe.</summary>
        InsufficientCoverage,

        /// <summary>The selected event can draw the next publication.</summary>
        Active,

        /// <summary>The game draws until one fresh observation succeeds.</summary>
        Strike,

        /// <summary>Two strikes require verified replacement or restart.</summary>
        Disabled,
    }

    /// <summary>Causes of a single strike. Contention can coincide with repeats.</summary>
    [Flags]
    internal enum Failure
    {
        /// <summary>No strike.</summary>
        None = 0,

        /// <summary>No matched delivery arrived before native return.</summary>
        Missing = 1,

        /// <summary>An additional delivery could represent a different output.</summary>
        AmbiguousRepeat = 2,

        /// <summary>The first delivery failed framework admission.</summary>
        Contended = 4,
    }

    /// <summary>Gets a value indicating whether this callback can inspect the native arguments.</summary>
    internal bool CanObserve => Volatile.Read(ref this.observerThread) == Environment.CurrentManagedThreadId;

    /// <summary>Gets a value indicating whether the event route has qualified.</summary>
    internal bool IsActive => this.Reason == Observation.Active;

    /// <summary>Gets the current route decision.</summary>
    internal Observation Reason { get; private set; }

    /// <summary>Gets the strike count since verified replacement or restart.</summary>
    internal int Strikes { get; private set; }

    /// <summary>Gets the reasons for the most recent strike.</summary>
    internal Failure LastStrike { get; private set; }

    /// <summary>Gets matching deliveries, including repeats, for the current or most recent call.</summary>
    internal int Deliveries => this.frame.Deliveries;

    /// <summary>Gets the number of proven duplicates among these deliveries.</summary>
    internal int Duplicates => this.frame.Duplicates;

    /// <summary>Reads one consistent decision even if another thread reports a lifecycle change.</summary>
    /// <returns>Route state and strike history from the same observation.</returns>
    internal (Observation Reason, int Strikes, Failure LastStrike) GetStatus()
    {
        using var held = this.gate.EnterScope();
        return (this.Reason, this.Strikes, this.LastStrike);
    }

    /// <summary>Chooses the route before Step. A skipped or failed Step leaves observation closed.</summary>
    /// <param name="nativeChain">Verified identity shared by the game's target and ReShade's native references.</param>
    /// <param name="generation">The current game target generation.</param>
    /// <returns>Whether to leave this publication for the selected event.</returns>
    internal bool BeginFrame(nint nativeChain, int generation)
    {
        using var held = this.gate.EnterScope();
        if (nativeChain == 0 || nativeChain != this.nativeChain || generation != this.generation)
        {
            this.Revoke(Observation.Observing);
            Volatile.Write(ref this.nativeChain, nativeChain);
            this.generation = generation;
        }

        Volatile.Write(ref this.observerThread, 0);
        this.frame = default;
        if (nativeChain != 0)
            this.frame.Owner = Environment.CurrentManagedThreadId;
        return this.IsActive;
    }

    /// <summary>Opens observation immediately before handing a drawable publication to native Present.</summary>
    internal void Publish()
    {
        using var held = this.gate.EnterScope();
        if (this.frame.Owner == Environment.CurrentManagedThreadId)
            Volatile.Write(ref this.observerThread, this.frame.Owner);
    }

    /// <summary>Coalesces execute and flush evidence until the corresponding Present.</summary>
    /// <param name="queue">The event 72 command queue.</param>
    internal void ExecuteCommandList(nint queue)
    {
        using var held = this.gate.EnterScope();
        if (!this.CanObserve || queue == 0)
            return;

        if (this.frame.ProbeQueue != 0 && this.frame.ProbeQueue != queue)
            this.frame.AmbiguousOrder = true;
        this.frame.ProbeQueue = queue;
    }

    /// <summary>Matches event 74 and records its coverage for the selected runtime event.</summary>
    /// <param name="queue">The command queue.</param>
    /// <param name="swapChain">The ReShade swap-chain interface.</param>
    /// <param name="nativeChain">The native identity exposed by this interface.</param>
    /// <param name="fullCoverage">Whether the whole game target may be written.</param>
    /// <param name="provenDuplicate">Independent evidence that this repeats the same output.</param>
    /// <returns>Whether the caller owns the only attempt to draw at event 74.</returns>
    internal bool Present(nint queue, nint swapChain, nint nativeChain, bool fullCoverage, bool provenDuplicate = false)
    {
        using var held = this.gate.EnterScope();
        if (!this.CanObserve)
            return false;

        // A secondary Present can consume a probe on the main queue. Never reuse it for the game.
        var probed = this.frame.ProbeQueue == queue && queue != 0;
        if (probed)
            this.frame.ProbeQueue = 0;
        if (nativeChain != this.nativeChain)
            return false;

        if (!fullCoverage)
        {
            this.Revoke(Observation.InsufficientCoverage);
            return false;
        }

        if (this.frame.AmbiguousOrder || swapChain == 0 || queue == 0 ||
            (this.swapChain != 0 && (this.swapChain != swapChain || this.queue != queue)))
        {
            this.Revoke(Observation.Ambiguous);
            return false;
        }

        if (!probed && !this.frame.MatchedPresent)
        {
            this.frame.AmbiguousOrder = true;
            return false;
        }

        this.swapChain = swapChain;
        this.queue = queue;
        this.frame.MatchedPresent = true;
        return this.presentOnly && this.Deliver(provenDuplicate);
    }

    /// <summary>Matches the selected late or Overlay listener to this call's earlier Present.</summary>
    /// <param name="runtime">The ReShade effect runtime.</param>
    /// <param name="queue">The queue reported by this runtime.</param>
    /// <param name="nativeChain">The runtime's native identity.</param>
    /// <param name="provenDuplicate">Independent evidence that this repeats the same output.</param>
    /// <returns>Whether the caller owns the only attempt to draw at this event.</returns>
    internal bool RuntimeEvent(nint runtime, nint queue, nint nativeChain, bool provenDuplicate = false)
    {
        using var held = this.gate.EnterScope();
        if (!this.CanObserve || this.presentOnly || nativeChain != this.nativeChain)
            return false;

        if (!this.frame.MatchedPresent)
        {
            this.frame.AmbiguousOrder = true;
            return false;
        }

        if (runtime == 0 || queue != this.queue || (this.runtime != 0 && runtime != this.runtime))
        {
            this.Revoke(Observation.Ambiguous);
            return false;
        }

        Volatile.Write(ref this.runtime, runtime);
        this.destroyed = default;
        return this.Deliver(provenDuplicate);
    }

    /// <summary>Records failed nonblocking framework admission after reserving this publication.</summary>
    internal void Contended()
    {
        using var held = this.gate.EnterScope();
        if (this.CanObserve && this.frame.Reserved)
        {
            this.frame.Reserved = false;
            this.frame.Failure |= Failure.Contended;
        }
    }

    /// <summary>Consumes a reserved draw inside the existing snapshot reader.</summary>
    /// <param name="generation">The revalidated game target generation.</param>
    /// <returns>Whether to enter the renderer.</returns>
    internal bool CanDraw(int generation)
    {
        using var held = this.gate.EnterScope();
        if (!this.CanObserve || !this.frame.Reserved)
            return false;

        if (generation != this.generation)
        {
            this.Revoke(Observation.Observing);
            return false;
        }

        this.frame.Reserved = false;
        return true;
    }

    /// <summary>Expires this publication and selects the next route after normal native return.</summary>
    /// <param name="returnedNormally">Whether the native call returned normally.</param>
    /// <param name="provenRetry">Whether independent evidence establishes a retry of the same output.</param>
    /// <returns>The strike assessed for this call only, with all contributing causes.</returns>
    internal (int Strike, Failure Causes) EndFrame(bool returnedNormally, bool provenRetry = false)
    {
        using var held = this.gate.EnterScope();
        var assess = this.CanObserve && returnedNormally && !provenRetry;
        Volatile.Write(ref this.observerThread, 0);
        this.frame.Owner = 0;
        if (!assess || this.Strikes == 2 || (this.Deliveries > 0 && this.Deliveries == this.Duplicates))
            return default;

        var missing = this.Deliveries == 0;
        if (!this.IsActive)
        {
            this.Reason = !this.frame.MatchedPresent ? Observation.NoCapability :
                          missing ? Observation.NoRuntime :
                          this.frame.Failure != Failure.None ? Observation.Ambiguous : Observation.Active;
            return default;
        }

        if (missing)
            this.frame.Failure |= Failure.Missing;
        if (this.frame.Failure == Failure.None)
            return default;

        this.LastStrike = this.frame.Failure;
        this.Reason = ++this.Strikes == 2 ? Observation.Disabled : Observation.Strike;
        return (this.Strikes, this.LastStrike);
    }

    /// <summary>Revokes the current observation and any reserved draw.</summary>
    /// <param name="replaced">Whether a successful main-target replacement has been verified.</param>
    internal void Invalidate(bool replaced = false)
    {
        bool reset;
        using (this.gate.EnterScope())
        {
            reset = replaced && this.Strikes != 0;
            this.Revoke(Observation.Observing, replaced);
        }

        if (reset)
            Log.Information("Reset ReShade strikes after verified main-target replacement.");
    }

    /// <summary>Revokes a main-chain observation without inferring replacement from resize flags.</summary>
    /// <param name="nativeChain">The native identity of the notified chain.</param>
    /// <returns>Whether the notification revoked the selected chain.</returns>
    internal bool SwapChainLifecycle(nint nativeChain)
    {
        if (nativeChain == 0 || nativeChain != Volatile.Read(ref this.nativeChain))
            return false;

        using var held = this.gate.EnterScope();
        if (nativeChain != this.nativeChain)
            return false;

        this.Revoke(Observation.Observing);
        return true;
    }

    /// <summary>Revokes only a runtime already correlated with the selected chain.</summary>
    /// <param name="runtime">The destroyed effect runtime.</param>
    /// <returns>Whether the notification revoked the selected runtime.</returns>
    internal bool RuntimeDestroyed(nint runtime)
    {
        if (runtime == 0 || runtime != Volatile.Read(ref this.runtime))
            return false;

        using var held = this.gate.EnterScope();
        if (runtime != this.runtime)
            return false;

        var previousQueue = this.queue;
        this.Revoke(Observation.Observing);
        this.destroyed = (runtime, previousQueue);
        return true;
    }

    /// <summary>Checks for a distinct runtime following a selected teardown.</summary>
    /// <param name="runtime">The initialized effect runtime.</param>
    /// <param name="queue">The runtime's queue.</param>
    /// <param name="nativeChain">The runtime's native chain.</param>
    /// <param name="verifiedNewInstance">Independent proof of a restart despite pointer reuse.</param>
    /// <returns>Whether the selected runtime's restart changed the strike count.</returns>
    internal bool RuntimeInitialized(nint runtime, nint queue, nint nativeChain, bool verifiedNewInstance = false)
    {
        if (runtime == 0 || queue == 0 || nativeChain == 0 || nativeChain != Volatile.Read(ref this.nativeChain))
            return false;

        var reset = false;
        using (this.gate.EnterScope())
        {
            if (nativeChain != this.nativeChain)
                return false;

            // Resize and color-space resets emit runtime destruction before swap-chain destruction.
            // Either swap-chain notification cancels the pending evidence, even across failed resizes.
            if (this.destroyed.Runtime != 0)
            {
                var restart = queue == this.destroyed.Queue && (runtime != this.destroyed.Runtime || verifiedNewInstance);
                reset = restart && this.Strikes != 0;
                this.Revoke(Observation.Observing, restart);
            }
            else if (this.presentOnly && this.queue == queue && this.runtime == 0)
            {
                Volatile.Write(ref this.runtime, runtime);
            }
        }

        if (reset)
            Log.Information("Reset ReShade strikes after verified main runtime restart.");
        return reset;
    }

    private bool Deliver(bool provenDuplicate)
    {
        ++this.frame.Deliveries;
        if (provenDuplicate)
        {
            ++this.frame.Duplicates;
            return false;
        }

        if (this.Deliveries - this.Duplicates > 1)
        {
            this.frame.Failure |= Failure.AmbiguousRepeat;
            return false;
        }

        // Reserve before the caller tries the framework guard. A skipped attempt cannot be retried.
        this.frame.Reserved = this.IsActive;
        return this.frame.Reserved;
    }

    private void Revoke(Observation reason, bool reset = false)
    {
        Volatile.Write(ref this.observerThread, 0);
        this.frame.Owner = 0;
        this.swapChain = this.queue = 0;
        Volatile.Write(ref this.runtime, 0);
        this.destroyed = default;
        if (reset)
        {
            this.Strikes = 0;
            this.LastStrike = Failure.None;
        }

        this.Reason = this.Strikes == 2 ? Observation.Disabled : reason;
    }

    private struct Frame
    {
        public int Owner;
        public nint ProbeQueue;
        public bool AmbiguousOrder;
        public bool MatchedPresent;
        public bool Reserved;
        public int Deliveries;
        public int Duplicates;
        public Failure Failure;
    }
}
