using System;
using System.Diagnostics;
using System.Threading;

using Dalamud.Test.Interface;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

[Collection("Native framework render synchronization")]
public class NativePresentationScopeTests
{
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleasesAllOwnershipDuringPresentationAndRestoresExactDepth(bool throws)
    {
        var syncRoot = ThreadSafety.NativeFrameworkRenderSyncRoot;
        syncRoot.Enter();
        syncRoot.Enter();
        syncRoot.Enter();

        try
        {
            Assert.False(CanWorkerAcquireLock());

            var exceptionObserved = false;
            try
            {
                using var presentation = ThreadSafety.EnterNativePresentation();
                Assert.False(syncRoot.IsHeldByCurrentThread);
                Assert.True(CanWorkerAcquireLock());

                if (throws)
                    throw new PresentationException();
            }
            catch (PresentationException)
            {
                exceptionObserved = true;
            }

            Assert.Equal(throws, exceptionObserved);
            for (var remaining = 3; remaining > 0; remaining--)
            {
                Assert.True(syncRoot.IsHeldByCurrentThread);
                Assert.False(CanWorkerAcquireLock());
                syncRoot.Exit();
            }

            Assert.False(syncRoot.IsHeldByCurrentThread);
            Assert.True(CanWorkerAcquireLock());
        }
        finally
        {
            ReleaseCurrentThreadOwnership();
        }
    }

    [Fact]
    public void UnownedPresentationLeavesAnotherThreadsOwnershipUntouched()
    {
        var syncRoot = ThreadSafety.NativeFrameworkRenderSyncRoot;
        using var ownerAcquired = new ManualResetEventSlim();
        using var releaseOwner = new ManualResetEventSlim();
        Exception? workerFailure = null;
        var owner = new Thread(() =>
        {
            var acquired = false;
            try
            {
                acquired = syncRoot.TryEnter(WorkerTimeout);
                if (!acquired)
                    throw new TimeoutException("The owner could not acquire the synchronization lock.");

                ownerAcquired.Set();
                if (!releaseOwner.Wait(WorkerTimeout))
                    throw new TimeoutException("The test did not release the owner thread.");
            }
            catch (Exception exception)
            {
                workerFailure = exception;
            }
            finally
            {
                if (acquired)
                    syncRoot.Exit();
            }
        }) { IsBackground = true };

        owner.Start();
        try
        {
            Assert.True(ownerAcquired.Wait(WorkerTimeout, TestContext.Current.CancellationToken));
            Assert.False(syncRoot.IsHeldByCurrentThread);
            Assert.False(CanWorkerAcquireLock());

            using (ThreadSafety.EnterNativePresentation())
            {
                Assert.False(syncRoot.IsHeldByCurrentThread);
                Assert.False(CanWorkerAcquireLock());
            }

            Assert.False(syncRoot.IsHeldByCurrentThread);
            Assert.False(CanWorkerAcquireLock());
        }
        finally
        {
            releaseOwner.Set();
            ReleaseCurrentThreadOwnership();
            Assert.True(owner.Join(WorkerTimeout), "The owner thread did not finish.");
        }

        Assert.Null(workerFailure);
        Assert.True(CanWorkerAcquireLock());
    }

    [Fact]
    public void NestedPresentationsRestoreOnlyTheirOwnOwnership()
    {
        var syncRoot = ThreadSafety.NativeFrameworkRenderSyncRoot;
        syncRoot.Enter();
        syncRoot.Enter();

        try
        {
            using (ThreadSafety.EnterNativePresentation())
            {
                using (ThreadSafety.EnterNativePresentation())
                {
                    Assert.False(syncRoot.IsHeldByCurrentThread);
                    Assert.True(CanWorkerAcquireLock());
                }

                Assert.False(syncRoot.IsHeldByCurrentThread);
                // Reacquire inside the outer scope to give the next nested scope its own saved depth.
                syncRoot.Enter();
                try
                {
                    using (ThreadSafety.EnterNativePresentation())
                    {
                        Assert.False(syncRoot.IsHeldByCurrentThread);
                        Assert.True(CanWorkerAcquireLock());
                    }

                    Assert.True(syncRoot.IsHeldByCurrentThread);
                    Assert.False(CanWorkerAcquireLock());
                }
                finally
                {
                    ReleaseCurrentThreadOwnership();
                }

                Assert.False(syncRoot.IsHeldByCurrentThread);
            }

            Assert.True(syncRoot.IsHeldByCurrentThread);
            syncRoot.Exit();
            Assert.True(syncRoot.IsHeldByCurrentThread);
            syncRoot.Exit();
            Assert.False(syncRoot.IsHeldByCurrentThread);
            Assert.True(CanWorkerAcquireLock());
        }
        finally
        {
            ReleaseCurrentThreadOwnership();
        }
    }

