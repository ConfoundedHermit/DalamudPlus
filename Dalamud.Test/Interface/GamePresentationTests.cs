using System.Threading;

using Dalamud.Interface.Internal;

using Xunit;

namespace Dalamud.Test.Interface;

public class GamePresentationTests
{
    [Fact]
    public void OnlyTheOuterOwnerCallCanDraw()
    {
        using var game = new GamePresentation(() => { });
        var workerDrew = false;
        var worker = new Thread(() =>
        {
            using var call = game.Enter(resize: false);
            workerDrew = call.Admitted;
        });
        worker.Start();
        Assert.True(worker.Join(10000));
        Assert.False(workerDrew);

        using (var frame = game.Enter(resize: false))
        {
            Assert.True(frame.Admitted);
            using var nested = game.Enter(resize: false);
            Assert.True(nested.Tracked);
            Assert.False(nested.Admitted);
            Assert.True(game.ValidFrame);
        }

        Assert.False(game.ValidFrame);
        using var next = game.Enter(resize: false);
        Assert.True(next.Admitted);
    }

    [Fact]
    public void ResizeInvalidatesTheFrameEvenWhenTheTextureAddressIsReused()
    {
        using var game = new GamePresentation(() => { });
        using (var frame = game.Enter(resize: false))
        {
            Assert.True(frame.Admitted);
            using (var resize = game.Enter(resize: true))
            {
                Assert.True(resize.Admitted);
                Assert.False(game.ValidFrame);
                using var nested = game.Enter(resize: true);
                Assert.False(nested.Admitted);
            }

            Assert.False(game.ValidFrame);
        }

        using (game.Enter(resize: true))
        using (var blocked = game.Enter(resize: false))
            Assert.False(blocked.Admitted);

        using var next = game.Enter(resize: false);
        Assert.True(next.Admitted);
    }

    [Fact]
    public void WorkerResizeInvalidatesBeforeWaitingForTheBufferAndNotifiesBeforePresentReturns()
    {
        using var game = new GamePresentation(() => { });
        using var frame = game.Enter(resize: false);
        var notify = false;
        var worker = new Thread(() =>
        {
            using var resize = game.Enter(resize: true);
            notify = resize.Admitted;
        });

        using (game.TargetLock.EnterScope())
        {
            worker.Start();
            Assert.True(SpinWait.SpinUntil(() => !game.ValidFrame, 10000));
            Assert.False(worker.Join(10));
        }

        Assert.True(worker.Join(10000));
        Assert.True(notify);
        Assert.False(game.ValidFrame);
    }

    [Fact]
    public void ConcurrentResizeRevokesTheFrameAndCannotReleaseAnActiveTrampoline()
    {
        var releases = 0;
        var game = new GamePresentation(() => Interlocked.Increment(ref releases));
        var resumed = false;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var worker = new Thread(() =>
        {
            using var resize = game.Enter(resize: true);
            entered.Set();
            resumed = resume.Wait(10000);
        });

        try
        {
            using (game.Enter(resize: false))
            {
                worker.Start();
                Assert.True(entered.Wait(10000, TestContext.Current.CancellationToken));
                Assert.False(game.ValidFrame);
                game.Dispose();
                Assert.Equal(0, releases);
            }

            Assert.Equal(0, releases);
        }
        finally
        {
            resume.Set();
            Assert.True(worker.Join(10000));
        }

        Assert.True(resumed);
        Assert.Equal(1, releases);
    }

    [Fact]
    public void ShutdownKeepsBothHooksAliveUntilTheLastNativeReturn()
    {
        var releases = 0;
        var game = new GamePresentation(() => releases++);
        using (var frame = game.Enter(resize: false))
        {
            using (game.Enter(resize: true))
            {
                game.Dispose();
                Assert.False(game.ValidFrame);
                using var late = game.Enter(resize: false);
                Assert.False(late.Tracked);
                Assert.False(late.Admitted);
            }

            Assert.Equal(0, releases);
        }

        game.Dispose();
        Assert.Equal(1, releases);
    }
}
