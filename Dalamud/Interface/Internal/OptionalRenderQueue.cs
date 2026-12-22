using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

using Serilog;

namespace Dalamud.Interface.Internal;

/// <summary>Bounds independent texture jobs across preparation, presentation and cleanup.</summary>
internal sealed class OptionalRenderQueue
{
    private readonly Lock gate = new();
    private readonly LinkedList<IEntry> before = new();
    private readonly LinkedList<IEntry> after = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Limits limits;
    private int reserved;
    private long retainedBytes;
    private long order;
    private Exception? closed;

    /// <summary>Initializes a new instance of the <see cref="OptionalRenderQueue"/> class.</summary>
    /// <param name="limits">Shared capacity and separate allowances for each phase.</param>
    internal OptionalRenderQueue(Limits? limits = null) => this.limits = limits ?? new();

    /// <summary>The only points at which an independent job can run.</summary>
    internal enum Phase
    {
        /// <summary>Run before the overlay draw.</summary>
        Before,

        /// <summary>Run after the overlay draw.</summary>
        After,
    }

    /// <summary>Owns the resources of an admitted request through its final synchronous attempt.</summary>
    /// <typeparam name="T">The result transferred to the caller on success.</typeparam>
    internal interface IJob<T> : IDisposable
    {
        /// <summary>Runs one attempt under the render lock. Release all operation and device guards before returning.</summary>
        /// <param name="result">The completed result, if ready.</param>
        /// <returns>False to retry on a later presentation.</returns>
        bool TryExecute(out T result);
    }

    /// <summary>Exposes the work needed to schedule jobs of any result type.</summary>
    private interface IEntry
    {
        /// <summary>Gets the resources charged for this job.</summary>
        Cost Cost { get; }

        /// <summary>Gets the position assigned on the most recent enqueue.</summary>
        long Order { get; }

        /// <summary>Runs one attempt and requeues the job if it needs another presentation.</summary>
        void Execute();

        /// <summary>Releases the job and completes its task.</summary>
        /// <param name="error">The failure or cancellation that stopped the job, if any.</param>
        void Finish(Exception? error);
    }

    /// <summary>Gets the completion of all owned work after intake closes.</summary>
    internal Task Drained => this.drained.Task;

    /// <summary>Reserves capacity before invoking the synchronous factory. Never waits for space.</summary>
    /// <typeparam name="T">The request result.</typeparam>
    /// <param name="phase">The required presentation phase.</param>
    /// <param name="cost">Retained resources and maximum work for one attempt.</param>
    /// <param name="prepare">Transfers ownership on acceptance and rolls back any partial preparation on failure.</param>
    /// <param name="task">The sole completion after acceptance, including preparation failures.</param>
    /// <param name="cancellationToken">Cancels unclaimed work.</param>
    /// <param name="retainUntil">Optional owner completion when inputs outlive the presentation callback.</param>
    /// <returns>False if the caller retains ownership and must use its original path.</returns>
    internal bool TryEnqueue<T>(
        Phase phase, Cost cost, Func<IJob<T>> prepare, [NotNullWhen(true)] out Task<T>? task,
        CancellationToken cancellationToken = default, Task? retainUntil = null)
    {
        Entry<T> entry;
        task = null;
        lock (this.gate)
        {
            if (this.closed != null || cancellationToken.IsCancellationRequested || phase is not (Phase.Before or Phase.After) ||
                this.reserved >= this.limits.MaxJobs || cost.RetainedBytes < 0 ||
                cost.RetainedBytes > this.limits.MaxBytes - this.retainedBytes ||
                cost.Bytes < 0 || cost.Bytes > this.limits.BytesPerPhase ||
                cost.Operations <= 0 || cost.Operations > this.limits.OperationsPerPhase ||
                (cost.Poll && this.limits.PollsPerPhase <= 0) || this.limits.JobsPerPhase <= 0)
                return false;

            entry = new(this, phase, cost, cancellationToken, retainUntil);
            this.retainedBytes = checked(this.retainedBytes + cost.RetainedBytes);
            this.reserved++;
        }

        task = entry.Task;
        entry.Prepare(prepare);
        return true;
    }

    /// <summary>Freezes eligibility before the public queue runs, without detaching work across a possible resize.</summary>
    /// <param name="phase">The admitted phase.</param>
    /// <returns>The allowance for this invocation only.</returns>
    internal Batch BeginPhase(Phase phase)
    {
        if (Volatile.Read(ref this.reserved) == 0)
            return default;

        lock (this.gate)
        {
            return this.Pending(phase).Last is { } tail
                       ? new(this, phase, tail.Value.Order)
                       : default;
        }
    }

    /// <summary>Stops intake and settles pending work. Active owners finish and return their own capacity.</summary>
    /// <param name="failure">The terminal device error, or null for shutdown.</param>
    internal void Close(Exception? failure = null)
    {
        lock (this.gate)
        {
            if (this.closed != null)
                return;

            this.closed = failure ?? new OperationCanceledException(new CancellationToken(true));
            if (this.reserved == 0)
                this.drained.SetResult();
            if (this.before.Count == 0 && this.after.Count == 0)
                return;
        }

        // Removal can be reported from inside a device or snapshot guard. Never run cleanup there.
        if (failure != null)
            ThreadPool.UnsafeQueueUserWorkItem(static queue => queue.SettlePending(), this, preferLocal: false);
        else
            this.SettlePending();
    }

    private LinkedList<IEntry> Pending(Phase phase) => phase == Phase.Before ? this.before : this.after;

