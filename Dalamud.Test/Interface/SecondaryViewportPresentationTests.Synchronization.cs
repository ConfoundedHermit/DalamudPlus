using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Fact]
    public void FrameTimingResizeWaitIdentifiesTheWriterBlockedBeforePublication()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "guardId", 17u);
            var gate = (ReaderWriterLockSlim)backend.GetType().GetField("drawDataLock", PrivateInstance)!.GetValue(backend)!;
            var owner = Environment.CurrentManagedThreadId;
            var token = TestContext.Current.CancellationToken;
            var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.frametime");
            using var release = new ManualResetEventSlim();
            ExceptionDispatchInfo? failure = null;
            var resize = new Thread(() =>
            {
                try
                {
                    using var request = backend.BeginResize();
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null);
                }
            }) { IsBackground = true };
            var inspect = new Thread(() =>
            {
                try
                {
                    Assert.True(SpinWait.SpinUntil(() => gate.WaitingWriteCount == 1, Limit));
                    var recorder = FrameTimingRecorder.Instance;
                    Assert.True(recorder.StopCapture());
                    Assert.True(SpinWait.SpinUntil(() => recorder.AutomaticExport is { IsCompleted: true }, Limit));
                    var saved = FrameTimingCaptureFile.Read(path, token).Capture;
                    var rows = saved.Details!.Records;
                    var step = Assert.Single(rows, r => r.Phase == DetailPhase.Step);
                    var hold = Assert.Single(rows, r => r.Phase == DetailPhase.SnapshotWriteHold);
                    var retirement = Assert.Single(rows, r => r.Phase == DetailPhase.Retirement);
                    var wait = Assert.Single(rows, r => r.Phase == DetailPhase.SnapshotWriteWait && r.EndTick == 0);
                    Assert.Equal(0, step.SnapshotId);
                    Assert.Equal(0, retirement.EndTick);
                    Assert.Equal(step.Id, hold.ParentId);
                    Assert.Equal(hold.Id, retirement.ParentId);
                    Assert.Equal(resize.ManagedThreadId, wait.ThreadId);
                    Assert.Equal(owner, FrameTimingDetailProjection.Create(saved.Details, saved.Summary, token).PossibleHolder(wait));
                    Assert.DoesNotContain(rows, r => r.Phase == DetailPhase.Publication);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null);
                }
                finally
                {
                    release.Set();
                }
            }) { IsBackground = true };

            backend.PostCopy += () =>
            {
                resize.Start();
                inspect.Start();
                Assert.True(release.Wait(Limit, token));
            };
            try
            {
                var frozen = CaptureOptionalWork(DetailGroup.Synchronization, backend.Step, path);
                Assert.DoesNotContain(frozen, r => r.Phase == DetailPhase.Publication);
            }
            finally
            {
                release.Set();
                if (inspect.IsAlive)
                    Assert.True(inspect.Join(Limit));
                if (resize.IsAlive)
                    Assert.True(resize.Join(Limit));
                File.Delete(path);
            }

            failure?.Throw();
            Assert.False(backend.IsResizeInProgress);
        });
    }
}
