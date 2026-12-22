using System.Threading;
using System.Threading.Tasks;

namespace Dalamud.Storage;

/// <summary>Tracks dispatched operations until both their plugin scope and shared storage can close.</summary>
internal sealed class PendingStorageOperations(string owner, PendingStorageOperations? storage = null)
{
    private readonly Lock pendingLock = new();
    private volatile TaskCompletionSource? drain;
    private int pending;

    /// <summary>Rejects requests after the owner has started closing.</summary>
    public void ThrowIfClosed()
    {
        if (this.drain != null)
            throw new ObjectDisposedException(owner);
    }

    /// <summary>Registers with both owners before dispatch. Neither lock covers I/O.</summary>
    public void Register()
    {
        lock (this.pendingLock)
        {
            this.ThrowIfClosed();
            storage?.Register();
            this.pending++;
        }
    }

    /// <summary>Releases one registration after publishing its result.</summary>
    public void Complete()
    {
        storage?.Complete();
        lock (this.pendingLock)
        {
            if (--this.pending == 0)
                this.drain?.SetResult();
        }
    }

    /// <summary>Closes admission and returns the same task to every disposer.</summary>
    /// <returns>A task that completes when all accepted operations finish.</returns>
    public Task CloseAsync()
    {
        lock (this.pendingLock)
        {
            if (this.drain == null)
            {
                this.drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (this.pending == 0)
                    this.drain.SetResult();
            }

            return this.drain.Task;
        }
    }
}
