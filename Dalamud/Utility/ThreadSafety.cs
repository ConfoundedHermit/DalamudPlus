using System.Runtime.CompilerServices;
using System.Threading;

using Dalamud.Configuration.Internal;
using Dalamud.Utility.Timing;

namespace Dalamud.Utility;

/// <summary>
/// Helpers for working with thread safety.
/// </summary>
public static class ThreadSafety
{
    [ThreadStatic]
    private static bool threadStaticIsMainThread;

    // Only the first observed acquisition starts a physical hold. Recursive attempts have
    // their own records. Native Present splits the hold without nesting it in callback work.
    [ThreadStatic]
    private static DetailScope frameworkHold;

    [ThreadStatic]
    private static int observedFrameworkDepth;

    /// <summary>
    /// Gets a value indicating whether the current thread is the main thread.
    /// </summary>
    public static bool IsMainThread => threadStaticIsMainThread;

    /// <summary>
    /// Gets the lock that serializes native framework updates and main-thread draw-list rendering with presentation work.
    /// </summary>
    /// <remarks>
    /// <see cref="EnterNativePresentation"/> suspends ownership across the native kernel Present call.
    /// Presentation callbacks must acquire without waiting because they may hold the device lock needed by the owner.
    /// The managed framework tick runs before native-update acquisition. Draw-list rendering takes its own scope.
    /// </remarks>
    internal static Lock NativeFrameworkRenderSyncRoot { get; } = new();

    /// <summary>
    /// Throws an exception when the current thread is not the main thread.
    /// </summary>
    /// <param name="message">The message to be passed into the exception, if one is to be thrown.</param>
    /// <exception cref="InvalidOperationException">Thrown when the current thread is not the main thread.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AssertMainThread(string? message = null)
    {
        if (!threadStaticIsMainThread)
        {
            throw new InvalidOperationException(message ?? "Not on main thread!");
        }
    }

    /// <summary>
    /// Throws an exception when the current thread is the main thread.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the current thread is the main thread.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AssertNotMainThread()
    {
        if (threadStaticIsMainThread)
        {
            throw new InvalidOperationException("On main thread!");
        }
    }

    /// <summary><see cref="AssertMainThread"/>, but only on debug compilation mode.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void DebugAssertMainThread()
    {
#if DEBUG
        AssertMainThread();
#endif
    }

    /// <summary>Enters the framework guard, optionally declining contention without waiting.</summary>
    /// <param name="tryOnly">Whether presentation admission must skip a contended guard.</param>
    /// <returns>The original lock ownership, if acquired, and its optional observation.</returns>
    internal static FrameworkScope EnterFramework(bool tryOnly = false) => new(tryOnly);

    /// <summary>
    /// Releases the calling thread's native-update lock ownership until disposal.
    /// </summary>
    /// <param name="timing">The kernel Present probe used to measure reacquisition, if recording.</param>
    /// <returns>A scope that restores every released recursion level when disposed on the calling thread.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static NativePresentationScope EnterNativePresentation(FrameTimingProbe timing = default)
        => new(NativeFrameworkRenderSyncRoot, timing);

