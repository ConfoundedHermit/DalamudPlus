using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.IoC.Internal;
using Dalamud.Plugin;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Utility;

using Xunit;

namespace Dalamud.Test.Plugin;

public class PluginCreationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheAwaitingPluginPostsBackToTheFramework(bool awaitInPlugin)
    {
        var service = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = CreateInterface(new CreationScope(service.Task));
        var scheduler = new ThreadBoundTaskScheduler();
        var token = TestContext.Current.CancellationToken;
        var start = new TaskFactory(scheduler).StartNew(
            () => awaitInPlugin ? AwaitInPlugin() : api.CreateAsync<object>(), token);
        var posts = 0;
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.TaskQueued += () =>
        {
            Interlocked.Increment(ref posts);
            posted.TrySetResult();
        };

        using var nextTick = new ManualResetEventSlim();
        var owner = Task.Factory.StartNew(
            () =>
            {
                scheduler.BoundThread = Thread.CurrentThread;
                scheduler.Run();
                Assert.True(nextTick.Wait(Limit));
                scheduler.Run();
            },
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        var expected = new object();
        Task<object> result;
        try
        {
            result = await start.WaitAsync(Limit, token);
            Assert.False(result.IsCompleted);
            service.SetResult(expected);
            await Task.WhenAny(result, posted.Task).WaitAsync(Limit, token);
            Assert.Equal(awaitInPlugin ? 1 : 0, posts);
            if (awaitInPlugin)
                Assert.False(result.IsCompleted);
            else
                Assert.Same(expected, await result.WaitAsync(Limit, token));
        }
        finally
        {
            // Also unblock the first drain if creation waited before returning its task.
            service.TrySetResult(expected);
            nextTick.Set();
            await owner.WaitAsync(Limit, CancellationToken.None);
        }

        if (awaitInPlugin)
            Assert.Same(expected, await result.WaitAsync(Limit, token));

        async Task<object> AwaitInPlugin()
        {
            var value = await api.CreateAsync<object>();
            Assert.Same(scheduler, TaskScheduler.Current);
            Assert.True(scheduler.IsOnBoundThread);
            return value;
        }
    }

    [Fact]
    public async Task SynchronousCreationFinishesWhileTheOwnerIsWaiting()
    {
        var service = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = new CreationScope(service.Task);
        var api = CreateInterface(scope);
        var scheduler = new ThreadBoundTaskScheduler();
        var owner = new Thread(scheduler.Run) { IsBackground = true };
        scheduler.BoundThread = owner;
        var call = new TaskFactory(scheduler).StartNew(() => api.Create<object>(), TestContext.Current.CancellationToken);
        var posts = 0;
        scheduler.TaskQueued += () =>
        {
            // Drain an unexpected post on the worker so even a failing test can join the blocked owner.
            Interlocked.Increment(ref posts);
            scheduler.Run();
        };

        owner.Start();
        var waiting = SpinWait.SpinUntil(
            () => scope.Requested && (owner.ThreadState & ThreadState.WaitSleepJoin) != 0, Limit);
        var expected = new object();
        service.SetResult(expected);
        Assert.True(owner.Join(Limit));
        Assert.True(waiting);
        Assert.Equal(0, posts);
        Assert.Same(expected, await call.WaitAsync(Limit, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CompletedCreationReturnsTheSameObjectInline()
    {
        var expected = new object();
        var api = CreateInterface(new CreationScope(Task.FromResult(expected)));
        var result = api.CreateAsync<object>();
        Assert.True(result.IsCompletedSuccessfully);
        Assert.Same(expected, await result);
    }

    [Fact]
    public async Task InvalidCastFaultsTheReturnedTask()
    {
        var api = CreateInterface(new CreationScope(Task.FromResult(new object())));
        var result = api.CreateAsync<string>();
        await Assert.ThrowsAsync<InvalidCastException>(() => result.WaitAsync(Limit, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SynchronousCreationPreservesTheWaitExceptionAroundConstructorFailure()
    {
        var api = CreateInterface(new CreationScope());
        var failure = new InvalidOperationException();
        var token = TestContext.Current.CancellationToken;
        var error = await Assert.ThrowsAsync<AggregateException>(() => api.CreateAsync<FailingService>(failure).WaitAsync(Limit, token));
        Assert.Same(failure, Assert.IsType<TargetInvocationException>(error.InnerException).InnerException);

        var call = Task.Run(() => api.Create<FailingService>(failure), token);
        var waitError = await Assert.ThrowsAsync<AggregateException>(() => call.WaitAsync(Limit, token));
        var constructorError = Assert.IsType<AggregateException>(waitError.InnerException);
        Assert.Same(failure, Assert.IsType<TargetInvocationException>(constructorError.InnerException).InnerException);
    }

    private static DalamudPluginInterface CreateInterface(IServiceScope scope)
    {
        // Only the plugin's service scope is needed. Skip the live game and UI setup.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var plugin = (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));
        typeof(LocalPlugin).GetField("serviceScope", flags)!.SetValue(plugin, scope);
        var api = (DalamudPluginInterface)RuntimeHelpers.GetUninitializedObject(typeof(DalamudPluginInterface));
        typeof(DalamudPluginInterface).GetField("plugin", flags)!.SetValue(api, plugin);
        return api;
    }

    private sealed class FailingService
    {
        public FailingService(InvalidOperationException failure, IDalamudPluginInterface api) => throw failure;
    }

    private sealed class CreationScope(Task<object>? creation = null) : IServiceScope
    {
        public volatile bool Requested;

        public Task<object> CreateAsync(Type objectType, ObjectInstanceVisibility allowedVisibility, params object[] scopedObjects)
        {
            Assert.Equal(ObjectInstanceVisibility.ExposedToPlugins, allowedVisibility);
            this.Requested = true;
            return creation ?? new ServiceContainer().CreateAsync(objectType, allowedVisibility, scopedObjects);
        }

        public object? GetService(Type serviceType) => throw new NotSupportedException();

        public void RegisterPrivateScopes(params object[] scopes) => throw new NotSupportedException();

        public Task InjectPropertiesAsync(object instance, params object[] scopedObjects) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
