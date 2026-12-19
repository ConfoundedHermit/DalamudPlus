using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public sealed class FrameTimingSynchronizationTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly FrameTimingRecorder Recorder = FrameTimingRecorder.Instance;
    private readonly string destination = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.frametime");

    [Fact]
    public void NativePresentSplitsTheObservedHoldAndAdmitsTheWorkerOnlyWhileReleased()
    {
        using var fixture = new PresentationTestFixture();
        this.Start();
        var owner = Environment.CurrentManagedThreadId;
        using (ThreadSafety.EnterFramework())
        using (ThreadSafety.EnterFramework())
        {
            var refused = new Worker(() => fixture.Present(DXGI.DXGI_PRESENT_TEST));
            refused.Join();
            using (ThreadSafety.EnterNativePresentation())
            {
                Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                var admitted = new Worker(() => fixture.Present(DXGI.DXGI_PRESENT_TEST));
                admitted.Join();
            }

            Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        }

        Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        var rows = this.Reopen().Details!.Records;
        var attempts = rows.Where(r => r.Phase == DetailPhase.FrameworkTry).OrderBy(r => r.Id).ToArray();
        Assert.Equal(new[] { DetailResult.Contended, DetailResult.Completed }, attempts.Select(r => r.Result));
        var incoming = Assert.Single(rows, r => r.Phase == DetailPhase.InterfaceRenderHold);
        Assert.Equal(attempts[1].ThreadId, incoming.ThreadId);
        Assert.Equal(new[] { 1, 2 }, rows.Where(r => r.Phase == DetailPhase.FrameworkWait).OrderBy(r => r.Id).Select(r => r.Ordinal));
        var segments = rows.Where(r => r.Phase == DetailPhase.FrameworkHold && r.ThreadId == owner).OrderBy(r => r.Id).ToArray();
        var restoration = Assert.Single(rows, r => r.Phase == DetailPhase.FrameworkReacquire);
        Assert.Equal(2, restoration.Ordinal);
        Assert.Equal(2, segments.Length);
        Assert.Equal(2, segments[0].Count);
        Assert.InRange(attempts[0].StartTick, segments[0].StartTick, segments[0].EndTick);
        Assert.InRange(incoming.StartTick, segments[0].EndTick, restoration.StartTick);
        Assert.InRange(incoming.EndTick, incoming.StartTick, restoration.StartTick);
        Assert.True(segments[1].StartTick >= restoration.EndTick);
        Assert.Equal(DetailResult.Completed, segments[1].Result);
    }

    [Fact]
    public void ResizeAndReadbackSeparateFailedRecursionAndAnOutstandingReaderFromTheRenderHold()
    {
        using var fixture = new DrawSnapshotResizeTests.BackendFixture();
        fixture.SetField("guardId", 7u);
        this.Start();
        using (fixture.Backend.BeginResize())
            Assert.False(fixture.Backend.TryReadViewportBackBuffer(32, _ => Assert.Fail("Read during resize.")));

        fixture.DrawDataLock.EnterReadLock();
        try
        {
            Assert.Throws<LockRecursionException>(() => fixture.Backend.TryReadViewportBackBuffer(33, _ => Assert.Fail("Recursive read.")));
        }
        finally
        {
            fixture.DrawDataLock.ExitReadLock();
        }

        // This outside writer is deliberately unobserved. The render hold belongs to the
        // blocked reader and cannot establish who owns the conflicting snapshot lock.
        fixture.DrawDataLock.EnterWriteLock();
        var reader = new Worker(fixture.Render);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => fixture.DrawDataLock.WaitingReadCount == 1, Limit));
            var capture = this.Reopen();
            var rows = capture.Details!.Records;
            Assert.Contains(rows, r => r.Phase == DetailPhase.ViewportReadback && r.Target == 32 && r.Result == DetailResult.Skipped);
            Assert.Contains(rows, r => r.Phase == DetailPhase.ViewportReadback && r.Target == 33 && r.Result == DetailResult.Failed);
            Assert.Contains(rows, r => r.Phase == DetailPhase.SnapshotReadWait && r.Result == DetailResult.Failed);
            Assert.Contains(rows, r => r.Phase == DetailPhase.DeviceEnter && r.Result == DetailResult.Unavailable);
            Assert.Equal(2, rows.Count(r => r.Phase == DetailPhase.SnapshotWriteHold && r.Result == DetailResult.Completed));
            var hold = Assert.Single(rows, r => r.Phase == DetailPhase.BackendRenderHold && r.EndTick == 0);
            var wait = Assert.Single(rows, r => r.Phase == DetailPhase.SnapshotReadWait && r.EndTick == 0);
            Assert.Equal(7u, wait.Target);
            Assert.Equal(hold.Id, wait.ParentId);
            Assert.Equal(reader.Id, wait.ThreadId);
            Assert.Null(FrameTimingDetailProjection.Create(capture.Details, capture.Summary, TestContext.Current.CancellationToken).PossibleHolder(wait));
            Assert.DoesNotContain(rows, r => r.Phase == DetailPhase.SnapshotReadHold);
        }
        finally
        {
            fixture.DrawDataLock.ExitWriteLock();
            reader.Join();
        }

        fixture.AssertLocksReleased();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeEntryAndProtectionRemainDistinctUntilTheDeviceIsReleased(bool blockEnter)
    {
        using var fixture = new DrawSnapshotResizeTests.BackendFixture();
        using var gate = new BackendConstructionTests.NativeComObject(7);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var timedOut = false;
        var leaves = 0;
        var changes = 0;
        var block = false;
        var current = true;
        gate.SetMultithreadCallbacks(
            enter: () =>
            {
                if (block && blockEnter)
                    Wait();
            },
            leave: () => leaves++,
            set: enabled =>
            {
                if (block && !blockEnter)
                    Wait();
                changes++;
                var previous = current;
                current = enabled;
                return previous;
            },
            get: () => current);
        Assert.Null(fixture.Backend.MultithreadProtected);
        var address = gate.Acquire();
        fixture.SetField("deviceMultithread", Unsafe.As<nint, ComPtr<ID3D11Multithread>>(ref address));
        fixture.SetField("guardId", 9u);
        this.Start();
        fixture.Render();
        Assert.True(fixture.Backend.MultithreadProtected);
        Assert.Equal(0, changes);
        Assert.Equal(1, leaves);

        fixture.Backend.SetMultithreadProtectionRequest(true);
        block = true;
        var worker = new Worker(fixture.Render);
        try
        {
            Assert.True(entered.Wait(Limit, TestContext.Current.CancellationToken));
            var rows = this.Reopen().Details!.Records;
            Assert.Contains(rows, r => r.Phase == DetailPhase.DeviceProtection && r.Result == DetailResult.Bypassed);
            var previous = Assert.Single(rows, r => r.Phase == DetailPhase.DeviceHold && r.Result == DetailResult.Completed);
            var observed = Assert.Single(rows, r => r.Phase == DetailPhase.SnapshotReadHold);
            Assert.InRange(observed.StartTick, previous.StartTick, previous.EndTick);
            Assert.InRange(observed.EndTick, observed.StartTick, previous.EndTick);
            var entry = Assert.Single(rows, r => r.Phase == DetailPhase.DeviceEnter && r.ThreadId == worker.Id);
            Assert.Equal(-1, entry.Ordinal);
            Assert.Equal(9u, entry.Target);
            if (blockEnter)
            {
                Assert.Equal(0, entry.EndTick);
                Assert.DoesNotContain(rows, r => r.ThreadId == worker.Id && r.Phase == DetailPhase.DeviceHold);
            }
            else
            {
                Assert.Equal(DetailResult.Completed, entry.Result);
                var hold = Assert.Single(rows, r => r.Phase == DetailPhase.DeviceHold && r.EndTick == 0);
                var change = Assert.Single(rows, r => r.Phase == DetailPhase.DeviceProtection && r.EndTick == 0);
                Assert.Equal(hold.Id, change.ParentId);
                Assert.Equal(worker.Id, change.ThreadId);
                Assert.True(hold.StartTick >= entry.EndTick);
            }

            Assert.Equal(1, leaves);
        }
        finally
        {
            release.Set();
            worker.Join();
        }

        Assert.False(timedOut);
        Assert.Equal(2, leaves);
        Assert.True(fixture.Backend.MultithreadProtected);
        Assert.Equal(1, changes);

        // ReShade restores its temporary setting after Present. A read must not enable protection.
        block = false;
        current = false;
        Assert.False(fixture.Backend.MultithreadProtected);
        Assert.Equal(1, changes);
        fixture.Render();
        Assert.True(fixture.Backend.MultithreadProtected);
        Assert.Equal(2, changes);
        Assert.Equal(3, leaves);
        fixture.Backend.SetMultithreadProtectionRequest(false);
        Assert.True(fixture.Backend.MultithreadProtected);
        fixture.Render();
        Assert.Equal(2, changes);
        Assert.Equal(4, leaves);
        fixture.AssertLocksReleased();

        // The resize fixture owns and frees its snapshot separately from the mock backend.
        fixture.SetField<object?>("snapshot", null);
        fixture.Backend.Dispose();
        Assert.False(current);
        Assert.Equal(3, changes);
        Assert.Equal(1, gate.ReferenceCount);

        void Wait()
        {
            entered.Set();
            timedOut = !release.Wait(Limit);
        }
    }

    public void Dispose()
    {
        Recorder.SetEnabled(false);
        Assert.True(SpinWait.SpinUntil(() => Recorder.CaptureStatus is null && !Recorder.IsExportingCapture, Limit));
        File.Delete(this.destination);
    }

    private void Start()
    {
        Assert.True(Recorder.SetEnabled(true));
        var options = new FrameTimingCaptureOptions(
            TimeSpan.Zero, TimeSpan.FromSeconds(60), new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("", "", false))
        {
            Details = DetailGroup.Synchronization | DetailGroup.Readback,
        };
        Assert.True(Recorder.TryStartCapture(options, out var error, expectedCyclesPerSecond: 1, automaticExportPath: this.destination), error);
    }

    private FrameTimingFrozenCapture Reopen()
    {
        Assert.True(Recorder.StopCapture());
        Assert.True(SpinWait.SpinUntil(() => Recorder.AutomaticExport is { IsCompleted: true }, Limit), Recorder.CaptureError);
        Assert.Null(Recorder.AutomaticExport!.Error);
        return FrameTimingCaptureFile.Read(this.destination, TestContext.Current.CancellationToken).Capture;
    }

    private sealed class Worker
    {
        private readonly Thread thread;
        private ExceptionDispatchInfo? failure;

        public Worker(Action work)
        {
            this.thread = new Thread(() =>
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    this.failure = ExceptionDispatchInfo.Capture(ex);
                }
            }) { IsBackground = true };
            this.thread.Start();
        }

        public int Id => this.thread.ManagedThreadId;

        public void Join()
        {
            Assert.True(this.thread.Join(Limit));
            this.failure?.Throw();
        }
    }
}