    [Fact]
    public void RecorderMeasuresOnlyRestorationOfReleasedOwnership()
    {
        var recorder = FrameTimingRecorder.Instance;
        Assert.True(recorder.SetEnabled(true));
        try
        {
            var present = recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
            var syncRoot = ThreadSafety.NativeFrameworkRenderSyncRoot;
            long beforeRestoration;
            long afterRestoration;
            using (syncRoot.EnterScope())
            using (syncRoot.EnterScope())
            {
                using (ThreadSafety.EnterNativePresentation(present))
                {
                    using (ThreadSafety.EnterNativePresentation(present))
                        Assert.False(syncRoot.IsHeldByCurrentThread);

                    beforeRestoration = Stopwatch.GetTimestamp();
                }

                afterRestoration = Stopwatch.GetTimestamp();
                Assert.True(syncRoot.IsHeldByCurrentThread);
            }

            present.End(FrameTimingOutcome.Completed);
            Assert.False(syncRoot.IsHeldByCurrentThread);

            var summary = recorder.ReadSummary();
            Assert.NotNull(summary);
            var reacquisition = Assert.Single(summary.Records, record => record.Span == FrameTimingSpan.FrameworkReacquisition);
            Assert.Equal(FrameTimingOutcome.Completed, reacquisition.Outcome);
            Assert.InRange(reacquisition.StartTick, beforeRestoration, afterRestoration);
            Assert.InRange(reacquisition.EndTick, reacquisition.StartTick, afterRestoration);
        }
        finally
        {
            recorder.SetEnabled(false);
        }
    }

    [Fact]
    public void ContendedPresentationReturnsWithoutEnteringRenderTransaction()
    {
        var syncRoot = ThreadSafety.NativeFrameworkRenderSyncRoot;
        using var fixture = new PresentationTestFixture(initialized: true);
        var manager = fixture.Manager;
        Exception? workerFailure = null;
        var worker = new Thread(() =>
        {
            try
            {
                fixture.Present();
            }
            catch (Exception exception)
            {
                workerFailure = exception;
            }
        }) { IsBackground = true };

        syncRoot.Enter();
        try
        {
            worker.Start();
            Assert.True(worker.Join(WorkerTimeout), "A contended presentation callback must return while native update still owns the framework lock.");
            Assert.Null(workerFailure);
            Assert.True(syncRoot.IsHeldByCurrentThread);
            Assert.Equal(0, manager.CumulativePresentCalls);
            Assert.False(manager.IsCurrentThreadInPresent);
        }
        finally
        {
            ReleaseCurrentThreadOwnership();
            // Release a blocked worker even when the nonblocking assertion fails.
            Assert.True(worker.Join(WorkerTimeout), "The presentation worker did not finish after cleanup.");
        }

        Assert.True(CanWorkerAcquireLock());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void PresentationFailurePreservesCallingThreadsFrameworkOwnership(int recursionDepth)
    {
        var syncRoot = ThreadSafety.NativeFrameworkRenderSyncRoot;
        using var fixture = new PresentationTestFixture(initialized: true);
        var manager = fixture.Manager;
        var renderLock = fixture.RenderLock;
        var failure = new InvalidOperationException("Atlas readiness failed.");
        fixture.Atlas.OnReadiness = () => throw failure;
        for (var depth = 0; depth < recursionDepth; depth++)
            syncRoot.Enter();

        try
        {
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => fixture.Present()));
            Assert.Equal(0, manager.CumulativePresentCalls);
            Assert.False(manager.IsCurrentThreadInPresent);
            Assert.False(renderLock.IsHeldByCurrentThread);

            for (var remaining = recursionDepth; remaining > 0; remaining--)
            {
                Assert.True(syncRoot.IsHeldByCurrentThread);
                Assert.False(CanWorkerAcquireLock());
                syncRoot.Exit();
            }

            Assert.False(syncRoot.IsHeldByCurrentThread);
            Assert.True(CanWorkerAcquireLock());
        }
        finally
        {
            ReleaseCurrentThreadOwnership();
        }
    }

    private static bool CanWorkerAcquireLock()
    {
        var acquired = false;
        Exception? workerFailure = null;
        // A separate thread prevents recursive ownership from making the lock appear available.
        var worker = new Thread(() =>
        {
            try
            {
                acquired = ThreadSafety.NativeFrameworkRenderSyncRoot.TryEnter();
                if (acquired)
                    ThreadSafety.NativeFrameworkRenderSyncRoot.Exit();
            }
            catch (Exception exception)
            {
                workerFailure = exception;
            }
        }) { IsBackground = true };

        worker.Start();
        Assert.True(worker.Join(WorkerTimeout), "The lock probe thread did not finish.");
        Assert.Null(workerFailure);
        return acquired;
    }

    private static void ReleaseCurrentThreadOwnership()
    {
        while (ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread)
            ThreadSafety.NativeFrameworkRenderSyncRoot.Exit();
    }

    private sealed class PresentationException : Exception
    {
    }
}
