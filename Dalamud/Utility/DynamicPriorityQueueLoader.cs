using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Dalamud.Logging.Internal;

namespace Dalamud.Utility;

/// <summary>Base class for loading resources in dynamic order.</summary>
internal class DynamicPriorityQueueLoader : IDisposable
{
    private static readonly ModuleLog Log = ModuleLog.Create<DynamicPriorityQueueLoader>();

    private readonly CancellationTokenSource disposeCancellationTokenSource = new();
    private readonly Task adderTask;
    private readonly Task[] workerTasks;
    private readonly TaskCompletionSource handoffsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Channel<WorkItem> newItemChannel;
    private readonly Channel<object?> workTokenChannel;
    private readonly Lock workItemPendingLock = new();

    private int outstandingHandoffs = 1; // Keep registration open until the last worker exits.
    private List<WorkItem> workItemPending = [];
    private bool disposing;

    /// <summary>Initializes a new instance of the <see cref="DynamicPriorityQueueLoader"/> class.</summary>
    /// <param name="concurrency">Maximum number of concurrent load tasks.</param>
    public DynamicPriorityQueueLoader(int concurrency)
    {
        this.newItemChannel = Channel.CreateUnbounded<WorkItem>(new() { SingleReader = true });
        this.workTokenChannel = Channel.CreateUnbounded<object?>(new() { SingleWriter = true });

        this.adderTask = Task.Run(this.LoopAddWorkItemAsync);
        this.workerTasks = new Task[concurrency];
        foreach (ref var task in this.workerTasks.AsSpan())
            task = Task.Run(this.LoopProcessWorkItemAsync);
    }

    /// <summary>Provider for priority metrics.</summary>
    internal interface IThrottleBasisProvider
    {
        /// <summary>Gets a value indicating whether the resource is requested in an opportunistic way.</summary>
        bool IsOpportunistic { get; }

        /// <summary>Gets the first requested tick count from <see cref="Environment.TickCount64"/>.</summary>
        long FirstRequestedTick { get; }

        /// <summary>Gets the latest requested tick count from <see cref="Environment.TickCount64"/>.</summary>
        long LatestRequestedTick { get; }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        using (this.workItemPendingLock.EnterScope())
        {
            if (this.disposing)
                return;

            this.newItemChannel.Writer.Complete();
            this.disposing = true;
        }

        try
        {
            this.disposeCancellationTokenSource.Cancel();
        }
        catch (AggregateException ex)
        {
            Log.Error(ex, "A loader cancellation callback failed");
        }

        // An accepted batch can still be in transit, even after the last worker has exited.
        this.adderTask.GetAwaiter().GetResult();
        this.workTokenChannel.Writer.Complete();
        List<WorkItem> pending;
        using (this.workItemPendingLock.EnterScope())
        {
            pending = this.workItemPending;
            this.workItemPending = [];
        }

        foreach (var work in pending)
            work.Cancel(this.disposeCancellationTokenSource.Token);

        Task.WaitAll(this.workerTasks);
        this.FinishHandoff();
        this.handoffsDrained.Task.GetAwaiter().GetResult();
        this.disposeCancellationTokenSource.Dispose();
    }

    /// <summary>Loads a resource according to some order.</summary>
    /// <typeparam name="T">The type of resource.</typeparam>
    /// <param name="basis">The throttle basis. <c>null</c> may be used to create a new instance of
    /// <see cref="IThrottleBasisProvider"/> that is not opportunistic with time values of now.</param>
    /// <param name="immediateLoadFunction">The immediate load function.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="disposables">Disposables to dispose when the task completes.</param>
    /// <returns>The task.</returns>
    /// <remarks>
    /// <paramref name="immediateLoadFunction"/> may throw immediately without returning anything, or the returned
    /// <see cref="Task{TResult}"/> may complete in failure.
    /// </remarks>
    public Task<T> LoadAsync<T>(
        IThrottleBasisProvider? basis,
        Func<CancellationToken, Task<T>> immediateLoadFunction,
        CancellationToken cancellationToken,
        params IDisposable?[] disposables) =>
        this.Enqueue(new WorkItem<T>(basis ?? new ReadOnlyThrottleBasisProvider(), immediateLoadFunction, null, cancellationToken, disposables));

    /// <summary>Allows a prepared load to give up its worker only after a bounded downstream queue accepts it.</summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="basis">The mutable load priority.</param>
    /// <param name="prepare">Receives the linked token and the task that signals final input release.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <param name="disposables">Inputs owned until the returned operation finishes.</param>
    /// <returns>The original load completion, including any transferred work.</returns>
    internal Task<T> LoadWithHandoffAsync<T>(
        IThrottleBasisProvider? basis, Func<CancellationToken, Task, LoadResult<T>> prepare,
        CancellationToken cancellationToken, params IDisposable?[] disposables) =>
        this.Enqueue(new WorkItem<T>(basis ?? new ReadOnlyThrottleBasisProvider(), null, prepare, cancellationToken, disposables));

