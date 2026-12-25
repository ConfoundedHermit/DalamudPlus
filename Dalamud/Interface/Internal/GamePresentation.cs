using System.Threading;

namespace Dalamud.Interface.Internal;

/// <summary>Admits one outer Present on the framework thread and keeps both game hooks alive through native return.</summary>
internal sealed class GamePresentation(Action releaseHooks) : IDisposable
{
    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private readonly Lock stateLock = new();
    private int calls;
    private int resizes;
    private bool presenting;
    private volatile bool validFrame;
    private bool stopped;

    /// <summary>Gets a value indicating whether the current frame still owns its original back buffer.</summary>
    internal bool ValidFrame => this.validFrame;

    /// <summary>Gets the guard held from before reading the game target through release of its last view.</summary>
    internal Lock TargetLock { get; } = new();

    /// <summary>Retains the trampoline even when the call must forward without drawing.</summary>
    /// <param name="resize">Whether this call can replace the game back buffer.</param>
    /// <returns>The scope to release after the native continuation.</returns>
    public Scope Enter(bool resize)
    {
        bool notify;
        using (this.stateLock.EnterScope())
        {
            if (this.stopped)
                return default;

            this.calls++;
            var owner = Environment.CurrentManagedThreadId == this.ownerThread;
            if (!resize)
            {
                var draw = owner && !this.presenting && this.resizes == 0;
                if (draw)
                    this.presenting = this.validFrame = true;

                return new(this, false, draw);
            }

            this.validFrame = false;
            notify = this.resizes++ == 0;
        }

        // Invalidate first. Wait only for outstanding buffer references, never for native Present.
        // Lock is reentrant if a call on the owner thread itself triggers resize.
        using var drained = this.TargetLock.EnterScope();
        return new(this, true, notify);
    }

    /// <summary>Called after disabling both hooks. Never block the framework waiting for a native call.</summary>
    public void Dispose()
    {
        using (this.stateLock.EnterScope())
        {
            if (this.stopped)
                return;

            this.stopped = true;
            this.validFrame = false;
            if (this.calls != 0)
                return;
        }

        releaseHooks();
    }

    private void Exit(bool resize, bool admitted)
    {
        using (this.stateLock.EnterScope())
        {
            if (resize)
                this.resizes--;
            else if (admitted)
                this.presenting = this.validFrame = false;

            if (--this.calls != 0 || !this.stopped)
                return;
        }

        releaseHooks();
    }

    /// <summary>Tracks the continuation separately from permission to use ImGui.</summary>
    internal readonly ref struct Scope(GamePresentation? owner, bool resize, bool admitted)
    {
        /// <summary>Gets a value indicating whether the trampoline is still retained.</summary>
        internal bool Tracked => owner != null;

        /// <summary>Gets a value indicating whether this call should draw or notify resize listeners.</summary>
        internal bool Admitted => admitted;

        /// <summary>Releases the continuation and any pending hook cleanup.</summary>
        public void Dispose() => owner?.Exit(resize, admitted);
    }
}
