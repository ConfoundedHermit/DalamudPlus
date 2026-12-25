using System.Threading;

namespace Dalamud.Interface.Internal.ReShadeHandling;

/// <summary>
/// Correlates ReShade events 72, 74 and 75 with one outer game Present. Only the presenting thread
/// can reserve a draw. Lifecycle callbacks may revoke that reservation from any thread.
/// </summary>
internal sealed class ReShadeEventAdmission
{
    private readonly Lock gate = new();
    private nint nativeChain;
    private nint swapChain;
    private nint queue;
    private nint runtime;
    private (nint Runtime, nint Queue) destroyed;
    private int generation;
    private volatile int strikes;
    private volatile bool active;
    private volatile int observerThread;
    private int owner;
    private nint probeQueue;
    private Stage stage;

    /// <summary>Initializes a new instance of the <see cref="ReShadeEventAdmission"/> class.</summary>
    internal ReShadeEventAdmission()
    {
    }

    private enum Stage
    {
        Waiting,
        Presented,
        Delivered,
        Consumed,
        Ambiguous,
    }

    /// <summary>Gets a value indicating whether this callback may inspect native event arguments.</summary>
    internal bool CanObserve => this.observerThread == Environment.CurrentManagedThreadId;

    /// <summary>Gets a value indicating whether a complete observation qualified the late event.</summary>
    internal bool IsActive => this.active;

    /// <summary>Gets a value indicating whether a verified replacement or runtime restart is required.</summary>
    internal bool IsDisabled => this.strikes >= 2;

    /// <summary>Selects the draw location before preparing the frame.</summary>
    /// <param name="nativeChain">The verified native swap chain shared with ReShade.</param>
    /// <param name="generation">The game target generation.</param>
    /// <returns>Whether to defer this frame's draw to event 75.</returns>
    internal bool BeginFrame(nint nativeChain, int generation)
    {
        using var held = this.gate.EnterScope();
        if (nativeChain != this.nativeChain || generation != this.generation)
        {
            this.Revoke();
            this.nativeChain = nativeChain;
            this.generation = generation;
        }

        this.observerThread = 0;
        this.owner = nativeChain != 0 && !this.IsDisabled ? Environment.CurrentManagedThreadId : 0;
        this.probeQueue = 0;
        this.stage = Stage.Waiting;
        return this.active;
    }

    /// <summary>Opens observation only for a drawable frame handed to native Present.</summary>
    internal void Publish()
    {
        using var held = this.gate.EnterScope();
        if (this.owner == Environment.CurrentManagedThreadId)
            this.observerThread = this.owner;
    }

    /// <summary>Coalesces command execution and flush notifications on the same queue.</summary>
    /// <param name="queue">The event 72 command queue.</param>
    internal void ExecuteCommandList(nint queue)
    {
        using var held = this.gate.EnterScope();
        if (!this.CanObserve || queue == 0 || this.stage != Stage.Waiting)
            return;

        if (this.probeQueue != 0 && this.probeQueue != queue)
            this.stage = Stage.Ambiguous;
        this.probeQueue = queue;
    }

    /// <summary>Matches event 74 to a preceding execution on the presenting queue.</summary>
    /// <param name="queue">The presenting queue.</param>
    /// <param name="swapChain">The ReShade swap chain.</param>
    /// <param name="nativeChain">The swap chain's native identity.</param>
    /// <param name="fullCoverage">Whether the whole game target may be written.</param>
    internal void Present(nint queue, nint swapChain, nint nativeChain, bool fullCoverage)
    {
        using var held = this.gate.EnterScope();
        if (!this.CanObserve)
            return;

        // Another swap chain on this queue can consume the execution probe.
        var probed = this.probeQueue == queue && queue != 0;
        if (probed)
            this.probeQueue = 0;
        if (nativeChain != this.nativeChain)
            return;

        if (!fullCoverage || swapChain == 0 || queue == 0 ||
            (this.swapChain != 0 && (this.swapChain != swapChain || this.queue != queue)))
        {
            this.Revoke();
            return;
        }

        if (!probed || this.stage != Stage.Waiting)
        {
            this.stage = Stage.Ambiguous;
            return;
        }

        this.swapChain = swapChain;
        this.queue = queue;
        this.stage = Stage.Presented;
    }

