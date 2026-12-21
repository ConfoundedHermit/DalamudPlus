using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Textures.Internal;
using Dalamud.Utility.Timing;

namespace Dalamud.Interface.Internal;

/// <summary>Submission and cancellation of presentation work.</summary>
internal partial class InterfaceManager
{
    private OptionalRenderQueue? optionalRenderQueue;

    /// <summary>Gets the bounded queue for independent texture work on the published backend.</summary>
    internal OptionalRenderQueue OptionalRenderQueue =>
        LazyInitializer.EnsureInitialized(ref this.optionalRenderQueue, static () => new());

    /// <summary>Gets the lifetime shared by render work and viewport requests still awaiting their first tick.</summary>
    internal CancellationToken RenderQueueShutdown => this.QueueLifetime.Token;

    private CancellationTokenSource QueueLifetime => LazyInitializer.EnsureInitialized(ref this.renderQueueShutdown);

    /// <summary>Rejects new work and releases pending waiters without waiting for a frame or any active callback.</summary>
    internal void CloseRenderQueues()
    {
        this.OptionalRenderQueue.Close();
        this.QueueLifetime.Cancel();
    }

    // Input suspension waits for the game thread, which may never deliver another frame.
    // Public callbacks retain their existing terminal dispatch behavior.
    private void OnRenderingTerminated() => this.OptionalRenderQueue.Close(TextureManager.GetRenderDeviceError(this.backend));

    private Task<T> EnqueueRenderWork<T>(
        ConcurrentQueue<Action> queue, Func<T> func, CancellationToken cancellationToken, DetailPhase enqueuePhase, DetailPhase executePhase)
    {
        var shutdown = this.RenderQueueShutdown;
        if (shutdown.IsCancellationRequested)
            return Task.FromCanceled<T>(shutdown);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);

        using var enqueue = FrameTimingDetail.Begin(enqueuePhase, DetailGroup.Queue);
        var work = new RenderWork<T>(func, executePhase, enqueue.Id, enqueue.CaptureId, shutdown, cancellationToken);
        if (!work.Task.IsCompleted)
            queue.Enqueue(work.Execute);
        enqueue.End();
        return work.Task;
    }

    // The callback owns the captured resources until it returns. Cancellation may settle the task
    // only if it claims the callback first, including when the consumer has already dequeued it.
    private sealed class RenderWork<T> : TaskCompletionSource<T>
    {
        private readonly DetailPhase phase;
        private readonly long request;
        private readonly long capture;
        private readonly CancellationTokenRegistration shutdown;
        private readonly CancellationTokenRegistration caller;
        private volatile bool registered;
        private Func<T>? function;

        public RenderWork(Func<T> function, DetailPhase phase, long request, long capture, CancellationToken shutdown, CancellationToken caller)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            this.function = function;
            this.phase = phase;
            this.request = request;
            this.capture = capture;
            this.shutdown = shutdown.UnsafeRegister(Cancel, this);
            this.caller = caller.UnsafeRegister(Cancel, this);
            this.registered = true;
            // Registration can invoke Cancel synchronously before both handles are available.
            if (Volatile.Read(ref this.function) is null)
                this.Unregister();
        }

        public void Execute()
        {
            if (Interlocked.Exchange(ref this.function, null) is not { } run)
                return;

            this.Unregister();
            try
            {
                this.shutdown.Token.ThrowIfCancellationRequested();
                this.caller.Token.ThrowIfCancellationRequested();
                using var call = FrameTimingDetail.Begin(this.phase, DetailGroup.Queue, link: this.request, linkCapture: this.capture);
                var result = run();
                call.End();
                this.SetResult(result);
            }
            catch (OperationCanceledException ex)
            {
                this.SetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                this.SetException(ex);
            }
        }

        private static void Cancel(object? state, CancellationToken token)
        {
            var work = (RenderWork<T>)state!;
            if (Interlocked.Exchange(ref work.function, null) is null)
                return;

            if (work.registered)
                work.Unregister();
            work.SetCanceled(token);
        }

        private void Unregister()
        {
            this.shutdown.Unregister();
            this.caller.Unregister();
        }
    }
}
