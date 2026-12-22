using System;
using System.Collections.Generic;
using System.IO;
using System.Reactive.Disposables;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Plugin.Internal.Profiles;
using Dalamud.Storage;
using Dalamud.Test.Interface;
using Dalamud.Utility;

using Newtonsoft.Json.Linq;

using Xunit;

namespace Dalamud.Test.Configuration;

[Collection("Native framework render synchronization")]
public class DalamudConfigurationTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static readonly FieldInfo WriteTask = typeof(DalamudConfiguration).GetField("writeTask", PrivateInstance)!;

    [Fact]
    public void BusyUpdatesReturnAndCoalesceChangesIntoOneLaterWrite()
    {
        WithConfiguration((config, path) =>
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var writes = 0;
            var notifications = 0;
            Thread? writer = null;
            config.DalamudConfigurationSaved += _ => notifications++;
            config.DefaultProfile = new ProbeProfile(() =>
            {
                var number = Interlocked.Increment(ref writes);
                if (number == 1)
                {
                    writer = Thread.CurrentThread;
                    entered.Set();
                    if (!release.Wait(Limit))
                        throw new TimeoutException();
                }

                return number;
            });

            config.LastVersion = "A";
            config.QueueSave();
            config.Update();
            var first = Writer(config);
            try
            {
                Assert.True(entered.Wait(Limit));
                Assert.NotSame(Thread.CurrentThread, writer);
                config.LastVersion = "B";
                config.QueueSave();
                config.Update();
                config.LastVersion = "C";
                config.QueueSave();
                config.Update();
                Assert.False(first.IsCompleted);
                Assert.Same(first, Writer(config));
                Assert.Equal((1, 1), (notifications, writes));
            }
            finally
            {
                release.Set();
            }

            Wait(first);
            Assert.True(File.Exists(path));
            config.Update();
            Wait(Writer(config));
            config.Update();
            Assert.Equal((2, 2), (notifications, writes));
            Assert.Equal("C", ReadVersion(path));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ListenerRequestsSurviveDispatchOnTheFrameworkScheduler(bool force)
    {
        WithConfiguration((config, path) =>
        {
            var handlers = new List<int>();
            var owner = Thread.CurrentThread;
            var notifications = new List<(Thread Thread, Task Writer)>();
            config.DalamudConfigurationSaved += c =>
            {
                handlers.Add(1);
                notifications.Add((Thread.CurrentThread, Writer(c)));
                if (notifications.Count == 1)
                {
                    c.QueueSave();
                    c.Update();
                }

                throw new InvalidOperationException("Listener failed");
            };
            config.DalamudConfigurationSaved += _ => handlers.Add(2);

            var scheduler = new ThreadBoundTaskScheduler(owner);
            var dispatch = Task.Factory.StartNew(
                () =>
                {
                    if (force)
                        config.ForceSave();
                    else
                    {
                        config.QueueSave();
                        config.Update();
                    }
                },
                TestContext.Current.CancellationToken,
                TaskCreationOptions.None,
                scheduler);
            scheduler.Run();
            Wait(dispatch);
            var first = Writer(config);
            Assert.Equal((owner, first), Assert.Single(notifications));
            if (force)
                Assert.True(first.IsCompletedSuccessfully);

            // Completion must not need a second scheduler drain.
            Wait(first);
            Assert.True(File.Exists(path));
            config.Update();
            var second = Writer(config);
            Assert.NotSame(first, second);
            Wait(second);
            config.Update();
            Assert.Equal((owner, second), notifications[1]);
            Assert.Equal([1, 2, 1, 2], handlers);
        });
    }

    [Fact]
    public void SynchronousLaunchFailureRestoresTheRequestWithoutNotifying()
    {
        WithConfiguration((config, path) =>
        {
            var notifications = 0;
            config.DalamudConfigurationSaved += _ => notifications++;
            var configPath = typeof(DalamudConfiguration).GetField("configPath", PrivateInstance)!;
            configPath.SetValue(config, null);
            config.QueueSave();
            try
            {
                Assert.Throws<InvalidOperationException>(config.Update);
                Assert.Equal(0, notifications);
            }
            finally
            {
                configPath.SetValue(config, path);
            }

            config.Update();
            Wait(Writer(config));
            Assert.Equal(1, notifications);
            Assert.True(File.Exists(path));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SerializationFailureOnlyRetriesForANewRequest(bool queueDuringWrite)
    {
        WithConfiguration((config, path) =>
        {
            var writes = 0;
            var notifications = 0;
            config.DalamudConfigurationSaved += _ => notifications++;
            config.DefaultProfile = new ProbeProfile(() =>
            {
                if (++writes == 1)
                {
                    if (queueDuringWrite)
                        config.QueueSave();

                    throw new InvalidOperationException("Serialization failed");
                }

                return writes;
            });

            config.QueueSave();
            config.Update();
            Wait(Writer(config));
            Assert.False(File.Exists(path));
            if (!queueDuringWrite)
            {
                config.Update();
                Assert.Equal(1, notifications);
                config.QueueSave();
            }

            config.Update();
            Wait(Writer(config));
            Assert.Equal((2, 2), (notifications, writes));
            Assert.True(File.Exists(path));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FlushWaitsForTheActiveWriterAndIncludesChangesQueuedWhileWaiting(bool closing)
    {
        WithConfiguration((config, path) =>
        {
            var owner = Thread.CurrentThread;
            using var flushing = new ManualResetEventSlim();
            var writes = 0;
            var notifications = 0;
            var sawWait = false;
            config.DalamudConfigurationSaved += _ => notifications++;
            config.DefaultProfile = new ProbeProfile(() =>
            {
                if (Interlocked.Increment(ref writes) == 1)
                {
                    // The owner enters the synchronous flush with this serialization still in progress.
                    sawWait = flushing.Wait(Limit) && SpinWait.SpinUntil(
                        () => (owner.ThreadState & ThreadState.WaitSleepJoin) != 0, Limit);
                    config.LastVersion = "latest";
                    config.QueueSave();
                }

                return writes;
            });

            config.QueueSave();
            config.Update();
            var first = Writer(config);
            flushing.Set();
            if (closing)
                ((IInternalDisposableService)config).DisposeService();
            else
                config.ForceSave();

            Assert.True(sawWait);
            Assert.True(first.IsCompletedSuccessfully);
            Assert.True(Writer(config).IsCompletedSuccessfully);
            Assert.Equal("latest", ReadVersion(path));
            config.Update();
            Assert.Equal((2, 2), (notifications, writes));
        });
    }

    [Fact]
    public void BackgroundTeardownClosesBeforeTheFinalNotification()
    {
        WithConfiguration((config, path) =>
        {
            var service = (IInternalDisposableService)config;
            var notifications = 0;
            var listenerReturned = false;
            Thread? listener = null;
            Thread? unload = null;
            config.DalamudConfigurationSaved += c =>
            {
                listener = Thread.CurrentThread;
                if (++notifications == 1)
                {
                    c.QueueSave();
                    c.Update();
                    c.ForceSave();
                    service.DisposeService();
                    listenerReturned = true;
                }
            };

            config.LastVersion = "final";
            config.QueueSave();
            Wait(Task.Run(
                () =>
                {
                    unload = Thread.CurrentThread;
                    service.DisposeService();
                },
                TestContext.Current.CancellationToken));
            Assert.NotSame(Thread.CurrentThread, unload);
            Assert.Same(unload, listener);
            Assert.True(listenerReturned);
            Assert.True(Writer(config).IsCompletedSuccessfully);
            Assert.Equal("final", ReadVersion(path));
            config.QueueSave();
            config.Update();
            config.ForceSave();
            service.DisposeService();
            Assert.Equal(1, notifications);
        });
    }

    private static Task Writer(DalamudConfiguration config) => (Task)WriteTask.GetValue(config)!;

    private static void Wait(Task task) => task.WaitAsync(Limit).GetAwaiter().GetResult();

    private static string? ReadVersion(string path)
        => (string?)JObject.Parse(File.ReadAllText(path))[nameof(DalamudConfiguration.LastVersion)];

    private static void WithConfiguration(Action<DalamudConfiguration, string> test)
    {
        SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            var directory = Directory.CreateTempSubdirectory("dalamud-config-");
            using var cleanup = Disposable.Create(() => directory.Delete(true));
            var storage = new ReliableFileStorage(directory.FullName);
            using var closeStorage = Disposable.Create(((IInternalDisposableService)storage).DisposeService);
            using var files = new SceneService<ReliableFileStorage>(storage);
            var path = Path.Combine(directory.FullName, "config.json");
            var config = DalamudConfiguration.Load(path, storage).GetAwaiter().GetResult();
            using var flush = Disposable.Create(((IInternalDisposableService)config).DisposeService);
            test(config, path);
        });
    }

    // Hold or fail the real background serializer without replacing the storage service or dispatcher.
    private sealed class ProbeProfile(Func<int> read) : ProfileModel
    {
        public int Value => read();
    }
}
