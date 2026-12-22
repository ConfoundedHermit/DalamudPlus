using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Utility;

using Xunit;

namespace Dalamud.Test.Utility;

public class DynamicPriorityQueueLoaderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandoffFreesTheWorkerButKeepsLinkedCancellationAndInputUntilCompletion(bool stopLoader)
    {
        var testToken = TestContext.Current.CancellationToken;
        using var loader = new DynamicPriorityQueueLoader(1);
        using var caller = new CancellationTokenSource();
        var input = new Input();
        var prepared = new TaskCompletionSource<(Task Lifetime, CancellationToken Token)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = loader.LoadWithHandoffAsync<int>(null, (token, lifetime) =>
        {
            prepared.SetResult((lifetime, token));
            return new(finish.Task, true);
        }, caller.Token, input);
        Task? shutdown = null;
        try
        {
            var (lifetime, linked) = await prepared.Task.WaitAsync(Timeout, testToken);
            Assert.Same(request, lifetime);
            var unrelated = loader.LoadAsync(null, _ => Task.FromResult(23), testToken);
            Assert.Equal(23, await unrelated.WaitAsync(Timeout, testToken));
            if (stopLoader)
            {
                var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = linked.Register(() => stopping.TrySetResult());
                shutdown = Task.Run(loader.Dispose, testToken);
                await stopping.Task.WaitAsync(Timeout, testToken);
                var workers = typeof(DynamicPriorityQueueLoader).GetField("workerTasks", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await Task.WhenAll((Task[])workers.GetValue(loader)!).WaitAsync(Timeout, testToken);
                Assert.False(shutdown.IsCompleted);
            }
            else
            {
                caller.Cancel();
            }

            Assert.True(linked.IsCancellationRequested);
            Assert.False(request.IsCompleted);
            Assert.Equal(0, input.Releases);
            finish.SetCanceled(linked);
        }
        finally
        {
            finish.TrySetCanceled(CancellationToken.None);
            if (shutdown != null)
                await shutdown.WaitAsync(Timeout, testToken);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Timeout, testToken));
        Assert.Equal(1, input.Releases);
    }

    [Fact]
    public async Task DeclinedHandoffKeepsWorkerUntilCompletionAndQueuedCancellationSkipsPreparation()
    {
        var testToken = TestContext.Current.CancellationToken;
        using var loader = new DynamicPriorityQueueLoader(1);
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = new Input();
        var queued = new Input();
        var fallback = loader.LoadWithHandoffAsync<int>(null, (_, _) =>
        {
            started.SetResult();
            return new(finish.Task, false);
        }, testToken, active);
        Task<bool> following;
        try
        {
            await started.Task.WaitAsync(Timeout, testToken);
            var canceled = loader.LoadWithHandoffAsync<int>(null, (_, _) => throw new InvalidOperationException(), caller.Token, queued);
            following = loader.LoadAsync(null, _ => Task.FromResult(fallback.IsCompleted && active.Releases == 1), testToken);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(Timeout, testToken));
            Assert.Equal(1, queued.Releases);
            Assert.Equal(0, active.Releases);
            Assert.False(following.IsCompleted);
        }
        finally
        {
            finish.TrySetResult(42);
        }

        Assert.Equal(42, await fallback.WaitAsync(Timeout, testToken));
        Assert.True(await following.WaitAsync(Timeout, testToken));
        Assert.Equal(1, active.Releases);
        Assert.Equal(1, queued.Releases);
    }

    [Fact]
    public async Task HandoffReleasesInputsOnPreparationFailureImmediateCompletionAndRejection()
    {
        var token = TestContext.Current.CancellationToken;
        using var loader = new DynamicPriorityQueueLoader(1);
        var failed = new Input(throws: true);
        var failure = new InvalidOperationException();
        var request = loader.LoadWithHandoffAsync<int>(null, (_, _) => throw failure, token, failed);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => request.WaitAsync(Timeout, token)));
        var immediate = new Input();
        var next = loader.LoadWithHandoffAsync<int>(null, (_, _) => new(Task.FromResult(7), true), token, immediate);
        Assert.Equal(7, await next.WaitAsync(Timeout, token));
        loader.Dispose();
        var rejected = new Input();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            loader.LoadWithHandoffAsync<int>(null, (_, _) => throw failure, token, rejected));
        Assert.All(new[] { failed, immediate, rejected }, input => Assert.Equal(1, input.Releases));
    }

    [Fact]
    public async Task ShutdownCancelsPendingAndLateTransfersBeforeJoiningWorkers()
    {
        var testToken = TestContext.Current.CancellationToken;
        using var resume = new ManualResetEventSlim();
        using var loader = new DynamicPriorityQueueLoader(2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeInput = new Input();
        var active = loader.LoadAsync(
            null,
            async token =>
            {
                using var registration = token.Register(() =>
                {
                    stopping.TrySetResult();
                    throw new InvalidOperationException("Injected cancellation failure");
                });
                started.TrySetResult();
                await finish.Task.WaitAsync(Timeout, testToken);
                token.ThrowIfCancellationRequested();
                return 42;
            },
            CancellationToken.None,
            activeInput);

        await started.Task.WaitAsync(Timeout, testToken);
        var writer = PauseTokenPublication(loader, resume);
        var priority = new Priority();
        var calls = 0;
        var throwing = new Input(throws: true);
        var owned = Enumerable.Range(0, 130).Select(_ => new Input()).ToArray();
        var pending = new Task[owned.Length + 2];
        Task? shutdown = null;
        try
        {
            // Hold one transfer before publication and enqueue more than two batches behind it.
            pending[0] = loader.LoadAsync(priority, Load, CancellationToken.None, throwing, owned[0]);
            await writer.Paused.Task.WaitAsync(Timeout, testToken);
            for (var i = 1; i < owned.Length; i++)
                pending[i] = loader.LoadAsync(priority, Load, CancellationToken.None, owned[i]);

            // These conversions have no caller token. Only loader shutdown can settle them.
            var textures = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
            GC.SuppressFinalize(textures);
            typeof(TextureManager).GetField("dynamicPriorityTextureLoader", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(textures, loader);
            var transferred = new TextureInput();
            var borrowed = new TextureInput();
            pending[^2] = textures.CreateFromExistingTextureAsync(transferred, cancellationToken: CancellationToken.None);
            pending[^1] = textures.CreateFromExistingTextureAsync(borrowed, leaveWrapOpen: true, cancellationToken: CancellationToken.None);

            shutdown = Task.Run(loader.Dispose, testToken);
            await stopping.Task.WaitAsync(Timeout, testToken);
            Assert.False(shutdown.IsCompleted);
            var rejected = new Input();
            var rejectionFailure = new Input(throws: true);
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                loader.LoadAsync(priority, Load, CancellationToken.None, rejectionFailure, rejected));
            Assert.Equal(1, rejectionFailure.Releases);
            Assert.Equal(1, rejected.Releases);

            resume.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(pending).WaitAsync(Timeout, testToken));
            Assert.All(pending, task => Assert.True(task.IsCanceled));
            Assert.Equal(pending.Length, writer.Published);
            Assert.Equal(1, throwing.Releases);
            Assert.All(owned, input => Assert.Equal(1, input.Releases));
            Assert.Equal(1, transferred.Releases);
            Assert.Equal(0, borrowed.Releases);
            Assert.Equal(1, transferred.Retained?.Releases);
            Assert.Equal(1, borrowed.Retained?.Releases);
            Assert.False(shutdown.IsCompleted);
            Assert.False(active.IsCompleted);
            Assert.Equal(0, activeInput.Releases);
        }
        finally
        {
            resume.Set();
            finish.TrySetResult();
            if (shutdown is not null)
                await shutdown.WaitAsync(Timeout, testToken);
        }

        Assert.True(active.IsCanceled);
        Assert.Equal(1, activeInput.Releases);
        Assert.Equal(0, calls);
        Assert.Equal(0, priority.Reads);

        Task<int> Load(CancellationToken token) => Task.FromResult(Interlocked.Increment(ref calls));
    }

    [Fact]
    public async Task CallerCancellationReleasesOnlyUnclaimedInputsWhileWorkerIsBusy()
    {
        var testToken = TestContext.Current.CancellationToken;
        using var loader = new DynamicPriorityQueueLoader(1);
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeInput = new Input();
        var active = loader.LoadAsync(
            null,
            async token =>
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(Timeout, testToken);
                token.ThrowIfCancellationRequested();
                return 1;
            },
            caller.Token,
            activeInput);
        await started.Task.WaitAsync(Timeout, testToken);
        var queuedInput = new Input();
        var throwing = new Input(throws: true);
        var calls = 0;
        try
        {
            var queued = loader.LoadAsync(
                null,
                _ => Task.FromResult(Interlocked.Increment(ref calls)),
                caller.Token,
                throwing,
                queuedInput);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Timeout, testToken));
            Assert.Equal(1, throwing.Releases);
            Assert.Equal(1, queuedInput.Releases);
            Assert.Equal(0, activeInput.Releases);
            Assert.False(active.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(Timeout, testToken));
        Assert.Equal(1, activeInput.Releases);
        loader.Dispose();
        Assert.Equal(0, calls);
        Assert.Equal(1, queuedInput.Releases);
    }

    [Fact]
    public async Task WorkerDropsACanceledBatchWhileTokenCallbacksAreStillPending()
    {
        var testToken = TestContext.Current.CancellationToken;
        using var resume = new ManualResetEventSlim();
        using var loader = new DynamicPriorityQueueLoader(1);
        using var caller = new CancellationTokenSource();
        _ = PauseTokenPublication(loader, resume);
        var priority = new Priority();
        var inputs = Enumerable.Range(0, 130).Select(_ => new Input()).ToArray();
        var batch = inputs.Select(input => loader.LoadAsync(priority, _ => Task.FromResult(1), caller.Token, input)).ToArray();
        var canceling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var registration = caller.Token.Register(() =>
        {
            canceling.SetResult();
            Assert.True(release.Wait(Timeout, testToken));
        });
        var cancel = Task.Run(caller.Cancel, testToken);
        try
        {
            await canceling.Task.WaitAsync(Timeout, testToken);
            resume.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(batch).WaitAsync(Timeout, testToken));
            Assert.All(batch, task => Assert.True(task.IsCanceled));
            Assert.Equal(0, priority.Reads);
            Assert.All(inputs, input => Assert.Equal(1, input.Releases));
        }
        finally
        {
            resume.Set();
            release.Set();
            await cancel.WaitAsync(Timeout, testToken);
        }
    }

    [Fact]
    public async Task InputDisposalFailurePreservesLoadResultAndWorker()
    {
        var testToken = TestContext.Current.CancellationToken;
        using var loader = new DynamicPriorityQueueLoader(1);
        var throwing = new Input(throws: true);
        var owned = new Input();
        var borrowed = new Input();
        var first = loader.LoadAsync(null, _ => Task.FromResult(1), testToken, throwing, owned, null);
        Assert.Equal(1, await first.WaitAsync(Timeout, testToken));
        var second = loader.LoadAsync(null, _ => Task.FromResult(borrowed), testToken);
        Assert.Same(borrowed, await second.WaitAsync(Timeout, testToken));
        Assert.Equal(1, throwing.Releases);
        Assert.Equal(1, owned.Releases);
        Assert.Equal(0, borrowed.Releases);
    }

    private static PausedWriter PauseTokenPublication(DynamicPriorityQueueLoader loader, ManualResetEventSlim resume)
    {
        var field = typeof(DynamicPriorityQueueLoader).GetField("workTokenChannel", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var channel = (Channel<object?>)field.GetValue(loader)!;
        var writer = new PausedWriter(channel.Writer, resume);
        typeof(Channel<object?>).GetProperty(nameof(channel.Writer))!.SetValue(channel, writer);
        return writer;
    }

    private sealed class PausedWriter(ChannelWriter<object?> inner, ManualResetEventSlim resume) : ChannelWriter<object?>
    {
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Published { get; private set; }

        public override bool TryComplete(Exception? error = null) => inner.TryComplete(error);

        public override bool TryWrite(object? item)
        {
            this.Paused.TrySetResult();
            if (!resume.Wait(Timeout))
                throw new TimeoutException();
            if (!inner.TryWrite(item))
                return false;

            this.Published++;
            return true;
        }

        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
            => inner.WaitToWriteAsync(cancellationToken);
    }

    private sealed class Priority : DynamicPriorityQueueLoader.IThrottleBasisProvider
    {
        private int reads;

        public int Reads => this.reads;

        public bool IsOpportunistic
        {
            get
            {
                Interlocked.Increment(ref this.reads);
                return false;
            }
        }

        public long FirstRequestedTick => 0;

        public long LatestRequestedTick => 0;
    }

    private sealed class TextureInput : Input, IDalamudTextureWrap
    {
        public ImTextureID Handle => throw new InvalidOperationException("An unclaimed conversion accessed the texture.");

        public int Width => 1;

        public int Height => 1;

        public TextureInput? Retained { get; private set; }

        public IDalamudTextureWrap CreateWrapSharingLowLevelResource() => this.Retained = new TextureInput();
    }

    private class Input(bool throws = false) : IDisposable
    {
        private int releases;

        public int Releases => this.releases;

        public void Dispose()
        {
            Interlocked.Increment(ref this.releases);
            if (throws)
                throw new InvalidOperationException("Injected disposal failure");
        }
    }
}