    private void FinishHandoff()
    {
        if (Interlocked.Decrement(ref this.outstandingHandoffs) == 0)
            this.handoffsDrained.SetResult();
    }

    private Task<T> Enqueue<T>(WorkItem<T> work)
    {
        if (this.newItemChannel.Writer.TryWrite(work))
            return work.Completion;

        work.Reject();
        return Task.FromException<T>(new ObjectDisposedException(this.GetType().Name));
    }

    /// <summary>Continuously transfers work items added from <see cref="LoadAsync{T}"/> to
    /// <see cref="workItemPending"/>, until all items are transferred and <see cref="Dispose"/> is called.</summary>
    private async Task LoopAddWorkItemAsync()
    {
        const int batchAddSize = 64;
        var newWorks = new List<WorkItem>(batchAddSize);
        var reader = this.newItemChannel.Reader;
        while (await reader.WaitToReadAsync())
        {
            while (newWorks.Count < batchAddSize && reader.TryRead(out var newWork))
                newWorks.Add(newWork);

            using (this.workItemPendingLock.EnterScope())
                this.workItemPending.AddRange(newWorks);

            for (var i = newWorks.Count; i > 0; i--)
                this.workTokenChannel.Writer.TryWrite(null);

            newWorks.Clear();
        }
    }

    /// <summary>Claims pending items until shutdown takes ownership of the remaining queue.</summary>
    private async Task LoopProcessWorkItemAsync()
    {
        var reader = this.workTokenChannel.Reader;
        while (!this.disposeCancellationTokenSource.IsCancellationRequested && await reader.WaitToReadAsync())
        {
            if (!reader.TryRead(out _))
                continue;

            if (this.ExtractHighestPriorityWorkItem() is not { } work)
                continue;

            await work.Process(this);
        }
    }

    /// <summary>Extracts the work item with the highest priority from <see cref="workItemPending"/>,
    /// and removes cancelled items, if any.</summary>
    /// <remarks>The order of items of <see cref="workItemPending"/> is undefined after this function.</remarks>
    private WorkItem? ExtractHighestPriorityWorkItem()
    {
        List<WorkItem>? canceled = null;
        WorkItem? selected = null;
        using (this.workItemPendingLock.EnterScope())
        {
            if (this.disposing)
                return null;

            for (var startIndex = 0; startIndex < this.workItemPending.Count - 1;)
            {
                var span = CollectionsMarshal.AsSpan(this.workItemPending)[startIndex..];
                ref var lastRef = ref span[^1];
                foreach (ref var itemRef in span[..^1])
                {
                    // Cancellation callbacks for a shared token may still be releasing earlier inputs.
                    // Remove the whole canceled batch on this pass even if the tasks are still pending.
                    if (itemRef.CancellationToken.IsCancellationRequested)
                    {
                        if (!itemRef.IsCanceled)
                            (canceled ??= []).Add(itemRef);
                        itemRef = lastRef;
                        this.workItemPending.RemoveAt(this.workItemPending.Count - 1);
                        break;
                    }

                    if (itemRef.CompareTo(lastRef) < 0)
                        (itemRef, lastRef) = (lastRef, itemRef);
                    startIndex++;
                }
            }

            if (this.workItemPending.Count > 0)
            {
                selected = this.workItemPending[^1];
                this.workItemPending.RemoveAt(this.workItemPending.Count - 1);
            }
        }

        if (canceled is not null)
        {
            foreach (var work in canceled)
                work.Cancel(work.CancellationToken);
        }

        if (selected is null || !selected.CancellationToken.IsCancellationRequested)
            return selected;

        selected.Cancel(selected.CancellationToken);
        return null;
    }

    /// <summary>Only an accepted transfer lets the worker select another item before completion.</summary>
    /// <typeparam name="T">The resource type.</typeparam>
    internal readonly record struct LoadResult<T>(Task<T> Completion, bool Transferred);

    /// <summary>A read-only implementation of <see cref="IThrottleBasisProvider"/>.</summary>
    private class ReadOnlyThrottleBasisProvider : IThrottleBasisProvider
    {
        /// <inheritdoc/>
        public bool IsOpportunistic { get; init; } = false;

        /// <inheritdoc/>
        public long FirstRequestedTick { get; init; } = Environment.TickCount64;

        /// <inheritdoc/>
        public long LatestRequestedTick { get; init; } = Environment.TickCount64;
    }

    /// <summary>Represents a work item added from <see cref="LoadAsync{T}"/>.</summary>
    private abstract class WorkItem : IComparable<WorkItem>
    {
        private readonly IThrottleBasisProvider basis;
        private readonly IDisposable?[] disposables;

