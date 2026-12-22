using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Lumina.Data.Files;
using Lumina.Data.Parsing.Tex.Buffers;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class TexturePresentationDispatchTests
{
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task SynchronousTexCreationDuringDrawDoesNotWaitForPresentationBoundLoaderWork()
    {
        using var fixture = new DispatchFixture();
        using var device = new ResourceCreationFixture(fixture.Textures);
        using var conversionCancellation = new CancellationTokenSource();
        using var loader = new DynamicPriorityQueueLoader(1);
        typeof(TextureManager).GetField("dynamicPriorityTextureLoader", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(fixture.Textures, loader);
        var conversionCalls = 0;
        // Occupy the only loader worker with work that cannot finish until presentation drains the queue.
        var conversion = loader.LoadAsync(
            null,
            async _ =>
            {
                await fixture.Run(() => { Interlocked.Increment(ref conversionCalls); }).WaitAsync(conversionCancellation.Token);
                return 42;
            },
            CancellationToken.None);
        var file = new TexFile
        {
            Header = new()
            {
                Type = TexFile.Attribute.TextureType2D,
                Format = TexFile.TextureFormat.B8G8R8A8,
                Width = 1,
                Height = 1,
                Depth = 1,
                MipCount = 1,
            },
            TextureBuffer = new B8G8R8A8TextureBuffer(TexFile.Attribute.TextureType2D, 1, 1, 1, [4], [0, 0, 255, 255]),
        };
        ExceptionDispatchInfo? drawFailure = null;
        var draw = new Thread(() =>
        {
            try
            {
                ThreadSafety.MarkMainThread();
                // Model Draw during Step, while the game thread owns framework admission.
                using (ThreadSafety.NativeFrameworkRenderSyncRoot.EnterScope())
                {
                    var texture = fixture.Textures.CreateFromTexFile(file);
                    try
                    {
                        Assert.Equal(1, texture.Width);
                        Assert.Equal(1, texture.Height);
                        Assert.False(texture.Handle.IsNull);
                    }
                    finally
                    {
                        ((IDeferredDisposable)texture).RealDispose();
                        GC.SuppressFinalize(texture);
                    }
                }
            }
            catch (Exception exception)
            {
                drawFailure = ExceptionDispatchInfo.Capture(exception);
            }
        }) { IsBackground = true };
        var drawStarted = false;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => fixture.BeforeRender.Count == 1, WorkerTimeout));
            draw.Start();
            drawStarted = true;
            Assert.True(draw.Join(WorkerTimeout), "Synchronous TEX creation waited for a loader worker awaiting presentation.");
            drawFailure?.Throw();
            Assert.False(conversion.IsCompleted);
            Assert.Equal(0, conversionCalls);
            Assert.Single(fixture.BeforeRender);
        }
        finally
        {
            // Drain directly so a blocked Draw caller can finish while holding framework admission.
            using (fixture.RenderLock.EnterScope())
                fixture.DrainBeforeRender();
            conversionCancellation.CancelAfter(WorkerTimeout);
            if (drawStarted)
                Assert.True(draw.Join(WorkerTimeout), "The Draw caller did not finish after recovery.");
            try
            {
                await conversion.WaitAsync(WorkerTimeout, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // Cancellation releases the loader worker if setup fails before its callback is queued.
            }
        }

        Assert.Equal(42, await conversion);
        Assert.Equal(1, conversionCalls);
        Assert.Empty(fixture.BeforeRender);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonOwnerQueuesBothOverloadsUntilPresentationOwnerDrains(bool presentationActive)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new DispatchFixture();
        using var ownerReady = new ManualResetEventSlim();
        using var drainRequested = new ManualResetEventSlim();
        Exception? ownerFailure = null;
        var ownerThreadId = 0;
        var owner = new Thread(() =>
        {
            try
            {
                ownerThreadId = Environment.CurrentManagedThreadId;
                if (presentationActive)
                {
                    fixture.Present(() =>
                    {
                        ownerReady.Set();
                        Assert.True(drainRequested.Wait(WorkerTimeout));
                        fixture.DrainBeforeRender();
                    });
                }
                else
                {
                    ownerReady.Set();
                    Assert.True(drainRequested.Wait(WorkerTimeout));
                    fixture.Present(fixture.DrainBeforeRender);
                }
            }
            catch (Exception exception)
            {
                ownerFailure = exception;
            }
        }) { IsBackground = true };

        var actionCalls = 0;
        var functionCalls = 0;
        var actionThreadId = 0;
        var functionThreadId = 0;
        Task? actionTask = null;
        Task<int>? functionTask = null;
        owner.Start();
        try
        {
            Assert.True(ownerReady.Wait(WorkerTimeout, token));
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            Assert.False(fixture.RenderLock.IsHeldByCurrentThread);
            actionTask = fixture.Run(() =>
            {
                actionCalls++;
                actionThreadId = Environment.CurrentManagedThreadId;
            }, CancellationToken.None);
            functionTask = fixture.Run(() =>
            {
                functionCalls++;
                functionThreadId = Environment.CurrentManagedThreadId;
                return 42;
            });

            Assert.False(
                actionTask.IsCompleted || functionTask.IsCompleted,
                $"Nonowner dispatch completed before owner drain: Action={actionTask.IsCompleted}, Func={functionTask.IsCompleted}.");
            Assert.Equal(0, actionCalls);
            Assert.Equal(0, functionCalls);
            Assert.Equal(2, fixture.BeforeRender.Count);
        }
        finally
        {
            drainRequested.Set();
            Assert.True(owner.Join(WorkerTimeout), "The presentation owner did not finish.");
        }

        Assert.Null(ownerFailure);
        await actionTask!.WaitAsync(WorkerTimeout, token);
        Assert.Equal(42, await functionTask!.WaitAsync(WorkerTimeout, token));
        Assert.Equal(1, actionCalls);
        Assert.Equal(1, functionCalls);
        Assert.Equal(ownerThreadId, actionThreadId);
        Assert.Equal(ownerThreadId, functionThreadId);
        Assert.Empty(fixture.BeforeRender);
        fixture.Present(fixture.DrainBeforeRender);
        Assert.Equal(1, actionCalls);
        Assert.Equal(1, functionCalls);
    }

    [Fact]
    public void WorkerOwnerRunsInlineAcrossNestedPresentationAndQueuesAfterRelease()
    {
        using var fixture = new DispatchFixture();
        RunOnWorker(() =>
        {
            Assert.False(ThreadSafety.IsMainThread);
            var calls = 0;
            fixture.Present(() =>
            {
                Assert.True(fixture.Run(() => { calls++; }).IsCompletedSuccessfully);
                fixture.Present(() =>
                {
                    var nested = fixture.Run(() => 17);
                    Assert.True(nested.IsCompletedSuccessfully);
                    Assert.Equal(17, nested.GetAwaiter().GetResult());
                });
                Assert.True(fixture.RenderLock.IsHeldByCurrentThread);
                Assert.True(fixture.Run(() => { calls++; }).IsCompletedSuccessfully);
                Assert.Empty(fixture.BeforeRender);
            });

            Assert.Equal(2, calls);
            Assert.False(fixture.RenderLock.IsHeldByCurrentThread);
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            var queued = fixture.Run(() => { calls++; });
            Assert.False(queued.IsCompleted);
            Assert.Equal(2, calls);
            fixture.Present(fixture.DrainBeforeRender);
            queued.WaitAsync(WorkerTimeout).GetAwaiter().GetResult();
            Assert.True(queued.IsCompletedSuccessfully);
            Assert.Equal(3, calls);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FrameworkOwnershipAloneDoesNotAuthorizeInlineTextureWork(bool mainThread)
    {
        using var fixture = new DispatchFixture();
        RunOnWorker(() =>
        {
            // Step builds plugin UI on the main thread with framework admission only.
            if (mainThread)
                ThreadSafety.MarkMainThread();

            Task actionTask;
            Task<int> functionTask;
            using (ThreadSafety.EnterFramework())
            {
                Assert.False(fixture.RenderLock.IsHeldByCurrentThread);
                actionTask = fixture.Run(() => Assert.True(fixture.RenderLock.IsHeldByCurrentThread));
                functionTask = fixture.Run(() => fixture.RenderLock.IsHeldByCurrentThread ? 23 : 0);
                Assert.False(actionTask.IsCompleted);
                Assert.False(functionTask.IsCompleted);
                Assert.Equal(2, fixture.BeforeRender.Count);
            }

            fixture.Present(fixture.DrainBeforeRender);
            actionTask.WaitAsync(WorkerTimeout).GetAwaiter().GetResult();
            Assert.True(actionTask.IsCompletedSuccessfully);
            Assert.Equal(23, functionTask.WaitAsync(WorkerTimeout).GetAwaiter().GetResult());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothOverloadsPropagateFailuresAndAllowFollowingWork(bool inline)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new DispatchFixture();
        RunOnWorker(() =>
        {
            var actionFailure = new DispatchException();
            var functionFailure = new DispatchException();
            Task? actionTask = null;
            Task<int>? functionTask = null;
            Task<int>? followingTask = null;
            void Dispatch()
            {
                actionTask = fixture.Run((Action)(() => throw actionFailure));
                functionTask = fixture.Run((Func<int>)(() => throw functionFailure));
                followingTask = fixture.Run(() => 31);
            }

            if (inline)
                fixture.Present(Dispatch);
            else
                Dispatch();

            if (!inline)
            {
                Assert.False(actionTask!.IsCompleted);
                Assert.False(functionTask!.IsCompleted);
                fixture.Present(fixture.DrainBeforeRender);
            }

            Assert.Same(actionFailure, Assert.Throws<DispatchException>(() => actionTask!.WaitAsync(WorkerTimeout, token).GetAwaiter().GetResult()));
            Assert.Same(functionFailure, Assert.Throws<DispatchException>(() => functionTask!.WaitAsync(WorkerTimeout, token).GetAwaiter().GetResult()));
            Assert.True(actionTask!.IsFaulted);
            Assert.True(functionTask!.IsFaulted);
            Assert.Equal(31, followingTask!.WaitAsync(WorkerTimeout).GetAwaiter().GetResult());
            Assert.Empty(fixture.BeforeRender);
            Assert.False(fixture.RenderLock.IsHeldByCurrentThread);
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        });
    }

    [Fact]
    public async Task HandoffKeepsCapacityUntilTheLoaderReleasesItsInput()
    {
        var token = TestContext.Current.CancellationToken;
        var queue = new OptionalRenderQueue(new(MaxJobs: 2, MaxBytes: 8));
        const OptionalRenderQueue.Phase phase = OptionalRenderQueue.Phase.Before;
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(queue.TryEnqueue<int>(
            phase, new(8, 4), () => new TestJob(() => 1), out var task, token, retainUntil: released.Task));
        Assert.True(queue.BeginPhase(phase).TryRunNext());
        Assert.Equal(1, await task);
        Assert.False(queue.TryEnqueue<int>(phase, new(1, 1), () => throw new DispatchException(), out _, token));
        queue.Close();
        Assert.False(queue.Drained.IsCompleted);
        released.SetCanceled(CancellationToken.None);
        await queue.Drained.WaitAsync(WorkerTimeout, token);
    }

    [Fact]
    public async Task OptionalAdmissionChargesPreparationAndExecutionAcrossBothPhases()
    {
        var token = TestContext.Current.CancellationToken;
        var queue = new OptionalRenderQueue(new(MaxJobs: 2, MaxBytes: long.MaxValue, BytesPerPhase: 8, OperationsPerPhase: 2));
        const OptionalRenderQueue.Phase before = OptionalRenderQueue.Phase.Before;
        const OptionalRenderQueue.Phase after = OptionalRenderQueue.Phase.After;
        var prepared = 0;
        var released = 0;
        Reject(new(-1, 1));
        Reject(new(1, 9));
        Reject(new(1, 1, 3));
        Assert.True(queue.TryEnqueue<int>(before, new(long.MaxValue - 1, 1), () =>
        {
            Reject(new(2, 1));
            return new TestJob(() =>
            {
                Reject(new(1, 1));
                return 42;
            }, () => released++);
        }, out var first, token));
        Reject(new(2, 1));
        Assert.True(queue.TryEnqueue<int>(after, new(1, 1), Prepare, out var second, token));
        Reject(new(0, 1));
        Assert.Equal(0, released);
        Assert.True(queue.BeginPhase(before).TryRunNext());
        Assert.Equal(42, await first);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, released);
        Assert.True(queue.TryEnqueue<int>(after, new(long.MaxValue - 1, 1), Prepare, out var third, token));
        queue.Close();
        Assert.True(second.IsCanceled && third.IsCanceled);
        Assert.Equal(3, released);
        Assert.Equal(2, prepared);
        Assert.True(queue.Drained.IsCompletedSuccessfully);
        Reject(new(1, 1));

        TestJob Prepare()
        {
            prepared++;
            return new(() => throw new DispatchException(), () => released++);
        }

        void Reject(OptionalRenderQueue.Cost cost)
        {
            var previous = prepared;
            Assert.False(queue.TryEnqueue<int>(after, cost, Prepare, out var rejected, token));
            Assert.Null(rejected);
            Assert.Equal(previous, prepared);
        }
    }

    [Theory]
    [InlineData(1, 10, 10, 10)]
    [InlineData(4, 10, 10, 1)]
    [InlineData(4, 10, 3, 10)]
    [InlineData(4, 5, 10, 10)]
    public void OptionalBudgetsProtectOlderWorkFromContinuousArrivals(int jobs, int bytes, int operations, int polls)
    {
        var queue = new OptionalRenderQueue(new(JobsPerPhase: jobs, BytesPerPhase: bytes, OperationsPerPhase: operations, PollsPerPhase: polls));
        var attempts = new List<int>();
        var busy = Submit(1, 2);
        var older = Submit(2, 4);
        Drain();
        Assert.Equal([1], attempts);
        Assert.False(busy.IsCompleted || older.IsCompleted);
        Drain();
        Assert.Equal([1, 2], attempts);
        Assert.True(older.IsCompletedSuccessfully);
        queue.Close();
        Assert.True(busy.IsCanceled);
        Assert.True(queue.Drained.IsCompletedSuccessfully);

        Task<int> Submit(int id, int size)
        {
            Assert.True(queue.TryEnqueue<int>(
                OptionalRenderQueue.Phase.Before, new(4, size, 2, Poll: true), () => new TestJob(() =>
                {
                    attempts.Add(id);
                    _ = Submit(id + 2, 2);
                    return id == 1 ? null : id;
                }), out var task));
            return task;
        }

        void Drain()
        {
            var batch = queue.BeginPhase(OptionalRenderQueue.Phase.Before);
            while (batch.TryRunNext())
                Assert.True(attempts.Count <= 2);
        }
    }

    [Fact]
    public void OptionalCancellationUnlinksPendingJobsAndCoversRegistrationAndRetry()
    {
        var queue = new OptionalRenderQueue(new(MaxJobs: 1, JobsPerPhase: 1));
        const OptionalRenderQueue.Phase phase = OptionalRenderQueue.Phase.Before;
        var releases = 0;
        for (var i = 0; i < 256; i++)
        {
            using var caller = new CancellationTokenSource();
            Assert.True(queue.TryEnqueue<int>(phase, new(1, 1), () =>
            {
                if (i == 0)
                    caller.Cancel();
                return new TestJob(() => throw new DispatchException(), () => releases++);
            }, out var pending, caller.Token));
            caller.Cancel();
            Assert.True(pending.IsCanceled);
        }

        using var retry = new CancellationTokenSource();
        Assert.True(queue.TryEnqueue<int>(phase, new(1, 1), () => new TestJob(() =>
        {
            retry.Cancel();
            Assert.Equal(256, releases);
            return null;
        }, () => releases++), out var busy, retry.Token));
        Assert.True(queue.BeginPhase(phase).TryRunNext());
        Assert.True(busy.IsCanceled);
        Assert.Equal(257, releases);
        Assert.False(queue.BeginPhase(phase).TryRunNext());
    }

    [Fact]
    public void OptionalCancellationBeforeClaimStillCountsAgainstTheTraversalLimit()
    {
        var queue = new OptionalRenderQueue(new(JobsPerPhase: 1));
        const OptionalRenderQueue.Phase phase = OptionalRenderQueue.Phase.Before;
        using var caller = new CancellationTokenSource();
        Assert.True(queue.TryEnqueue<int>(
            phase, new(1, 1), () => new TestJob(() => throw new DispatchException()), out var canceled, caller.Token));
        Assert.True(queue.TryEnqueue<int>(phase, new(1, 1), () => new TestJob(() => 1), out var next, TestContext.Current.CancellationToken));
        // The newer registration runs first, before the queue gets a chance to unlink the canceled job.
        using var registration = caller.Token.Register(() =>
        {
            var batch = queue.BeginPhase(phase);
            Assert.True(batch.TryRunNext());
            Assert.False(batch.TryRunNext());
        });
        caller.Cancel();
        Assert.True(canceled.IsCanceled);
        Assert.False(next.IsCompleted);
        Assert.True(queue.BeginPhase(phase).TryRunNext());
        Assert.True(next.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task OptionalTerminalFailureKeepsPendingCleanupOnTheWorkerWhenCancellationFollows()
    {
        var queue = new OptionalRenderQueue();
        const OptionalRenderQueue.Phase phase = OptionalRenderQueue.Phase.Before;
        using var caller = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var releases = 0;
        var failure = new InvalidOperationException();
        Assert.True(queue.TryEnqueue<int>(phase, new(1, 1), () => new TestJob(() => 1, () =>
        {
            started.Set();
            resume.Wait(WorkerTimeout);
        }), out var first, CancellationToken.None));
        Assert.True(queue.TryEnqueue<int>(
            phase, new(1, 1), () => new TestJob(() => 2, () => releases++), out var second, caller.Token));
        queue.Close(failure);
        try
        {
            Assert.True(started.Wait(WorkerTimeout, TestContext.Current.CancellationToken));
            caller.Cancel();
            Assert.False(second.IsCompleted);
            Assert.Equal(0, releases);
        }
        finally
        {
            resume.Set();
            await queue.Drained.WaitAsync(WorkerTimeout, CancellationToken.None);
        }

        Assert.Same(failure, first.Exception!.InnerException);
        Assert.Same(failure, second.Exception!.InnerException);
        Assert.Equal(1, releases);
    }

    [Fact]
    public void OptionalShutdownWaitsForPreparationAndCleanupWithoutPublishingTheJob()
    {
        var queue = new OptionalRenderQueue();
        var releases = 0;
        Assert.True(queue.TryEnqueue<int>(OptionalRenderQueue.Phase.Before, new(1, 1), () =>
        {
            queue.Close();
            Assert.False(queue.Drained.IsCompleted);
            return new TestJob(() => throw new DispatchException(), () =>
            {
                if (!queue.Drained.IsCompleted)
                    releases++;
            });
        }, out var job, CancellationToken.None));
        Assert.True(job.IsCanceled);
        Assert.Equal(1, releases);
        Assert.True(queue.Drained.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task OptionalFailuresReleaseCapacityAndPreserveTheOriginalError()
    {
        var token = TestContext.Current.CancellationToken;
        var queue = new OptionalRenderQueue(new(MaxJobs: 1));
        const OptionalRenderQueue.Phase phase = OptionalRenderQueue.Phase.Before;
        var error = new DispatchException();
        Assert.True(queue.TryEnqueue<int>(phase, new(1, 1), () => throw error, out var preparation, token));
        Assert.Same(error, preparation.Exception!.InnerException);
        Assert.True(queue.TryEnqueue<int>(
            phase, new(1, 1), () => new TestJob(() => throw error, () => throw new InvalidOperationException()), out var execution, token));
        Assert.True(queue.BeginPhase(phase).TryRunNext());
        Assert.Same(error, execution.Exception!.InnerException);
        Assert.True(queue.TryEnqueue<int>(phase, new(1, 1), () => new TestJob(() => 3), out var success, token));
        Assert.True(queue.BeginPhase(phase).TryRunNext());
        Assert.Equal(3, await success);
    }

    private sealed class TestJob(Func<int?> execute, Action? release = null) : OptionalRenderQueue.IJob<int>
    {
        public bool TryExecute(out int result)
        {
            var value = execute();
            result = value.GetValueOrDefault();
            return value.HasValue;
        }

        public void Dispose() => release?.Invoke();
    }

    private static void RunOnWorker(Action action)
    {
        Exception? workerFailure = null;
        var worker = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                workerFailure = exception;
            }
        }) { IsBackground = true };
        worker.Start();
        Assert.True(worker.Join(WorkerTimeout), "The texture worker did not finish.");
        Assert.Null(workerFailure);
    }

    private sealed class DispatchFixture : IDisposable
    {
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

        private readonly PresentationTestFixture presentation = new(initialized: true);
        private readonly Func<Action, CancellationToken, Task> runAction;
        private readonly Func<Func<int>, CancellationToken, Task<int>> runFunction;

        public DispatchFixture()
        {
            var textures = this.Textures = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
            GC.SuppressFinalize(textures);
            typeof(TextureManager).GetField("disposeCts", PrivateInstance)!.SetValue(textures, new CancellationTokenSource());
            typeof(TextureManager).GetField("interfaceManager", PrivateInstance)!.SetValue(textures, this.presentation.Manager);
            var dispatchers = typeof(TextureManager).GetMethods(PrivateInstance).Where(method => method.Name == "RunDuringPresent").ToArray();
            this.runAction = dispatchers.Single(method => !method.IsGenericMethod)
                .CreateDelegate<Func<Action, CancellationToken, Task>>(textures);
            this.runFunction = dispatchers.Single(method => method.IsGenericMethod).MakeGenericMethod(typeof(int))
                .CreateDelegate<Func<Func<int>, CancellationToken, Task<int>>>(textures);
        }

        public Lock RenderLock => this.presentation.RenderLock;

        public TextureManager Textures { get; }

        public ConcurrentQueue<Action> BeforeRender => this.presentation.BeforeRender;

        public void DrainBeforeRender() => PresentationTestFixture.Drain(this.BeforeRender);

        public void Dispose() => this.presentation.Dispose();

        public Task Run(Action action, CancellationToken cancellationToken = default) => this.runAction(action, cancellationToken);

        public Task<int> Run(Func<int> function) => this.runFunction(function, default);

        public void Present(Action action)
        {
            // Retain framework ownership so presentation admission succeeds deterministically.
            Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.TryEnter(WorkerTimeout));
            var previous = this.presentation.Atlas.OnReadiness;
            try
            {
                var callbackFinished = false;
                // Atlas readiness runs inside the admitted render transaction even on reentry.
                this.presentation.Atlas.OnReadiness = () =>
                {
                    action();
                    callbackFinished = true;
                };

                Assert.Equal(FrameTimingOutcome.MissingSnapshot, this.presentation.Present());
                Assert.True(callbackFinished);
            }
            finally
            {
                this.presentation.Atlas.OnReadiness = previous;
                ThreadSafety.NativeFrameworkRenderSyncRoot.Exit();
            }
        }
    }

    /// <summary>Supplies a WARP device for TEX creation without initializing game services.</summary>
    private sealed class ResourceCreationFixture : IDisposable
    {
        private readonly CancellationTokenSource disposeCts = new();
        private readonly nint device;

        public ResourceCreationFixture(TextureManager textures)
        {
            const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, 5, 0, 0, 0, 0, 7, out this.device, out _, out var context));
            Marshal.Release(context);
            typeof(TextureManager).GetField("disposeCts", privateInstance)!.SetValue(textures, this.disposeCts);
            typeof(TextureManager).GetField("dalamudConfiguration", privateInstance)!
                .SetValue(textures, new DalamudConfiguration { UseTexturePluginTracking = false });

            // Write the native pointer inside ComPtr without changing COM reference ownership.
            var writer = new DynamicMethod("SetTexCreationDevice", typeof(void), [typeof(TextureManager), typeof(nint)], typeof(ResourceCreationFixture), true);
            var il = writer.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, typeof(TextureManager).GetField("device", privateInstance)!);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stind_I);
            il.Emit(OpCodes.Ret);
            writer.CreateDelegate<Action<TextureManager, nint>>()(textures, this.device);
        }

        public void Dispose()
        {
            Marshal.Release(this.device);
            this.disposeCts.Dispose();
        }

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags, nint featureLevels, uint featureLevelCount, uint version, out nint device, out uint featureLevel, out nint context);
    }

    private sealed class DispatchException : Exception
    {
    }
}