    /// <summary>
    /// Throws an exception when the current thread is not the main thread and DevMode is enabled.
    /// </summary>
    /// <param name="message">The message to be passed into the exception, if one is to be thrown.</param>
    /// <exception cref="InvalidOperationException">Thrown when the current thread is not the main thread.</exception>
    [Api16ToDo("Replace all calls with AssertMainThread")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void DevModeAssertMainThread(string? message = null)
    {
        if (!threadStaticIsMainThread && Service<DalamudConfiguration>.Get().DevMode == true)
        {
            throw new InvalidOperationException(message ?? "Not on main thread!");
        }
    }

    /// <summary>
    /// Marks a thread as the main thread.
    /// </summary>
    internal static void MarkMainThread()
    {
        threadStaticIsMainThread = true;
    }

    private static void EndFrameworkHold(int released)
    {
        frameworkHold.End(count: released);
        frameworkHold = default;
    }

    /// <summary>One managed framework guard acquisition on the calling thread.</summary>
    internal readonly ref struct FrameworkScope
    {
        private readonly bool observed;

        /// <summary>Initializes a new instance of the <see cref="FrameworkScope"/> struct.</summary>
        /// <param name="tryOnly">Whether to attempt acquisition without waiting.</param>
        internal FrameworkScope(bool tryOnly)
        {
            var gate = NativeFrameworkRenderSyncRoot;
            this.observed = FrameTimingDetail.Enabled(DetailGroup.Synchronization);
            if (!this.observed)
            {
                this.Acquired = Acquire(gate, tryOnly);
                return;
            }

            var depth = gate.IsHeldByCurrentThread ? observedFrameworkDepth == 0 ? -1 : observedFrameworkDepth + 1 : 1;
            using var wait = FrameTimingDetail.Begin(
                tryOnly ? DetailPhase.FrameworkTry : DetailPhase.FrameworkWait, DetailGroup.Synchronization, ordinal: depth);
            this.Acquired = Acquire(gate, tryOnly);
            wait.End(this.Acquired ? DetailResult.Completed : DetailResult.Contended);
            if (this.Acquired && ++observedFrameworkDepth == 1)
                frameworkHold = FrameTimingDetail.BeginDetached(DetailPhase.FrameworkHold, DetailGroup.Synchronization, ordinal: depth);

            static bool Acquire(Lock gate, bool tryOnly)
            {
                if (tryOnly)
                    return gate.TryEnter();

                gate.Enter();
                return true;
            }
        }

        /// <summary>Gets a value indicating whether the guard was acquired.</summary>
        internal bool Acquired { get; }

        /// <summary>Releases only the level acquired by this scope.</summary>
        public void Dispose()
        {
            if (!this.Acquired)
                return;

            NativeFrameworkRenderSyncRoot.Exit();
            if (this.observed && --observedFrameworkDepth == 0)
                EndFrameworkHold(1);
        }
    }

    /// <summary>
    /// Suspends the calling thread's recursive native-update lock ownership.
    /// </summary>
    /// <remarks>Dispose once, on the creating thread, before resuming the original native framework update.</remarks>
    internal readonly ref struct NativePresentationScope
    {
        private readonly Lock syncRoot;
        private readonly FrameTimingProbe timing;
        private readonly int recursionDepth;
        private readonly int observedDepth;

        /// <summary>Initializes a new instance of the <see cref="NativePresentationScope"/> struct.</summary>
        /// <param name="syncRoot">The native-update lock whose calling-thread ownership is suspended.</param>
        /// <param name="timing">The optional probe to which the reacquisition span belongs.</param>
        internal NativePresentationScope(Lock syncRoot, FrameTimingProbe timing)
        {
            this.syncRoot = syncRoot;
            this.timing = timing;

            var depth = 0;
            while (syncRoot.IsHeldByCurrentThread)
            {
                syncRoot.Exit();
                depth++;
            }

            this.recursionDepth = depth;
            this.observedDepth = observedFrameworkDepth;
            if (this.observedDepth != 0)
            {
                observedFrameworkDepth = 0;
                EndFrameworkHold(depth);
            }
        }

        /// <summary>Restores every released recursion level and measures reacquisition when timing is enabled.</summary>
        public void Dispose()
        {
            if (this.recursionDepth == 0)
                return;

            using var reacquisition = new FrameTimingSpanScope(this.timing.Begin(FrameTimingSpan.FrameworkReacquisition));
            using var wait = FrameTimingDetail.Begin(DetailPhase.FrameworkReacquire, DetailGroup.Synchronization, ordinal: this.recursionDepth);
            for (var depth = 0; depth < this.recursionDepth; depth++)
                this.syncRoot.Enter();

            wait.End();
            if (this.observedDepth != 0)
            {
                observedFrameworkDepth = this.observedDepth;
                frameworkHold = FrameTimingDetail.BeginDetached(
                    DetailPhase.FrameworkHold, DetailGroup.Synchronization, ordinal: this.recursionDepth);
            }

            reacquisition.End();
        }
    }
}