    private void SettlePending()
    {
        while (true)
        {
            IEntry entry;
            lock (this.gate)
            {
                if ((this.before.First ?? this.after.First) is not { } node)
                    return;

                node.List!.Remove(node);
                entry = node.Value;
            }

            entry.Finish(this.closed);
        }
    }

    /// <summary>Bytes held until disposal and the worst-case cost of each attempt, including busy polls.</summary>
    internal readonly record struct Cost(long RetainedBytes, long Bytes, int Operations = 1, bool Poll = false);

    /// <summary>One FIFO phase. An older job that no longer fits gets the first allowance next time.</summary>
    internal ref struct Batch(OptionalRenderQueue queue, Phase phase, long lastOrder)
    {
        private int jobs = queue.limits.JobsPerPhase;
        private long bytes = queue.limits.BytesPerPhase;
        private int operations = queue.limits.OperationsPerPhase;
        private int polls = queue.limits.PollsPerPhase;

        /// <summary>Gets a value indicating whether another attempt is within the traversal limit.</summary>
        internal readonly bool HasBudget => this.jobs > 0 && this.operations > 0;

        /// <summary>Claims one job. The caller revalidates the target and generation before each call.</summary>
        /// <returns>Whether a job ran.</returns>
        internal bool TryRunNext()
        {
            if (!this.HasBudget)
                return false;

            IEntry entry;
            lock (queue.gate)
            {
                var pending = queue.Pending(phase);
                if (queue.closed != null || pending.First?.Value is not { } first || first.Order > lastOrder)
                    return false;

                var cost = first.Cost;
                if (cost.Bytes > this.bytes || cost.Operations > this.operations || (cost.Poll && this.polls == 0))
                    return false;

                this.jobs--;
                this.bytes -= cost.Bytes;
                this.operations -= cost.Operations;
                if (cost.Poll)
                    this.polls--;
                pending.RemoveFirst();
                entry = first;
            }

            entry.Execute();
            return true;
        }
    }

    /// <summary>Shared reservations and the work allowed before and after a draw.</summary>
    internal sealed record Limits(
        int MaxJobs = 8, long MaxBytes = 128L << 20, int JobsPerPhase = 4,
        long BytesPerPhase = 64L << 20, int OperationsPerPhase = 4, int PollsPerPhase = 2);

    // List membership under the gate is the single claim shared by cancellation, shutdown and execution.
    // Unlink on cancellation so even a long pause cannot accumulate shells for the next presentation.
    private sealed class Entry<T> : TaskCompletionSource<T>, IEntry
    {
        private readonly OptionalRenderQueue owner;
        private readonly Phase phase;
        private readonly LinkedListNode<IEntry> node;
        private readonly CancellationToken token;
        private readonly Task? retainUntil;
        private CancellationTokenRegistration registration;
        private IJob<T>? job;

        public Entry(OptionalRenderQueue owner, Phase phase, Cost cost, CancellationToken token, Task? retainUntil)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            this.owner = owner;
            this.phase = phase;
            this.Cost = cost;
            this.token = token;
            this.retainUntil = retainUntil;
            this.node = new(this);
        }

        public Cost Cost { get; }

        public long Order { get; private set; }

        public void Prepare(Func<IJob<T>> prepare)
        {
            try
            {
                this.job = prepare();
                this.registration = this.token.UnsafeRegister(static state => ((Entry<T>)state!).Cancel(), this);
            }
            catch (Exception error)
            {
                this.Finish(error);
                return;
            }

            this.Publish();
        }

        public void Execute()
        {
            T result;
            bool ready;
            try
            {
                // The token may already be signaled while another registration delays our callback.
                this.token.ThrowIfCancellationRequested();
                ready = this.job!.TryExecute(out result);
            }
            catch (Exception error)
            {
                this.Finish(error);
                return;
            }

            if (ready)
                this.Finish(null, result);
            else
                this.Publish();
        }

        public void Finish(Exception? error) => this.Finish(error, default!);

        private void Finish(Exception? error, T result)
        {
            this.registration.Unregister();
            try
            {
                this.job?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to release an optional rendering job");
            }

            lock (this.owner.gate)
            {
                if (error is OperationCanceledException cancellation)
                    this.SetCanceled(cancellation.CancellationToken);
                else if (error != null)
                    this.SetException(error);
                else
                    this.SetResult(result);

                if (this.retainUntil is { IsCompleted: false } completion)
                    _ = this.ReleaseAfterAsync(completion);
                else
                    this.ReleaseCapacity();
            }
        }

        private async Task ReleaseAfterAsync(Task completion)
        {
            // The loader publishes its own failure. Only the lifetime matters for this reservation.
            await completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (this.owner.gate)
                this.ReleaseCapacity();
        }

        private void ReleaseCapacity()
        {
            this.owner.retainedBytes -= this.Cost.RetainedBytes;
            this.owner.reserved--;
            if (this.owner.closed != null && this.owner.reserved == 0)
                this.owner.drained.SetResult();
        }

        private void Publish()
        {
            // Cancellation during registration or execution found no linked node. Recheck before handing it back.
            Exception? failure;
            lock (this.owner.gate)
            {
                failure = this.owner.closed;
                if (failure == null && !this.token.IsCancellationRequested)
                {
                    this.Order = ++this.owner.order;
                    this.owner.Pending(this.phase).AddLast(this.node);
                    return;
                }
            }

            this.Finish(failure ?? new OperationCanceledException(this.token));
        }

        private void Cancel()
        {
            lock (this.owner.gate)
            {
                // Once closed, settlement owns every pending node, even before its worker gets to run.
                if (this.owner.closed != null || this.node.List is not { } pending)
                    return;

                pending.Remove(this.node);
            }

            this.Finish(new OperationCanceledException(this.token));
        }
    }
}