        protected WorkItem(
            IThrottleBasisProvider basis,
            CancellationToken cancellationToken,
            params IDisposable?[] disposables)
        {
            this.basis = basis;
            this.CancellationToken = cancellationToken;
            this.disposables = disposables;
        }

        public abstract bool IsCanceled { get; }

        public CancellationToken CancellationToken { get; }

        public int CompareTo(WorkItem other)
        {
            if (this.basis.IsOpportunistic != other.basis.IsOpportunistic)
                return this.basis.IsOpportunistic ? 1 : -1;
            if (this.basis.IsOpportunistic)
                return -this.basis.LatestRequestedTick.CompareTo(other.basis.LatestRequestedTick);
            return this.basis.FirstRequestedTick.CompareTo(other.basis.FirstRequestedTick);
        }

        public abstract void Cancel(CancellationToken token);

        public abstract Task Process(DynamicPriorityQueueLoader loader);

        protected void ReleaseInputs()
        {
            foreach (ref var d in this.disposables.AsSpan())
            {
                try
                {
                    Interlocked.Exchange(ref d, null)?.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to dispose a loader input");
                }
            }
        }
    }

    /// <summary>Typed version of <see cref="WorkItem"/>.</summary>
    private sealed class WorkItem<T> : WorkItem
    {
        private readonly TaskCompletionSource<T> taskCompletionSource;
        private readonly CancellationTokenRegistration cancellationRegistration;
        private Func<CancellationToken, Task<T>>? immediateLoadFunction;
        private Func<CancellationToken, Task, LoadResult<T>>? prepare;

        public WorkItem(
            IThrottleBasisProvider basis,
            Func<CancellationToken, Task<T>>? immediateLoadFunction,
            Func<CancellationToken, Task, LoadResult<T>>? prepare,
            CancellationToken cancellationToken,
            params IDisposable?[] disposables)
            : base(basis, cancellationToken, disposables)
        {
            this.taskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.immediateLoadFunction = immediateLoadFunction;
            this.prepare = prepare;

            // Every worker may be awaiting presentation. A queued caller can cancel independently.
            this.cancellationRegistration = cancellationToken.UnsafeRegister(
                static (state, token) => ((WorkItem<T>)state!).CompleteCancellation(token), this);
        }

        public Task<T> Completion => this.taskCompletionSource.Task;

        public override bool IsCanceled => this.Completion.IsCanceled;

        public void Reject()
        {
            this.cancellationRegistration.Dispose();
            this.ReleaseInputs();
        }

        public override void Cancel(CancellationToken token)
        {
            this.cancellationRegistration.Dispose();
            this.CompleteCancellation(token);
        }

        public override Task Process(DynamicPriorityQueueLoader loader)
        {
            this.cancellationRegistration.Dispose();
            if (this.IsCanceled)
                return Task.CompletedTask;

            CancellationTokenSource? linked = null;
            LoadResult<T> load;
            try
            {
                var token = loader.disposeCancellationTokenSource.Token;
                if (this.CancellationToken.CanBeCanceled)
                {
                    linked = CancellationTokenSource.CreateLinkedTokenSource(token, this.CancellationToken);
                    token = linked.Token;
                }

                token.ThrowIfCancellationRequested();
                load = this.prepare is { } prepare ? prepare(token, this.Completion) : new(this.immediateLoadFunction!(token), false);
            }
            catch (Exception error)
            {
                load = new(Task.FromException<T>(error), false);
            }

            if (!load.Transferred)
                return this.CompleteAsync(load.Completion, linked, null);

            // Register before completion can run synchronously or shutdown can finish joining workers.
            Interlocked.Increment(ref loader.outstandingHandoffs);
            _ = this.CompleteAsync(load.Completion, linked, loader);
            return Task.CompletedTask;
        }

        private async Task CompleteAsync(Task<T> completion, CancellationTokenSource? linked, DynamicPriorityQueueLoader? handoff)
        {
            try
            {
                T wrap;
                try
                {
                    wrap = await completion.ConfigureAwait(false);
                }
                finally
                {
                    linked?.Dispose();
                    this.ReleaseInputs();
                }

                if (!this.taskCompletionSource.TrySetResult(wrap) && wrap is IDisposable unclaimed)
                    unclaimed.Dispose();
            }
            catch (OperationCanceledException e)
            {
                this.taskCompletionSource.TrySetCanceled(e.CancellationToken);
            }
            catch (Exception e)
            {
                this.taskCompletionSource.TrySetException(e);
                _ = this.taskCompletionSource.Task.Exception;
            }
            finally
            {
                handoff?.FinishHandoff();
            }
        }

        private void CompleteCancellation(CancellationToken token)
        {
            // The channel may hold this shell until another worker is available.
            this.immediateLoadFunction = null;
            this.prepare = null;
            this.ReleaseInputs();
            this.taskCompletionSource.TrySetCanceled(token);
        }
    }
}
