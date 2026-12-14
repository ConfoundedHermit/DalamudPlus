using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>Separates acquisition from ownership of an interface or backend render lock.</summary>
internal readonly ref struct FrameTimingRenderLock
{
    private readonly Lock.Scope scope;
    private readonly DetailScope hold;
    private readonly ref int depth;
    private readonly bool observed;

    /// <summary>Initializes a new instance of the <see cref="FrameTimingRenderLock"/> struct.</summary>
    /// <param name="gate">The existing recursive gate.</param>
    /// <param name="depth">Observed recursion levels protected by this same gate.</param>
    /// <param name="backendId">The backend generation or null for the interface gate.</param>
    internal FrameTimingRenderLock(Lock gate, ref int depth, uint? backendId = null)
    {
        this.depth = ref depth;
        this.observed = FrameTimingDetail.Enabled(DetailGroup.Synchronization);
        if (!this.observed)
        {
            this.scope = gate.EnterScope();
            return;
        }

        // Only read depth before entry if this thread already owns it. A capture can
        // start inside an unobserved outermost acquisition.
        var ordinal = gate.IsHeldByCurrentThread ? depth == 0 ? -1 : depth + 1 : 1;
        using var wait = FrameTimingDetail.Begin(
            backendId.HasValue ? DetailPhase.BackendRenderWait : DetailPhase.InterfaceRenderWait,
            DetailGroup.Synchronization, ordinal: ordinal, target: backendId.GetValueOrDefault());
        this.scope = gate.EnterScope();
        wait.End();
        depth++;
        this.hold = FrameTimingDetail.Begin(
            backendId.HasValue ? DetailPhase.BackendRenderHold : DetailPhase.InterfaceRenderHold,
            DetailGroup.Synchronization, ordinal: ordinal, target: backendId.GetValueOrDefault());
    }

    /// <summary>Ends the observed hold when the caller releases this recursion level.</summary>
    public void Dispose()
    {
        if (this.observed)
            this.depth--;
        this.scope.Dispose();
        this.hold.End();
    }
}