    /// <summary>Reserves the only draw attempt at event 75 after a successful warmup frame.</summary>
    /// <param name="runtime">The effect runtime.</param>
    /// <param name="queue">The runtime's command queue.</param>
    /// <param name="nativeChain">The runtime's native swap chain.</param>
    /// <returns>Whether the caller may attempt to draw.</returns>
    internal bool RuntimeEvent(nint runtime, nint queue, nint nativeChain)
    {
        using var held = this.gate.EnterScope();
        if (!this.CanObserve || nativeChain != this.nativeChain)
            return false;

        if (this.stage != Stage.Presented)
        {
            this.stage = Stage.Ambiguous;
            return false;
        }

        if (runtime == 0 || queue != this.queue || (this.runtime != 0 && runtime != this.runtime))
        {
            this.Revoke();
            return false;
        }

        this.runtime = runtime;
        this.destroyed = default;
        this.stage = Stage.Delivered;
        return this.active;
    }

    /// <summary>Consumes the reservation immediately before drawing, after reacquiring the target.</summary>
    /// <returns>Whether the reservation is still valid.</returns>
    internal bool TryConsume()
    {
        using var held = this.gate.EnterScope();
        if (!this.CanObserve || !this.active || this.stage != Stage.Delivered)
            return false;

        this.stage = Stage.Consumed;
        return true;
    }

    /// <summary>Expires the publication on draw failure or native return and selects the next frame's route.</summary>
    /// <param name="drawFailed">Whether the late draw failed, even if it already consumed its reservation.</param>
    internal void EndFrame(bool drawFailed = false)
    {
        using var held = this.gate.EnterScope();
        if (this.owner != Environment.CurrentManagedThreadId)
            return;

        this.owner = 0;
        if (!this.CanObserve)
            return;

        this.observerThread = 0;
        if (!this.active)
        {
            this.active = !drawFailed && this.stage == Stage.Delivered;
        }
        else if (drawFailed || this.stage != Stage.Consumed)
        {
            // A miss, repeat or failed attempt costs at most one strike per published frame.
            this.active = false;
            this.strikes++;
        }
    }

    /// <summary>Revokes the current observation and any outstanding reservation.</summary>
    /// <param name="replaced">Whether the game verified successful target replacement.</param>
    internal void Invalidate(bool replaced = false)
    {
        using var held = this.gate.EnterScope();
        this.Revoke(replaced);
    }

    /// <summary>Revokes the selected chain without assuming that a resize succeeded.</summary>
    /// <param name="nativeChain">The notified swap chain's native identity.</param>
    internal void SwapChainLifecycle(nint nativeChain)
    {
        using var held = this.gate.EnterScope();
        if (nativeChain != 0 && nativeChain == this.nativeChain)
            this.Revoke();
    }

    /// <summary>Remembers a selected runtime teardown as possible evidence of a restart.</summary>
    /// <param name="runtime">The destroyed effect runtime.</param>
    internal void RuntimeDestroyed(nint runtime)
    {
        using var held = this.gate.EnterScope();
        if (runtime == 0 || runtime != this.runtime)
            return;

        var previousQueue = this.queue;
        this.Revoke();
        this.destroyed = (runtime, previousQueue);
    }

    /// <summary>Recognizes a distinct runtime on the same chain and queue after teardown.</summary>
    /// <param name="runtime">The initialized effect runtime.</param>
    /// <param name="queue">The runtime's command queue.</param>
    /// <param name="nativeChain">The runtime's native swap chain.</param>
    internal void RuntimeInitialized(nint runtime, nint queue, nint nativeChain)
    {
        using var held = this.gate.EnterScope();
        if (runtime != 0 && nativeChain == this.nativeChain && this.destroyed.Runtime != 0)
            this.Revoke(queue == this.destroyed.Queue && runtime != this.destroyed.Runtime);
    }

    private void Revoke(bool reset = false)
    {
        this.observerThread = this.owner = 0;
        this.active = false;
        this.swapChain = this.queue = this.runtime = 0;
        // Swap-chain notifications between runtime destruction and initialization also occur
        // on failed resizes and color-space changes. They cancel the evidence of a restart.
        this.destroyed = default;
        if (reset)
            this.strikes = 0;
    }
}
