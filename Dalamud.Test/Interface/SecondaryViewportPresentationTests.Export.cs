using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Storage.Assets;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColdBuiltInTexturesCanLoadDuringDrawWhileConversionWaitsForPresent(bool allowHandoff)
    {
        RunOnOwner(() =>
        {
            using var fixture = new ExportFixture();
            var path = Path.Combine(fixture.Directory.FullName, "logo.png");
            Task save;
            using (fixture.RenderLock.EnterScope())
                save = fixture.Textures.SaveToFileAsync(fixture.Source(), GUID.GUID_ContainerFormatPng, path);
            save.WaitAsync(Limit).GetAwaiter().GetResult();

            using var logo = File.OpenRead(path);
            using var cache = new AssetFixture();
            cache.Files[(int)DalamudAsset.Logo] = Task.FromResult(logo);
            var assets = cache.Manager;

            using var loader = new DynamicPriorityQueueLoader(1);
            SetField(fixture.Textures, "dynamicPriorityTextureLoader", loader);
            var queue = (ConcurrentQueue<Action>)typeof(InterfaceManager).GetField("runBeforeImGuiRender", PrivateInstance)!
                .GetValue(fixture.Route.Manager)!;
            if (!allowHandoff)
                SetField(fixture.Route.Manager, "optionalRenderQueue", new OptionalRenderQueue(new(MaxJobs: 0)));
            var conversion = fixture.Textures.CreateFromExistingTextureAsync(fixture.Source(), new() { MakeOpaque = true });
            if (allowHandoff)
            {
                WaitForConversionHandoff(fixture.Route.Manager, conversion);
                Assert.Empty(queue);
                var unrelated = loader.LoadAsync(null, _ => Task.FromResult(23), default);
                Assert.Equal(23, unrelated.WaitAsync(Limit).GetAwaiter().GetResult());
            }
            else
            {
                Assert.True(SpinWait.SpinUntil(() => !queue.IsEmpty || conversion.IsCompleted, Limit));
                Assert.Single(queue);
            }

            using (ThreadSafety.EnterFramework())
            {
                // Bound the synchronous wait so a regression fails instead of hanging the owner.
                var png = assets.GetDalamudTextureWrapAsync(DalamudAsset.Logo).WaitAsync(Limit).GetAwaiter().GetResult();
                var raw = assets.GetDalamudTextureWrapAsync(DalamudAsset.Empty4X4).WaitAsync(Limit).GetAwaiter().GetResult();
                Assert.Equal(2, png.Width);
                Assert.Equal(4, raw.Width);
                Assert.Same(png, assets.GetDalamudTextureWrap(DalamudAsset.Logo));
                Assert.False(conversion.IsCompleted);
            }

            fixture.Route.Present();
            using var result = conversion.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Empty(queue);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlaceholderWarmupSharesOneLoadWithConcurrentRequests(bool consumerFirst)
    {
        RunOnOwner(() =>
        {
            using var fixture = new ExportFixture();
            using var scene = new SceneService<InterfaceManager>(fixture.Route.Manager);
            using var pending = new SceneService<TextureManager>();
            using var cache = new AssetFixture();
            var assets = cache.Manager;
            const DalamudAsset empty = DalamudAsset.Empty4X4;
            Assert.DoesNotContain(typeof(TextureManager), Service<DalamudAssetManager>.GetDependencyServices(false));
            var scheduled = assets.ScheduleEmptyTextureAsync();
            Assert.False(scheduled.IsCompleted);
            Assert.Null(cache.Wraps[(int)empty]);
            var first = consumerFirst ? assets.GetDalamudTextureWrapAsync(empty) : null;

            // Hold render admission so publication and all requests must return before creation can finish.
            Task<IDalamudTextureWrap> load;
            lock (typeof(TextureManager).GetField("disposeCts", PrivateInstance)!.GetValue(fixture.Textures)!)
            {
                Service<TextureManager>.Provide(fixture.Textures);
                scheduled.WaitAsync(Limit).GetAwaiter().GetResult();
                load = Assert.IsAssignableFrom<Task<IDalamudTextureWrap>>(cache.Wraps[(int)empty]);
                Assert.False(load.IsCompleted);
                if (consumerFirst)
                    Assert.Same(first, load);
                Parallel.For(0, 8, _ => Assert.Same(load, assets.GetDalamudTextureWrapAsync(empty)));
            }

            var wrap = load.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(4, wrap.Width);
            Assert.Same(wrap, assets.Empty4X4);
            cache.Dispose();
            Assert.True(fixture.Route.PendingRetirements.TryDequeue(out var release));
            Assert.Empty(fixture.Route.PendingRetirements);
            release.Callback();
            Assert.Throws<ObjectDisposedException>(() => wrap.Handle);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlaceholderWarmupSkipsFailedOrUnavailableTextureManager(bool failed)
    {
        RunOnOwner(() =>
        {
            using var pending = new SceneService<TextureManager>();
            using var cache = new AssetFixture();
            var scheduled = cache.Manager.ScheduleEmptyTextureAsync();
            if (failed)
                Service<TextureManager>.ProvideException(new InvalidOperationException("Scene unavailable."));
            else
                cache.Dispose();

            scheduled.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Null(cache.Wraps[(int)DalamudAsset.Empty4X4]);
        });
    }

    [Fact]
    public void PlaceholderWarmupKeepsCreationFailureForSynchronousConsumers()
    {
        RunOnOwner(() =>
        {
            using var fixture = new ExportFixture();
            using var cache = new AssetFixture();
            fixture.Route.Manager.CloseRenderQueues();
            cache.Manager.ScheduleEmptyTextureAsync().WaitAsync(Limit).GetAwaiter().GetResult();
            var load = cache.Wraps[(int)DalamudAsset.Empty4X4]!;
            var error = Assert.ThrowsAny<OperationCanceledException>(() => load.WaitAsync(Limit, CancellationToken.None).GetAwaiter().GetResult());
            Assert.Same(error, Assert.Throws<AggregateException>(() => cache.Manager.Empty4X4).InnerException);
            Assert.Same(load, cache.Manager.GetDalamudTextureWrapAsync(DalamudAsset.Empty4X4));
        });
    }

    [Fact]
    public void PlaceholderWarmupDrainsAnAdmittedTextureDuringUnload()
    {
        RunOnOwner(() =>
        {
            using var fixture = new ExportFixture();
            using var cache = new AssetFixture();
            var operations = typeof(TextureManager).GetField("activeRenderOperations", PrivateInstance)!;
            var gate = (Lock)typeof(DisposeSafety.ScopedFinalizer).GetField("objectsLock", PrivateInstance)!.GetValue(cache.Finalizer)!;
            Task disposal;
            Task<IDalamudTextureWrap> load;
            using (gate.EnterScope())
            {
                // Pause registration of the real WARP texture while disposal takes its snapshot.
                cache.Manager.ScheduleEmptyTextureAsync().WaitAsync(Limit).GetAwaiter().GetResult();
                load = cache.Wraps[(int)DalamudAsset.Empty4X4]!;
                Assert.True(SpinWait.SpinUntil(() => (int)operations.GetValue(fixture.Textures)! == 1, Limit));
                disposal = Task.Run(cache.Dispose);
                Assert.True(cache.Shutdown.WaitHandle.WaitOne(Limit));
                Assert.False(disposal.IsCompleted);
            }

            disposal.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.True(load.IsCompletedSuccessfully);
            Assert.Throws<ObjectDisposedException>(() => load.Result.Handle);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExportCancellationWithoutAnotherFrameHonorsOwnership(bool leaveWrapOpen, bool leaveStreamOpen)
    {
        RunOnOwner(() =>
        {
            using var fixture = new ExportFixture();
            using var cancellation = new CancellationTokenSource();
            var destination = Path.Combine(fixture.Directory.FullName, "capture.png");
            File.WriteAllBytes(destination, [1, 2, 3]);
            var stream = new ExportStream();
            var forStream = fixture.Source();
            var forFile = fixture.Source();
            var forClipboard = fixture.Source();
            var requests = new[]
            {
                fixture.Textures.SaveToStreamAsync(
                    forStream, GUID.GUID_ContainerFormatPng, stream, null, leaveWrapOpen, leaveStreamOpen, cancellation.Token),
                fixture.Textures.SaveToFileAsync(
                    forFile, GUID.GUID_ContainerFormatPng, destination, null, leaveWrapOpen, cancellation.Token),
                fixture.Textures.CopyToClipboardAsync(forClipboard, null, leaveWrapOpen, cancellation.Token),
            };

            Assert.All(requests, task => Assert.False(task.IsCompleted));
            Assert.Equal(destination, Assert.Single(Directory.GetFiles(fixture.Directory.FullName)));
            cancellation.Cancel();
            Assert.All(requests, task => Assert.ThrowsAny<OperationCanceledException>(
                () => task.WaitAsync(Limit, TestContext.Current.CancellationToken).GetAwaiter().GetResult()));
            Assert.Equal(leaveStreamOpen ? 0 : 1, stream.Disposals);
            Assert.Equal(leaveStreamOpen, stream.CanWrite);
            Assert.Equal(destination, Assert.Single(Directory.GetFiles(fixture.Directory.FullName)));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(destination));
            Assert.All(new[] { forStream, forFile, forClipboard }, wrap => wrap.AssertReleased(leaveWrapOpen));
            if (leaveStreamOpen)
                stream.Dispose();
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ExportFileCommitsOnlyAfterSuccessfulEncodingOnWorker(bool queued, bool leaveWrapOpen)
    {
        RunOnOwner(() =>
        {
            using var fixture = new ExportFixture();
            var destination = Path.Combine(fixture.Directory.FullName, "output.png");
            File.WriteAllBytes(destination, [1, 2, 3]);
            File.SetCreationTimeUtc(destination, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var created = File.GetCreationTimeUtc(destination);
            var owner = Thread.CurrentThread;
            var source = fixture.Source();
            var props = new EncodingProperties(() =>
            {
                Assert.NotSame(owner, Thread.CurrentThread);
                Assert.Equal(0, source.Disposals);
                Assert.Equal(2, Directory.GetFiles(fixture.Directory.FullName).Length);
                Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(destination));
            });
            Task Save(Guid format) => fixture.Textures.SaveToFileAsync(source, format, destination, props, leaveWrapOpen);
            Task save;
            if (queued)
            {
                save = Save(GUID.GUID_ContainerFormatPng);
                Assert.False(save.IsCompleted);
                Assert.Single(Directory.GetFiles(fixture.Directory.FullName));
                fixture.Route.Present();
                Assert.False(save.IsCompleted);
                DrainReadbackPolls(fixture.Route.Manager, fixture.RenderLock, save);
            }
            else
            {
                using var scope = fixture.RenderLock.EnterScope();
                save = Save(GUID.GUID_ContainerFormatPng);
            }

            save.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(1, props.Reads);
            source.AssertReleased(leaveWrapOpen);
            var image = File.ReadAllBytes(destination);
            Assert.Equal(created, File.GetCreationTimeUtc(destination));
            Assert.True(image.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71 }));

            source = fixture.Source();
            using (fixture.RenderLock.EnterScope())
                save = Save(Guid.Empty);
            Assert.ThrowsAny<Exception>(() => save.WaitAsync(Limit, TestContext.Current.CancellationToken).GetAwaiter().GetResult());
            Assert.True(save.IsFaulted);
            source.AssertReleased(leaveWrapOpen);
            Assert.Equal(destination, Assert.Single(Directory.GetFiles(fixture.Directory.FullName)));
            Assert.Equal(image, File.ReadAllBytes(destination));
        });
    }

    [Fact]
    public void ExportCancellationAfterEncodingPreservesDestinationAndOtherFiles()
    {
        var write = typeof(TextureManager).GetMethod("WriteImageFile", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action<string, Action<Stream>, Action<string, string, string>, CancellationToken>>();
        using var cancellation = new CancellationTokenSource();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var destination = Path.Combine(directory.FullName, "capture.png");
            var unrelated = destination + ".tmp";
            write(destination, stream => stream.Write([1, 2]), File.Replace, TestContext.Current.CancellationToken);
            File.WriteAllBytes(unrelated, [3, 4]);
            Assert.Throws<OperationCanceledException>(() => write(
                destination,
                stream =>
                {
                    stream.Write([5, 6]);
                    cancellation.Cancel();
                },
                File.Replace,
                cancellation.Token));
            Assert.Equal(2, Directory.GetFiles(directory.FullName).Length);
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(destination));
            Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(unrelated));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExportRecoversTheRenamedOriginalOrRetainsTheBackupIfTheDestinationIsTaken(bool occupied)
    {
        var write = typeof(TextureManager).GetMethod("WriteImageFile", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action<string, Action<Stream>, Action<string, string, string>, CancellationToken>>();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var destination = Path.Combine(directory.FullName, "capture.png");
            File.WriteAllBytes(destination, [1, 2]);
            string? backup = null;
            Assert.Throws<IOException>(() => write(
                destination,
                stream => stream.Write([3, 4]),
                (temporary, target, saved) =>
                {
                    Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(temporary));
                    File.Move(target, saved);
                    backup = saved;
                    if (occupied)
                        File.WriteAllBytes(target, [5, 6]);
                    throw new IOException("ERROR_UNABLE_TO_MOVE_REPLACEMENT_2", unchecked((int)0x80070499));
                },
                TestContext.Current.CancellationToken));
            Assert.NotNull(backup);
            Assert.Equal(occupied ? 2 : 1, Directory.GetFiles(directory.FullName).Length);
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(occupied ? backup : destination));
            if (occupied)
                Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(destination));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExportHoldsFactoryAcrossDisposalAndRejectsLateCodecEnumeration(bool leaveOpen)
    {
        RunOnOwner(() =>
        {
            using var fixture = new ExportFixture();
            var wic = fixture.Textures.Wic;
            var encoders = wic.GetSupportedEncoderInfos();
            var decoders = wic.GetSupportedDecoderInfos();
            Assert.NotEmpty(encoders);
            Assert.NotEmpty(decoders);
            using var pendingEncoder = encoders.GetEnumerator();
            using var pendingDecoder = decoders.GetEnumerator();
            using var pause = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var stream = new ExportStream();
            var source = fixture.Source();
            var props = new EncodingProperties(() =>
            {
                pause.Set();
                Assert.True(resume.Wait(Limit));
                Assert.Equal(0, source.Disposals);
            });

            Task save;
            nint factory = 0;
            var remaining = -1;
            using (fixture.RenderLock.EnterScope())
                save = fixture.Textures.SaveToStreamAsync(source, GUID.GUID_ContainerFormatPng, stream, props, leaveOpen, leaveOpen);
            try
            {
                using var attached = new SceneService<InterfaceManager>(fixture.Route.Manager);
                Assert.True(SpinWait.SpinUntil(() => pause.IsSet || save.IsCompleted, Limit));
                if (save.IsCompleted)
                    save.GetAwaiter().GetResult();
                Assert.True(pause.IsSet);
                // Hold a probe reference so we can count the encoder's lease after service disposal.
                factory = ReadComPointer(wic, "wicFactory");
                Marshal.AddRef(factory);
                // Give the service its own reference to the fixture's borrowed WARP device.
                Marshal.AddRef(ReadComPointer(fixture.Textures, "device"));
                ((IInternalAsyncDisposableService)fixture.Textures).DisposeServiceAsync().WaitAsync(Limit).GetAwaiter().GetResult();
                Marshal.AddRef(factory);
                Assert.Equal(2, Marshal.Release(factory));
                Assert.Throws<ObjectDisposedException>(() => fixture.Textures.Wic);
                Assert.Throws<ObjectDisposedException>(() => pendingEncoder.MoveNext());
                Assert.Throws<ObjectDisposedException>(() => pendingDecoder.MoveNext());
                Assert.Throws<ObjectDisposedException>(() => wic.GetSupportedEncoderInfos().First());
                Assert.Throws<ObjectDisposedException>(() => wic.GetSupportedDecoderInfos().First());
            }
            finally
            {
                using var removed = new SceneService<TextureManager>();
                resume.Set();
                try
                {
                    save.WaitAsync(Limit).GetAwaiter().GetResult();
                }
                finally
                {
                    if (factory != 0)
                        remaining = Marshal.Release(factory);
                }
            }

            Assert.Equal(0, remaining);
            Assert.Equal(leaveOpen ? 0 : 1, stream.Disposals);
            Assert.Equal(leaveOpen, stream.CanWrite);
            Assert.True(stream.ToArray().Length > 8);
            source.AssertReleased(leaveOpen);
            if (leaveOpen)
                stream.Dispose();
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ExportClipboardUsesOneSourceUntilStaDispatch(bool convert, bool leaveWrapOpen)
    {
        RunOnOwner(() =>
        {
            using var fixture = new ExportFixture();
            using var serviceStop = new CancellationTokenSource();
            var sta = (StaThreadService)RuntimeHelpers.GetUninitializedObject(typeof(StaThreadService));
            var scheduler = new RejectClipboardScheduler();
            SetField(sta, "cancellationTokenSource", serviceStop);
            SetField(sta, "taskFactory", new TaskFactory(scheduler));
            using var service = new SceneService<StaThreadService>(sta);
            using var red = fixture.Textures.NoThrottleCreateFromRaw(
                new RawImageSpecification(1, 1, (int)DXGI_FORMAT.DXGI_FORMAT_R8_UNORM), [0x40]);
            var source = convert ? new ExportTexture(red) : fixture.Source();
            Task copy;
            using (fixture.RenderLock.EnterScope())
                copy = fixture.Textures.CopyToClipboardAsync(source, "texture", leaveWrapOpen);
            Assert.Throws<TaskSchedulerException>(() => copy.WaitAsync(Limit, TestContext.Current.CancellationToken).GetAwaiter().GetResult());
            Assert.Equal(1, scheduler.Attempts);
            source.AssertReleased(leaveWrapOpen);
        });
    }

    [Fact]
    public async Task ExportStaTaskCanRunOnTheOnlyWake()
    {
        var scheduler = new ThreadBoundTaskScheduler();
        var wake = new Thread(scheduler.Run) { IsBackground = true };
        wake.SetApartmentState(ApartmentState.STA);
        scheduler.BoundThread = wake;
        scheduler.TaskQueued += () =>
        {
            wake.Start();
            Assert.True(wake.Join(Limit));
        };

        var task = new TaskFactory(scheduler).StartNew(() => Thread.CurrentThread);
        Assert.True(task.IsCompletedSuccessfully);
        Assert.Same(wake, await task);
    }

    [Fact]
    public async Task ExportStaShutdownCancelsPendingAndLateWorkWithoutAnotherWake()
    {
        using var stop = new CancellationTokenSource();
        using var close = new ManualResetEventSlim();
        using var registration = stop.Token.Register(close.Set);
        var sta = (StaThreadService)RuntimeHelpers.GetUninitializedObject(typeof(StaThreadService));
        var scheduler = new ThreadBoundTaskScheduler();
        var owner = new Thread(() =>
        {
            if (close.Wait(Limit))
                scheduler.Run();
        }) { IsBackground = true };
        owner.SetApartmentState(ApartmentState.STA);
        scheduler.BoundThread = owner;
        SetField(sta, "thread", owner);
        SetField(sta, "messageReceiverHwndTask", new TaskCompletionSource<HWND>());
        SetField(sta, "cancellationTokenSource", stop);
        SetField(sta, "taskFactory", new TaskFactory(scheduler));
        var queued = 0;
        scheduler.TaskQueued += () => ++queued;
        owner.Start();
        var pending = sta.Run(() => Assert.Fail("Unexpected clipboard submission."), TestContext.Current.CancellationToken);
        ((IInternalDisposableService)sta).DisposeService();
        var late = sta.Run(() => Assert.Fail("Unexpected late clipboard submission."), TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Limit, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => late.WaitAsync(Limit, TestContext.Current.CancellationToken));
        Assert.Equal(1, queued);
    }

    private sealed class AssetFixture : IDisposable
    {
        private static readonly int SlotCount = (int)Enum.GetValues<DalamudAsset>().Max() + 1;

        public AssetFixture()
        {
            var lifetime = this.Finalizer.Add(new CancellationTokenSource());
            this.Shutdown = lifetime.Token;
            SetField(this.Manager, "cancellationTokenSource", lifetime);
            SetField(this.Manager, "scopedFinalizer", this.Finalizer);
            SetField(this.Manager, "fileStreams", this.Files);
            SetField(this.Manager, "textureWraps", this.Wraps);
        }

        public DalamudAssetManager Manager { get; } = (DalamudAssetManager)RuntimeHelpers.GetUninitializedObject(typeof(DalamudAssetManager));

        public DisposeSafety.ScopedFinalizer Finalizer { get; } = new();

        public CancellationToken Shutdown { get; }

        public Task<FileStream>?[] Files { get; } = new Task<FileStream>?[SlotCount];

        public Task<IDalamudTextureWrap>?[] Wraps { get; } = new Task<IDalamudTextureWrap>?[SlotCount];

        public void Dispose() => ((IInternalDisposableService)this.Manager).DisposeService();
    }

    private sealed class ExportFixture : IDisposable
    {
        private readonly GameTargetFixture target = new();
        private readonly ViewportTextureFixture textures;
        private readonly TextureManager.WicManager wic;

        public ExportFixture()
        {
            this.Route = new(this.target);
            this.textures = new(this.target.Device, this.Route.Manager);
            this.wic = new(this.Textures);
            SetField(this.Textures, "wicManager", this.wic);
        }

        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory();

        public TextureManager Textures => this.textures.Textures;

        public GameRouteFixture Route { get; }

        public Lock RenderLock => (Lock)typeof(InterfaceManager).GetField("renderDalamudLock", PrivateInstance)!.GetValue(this.Route.Manager)!;

        public ExportTexture Source() => new(this.textures.CreateSource());

        public void Dispose()
        {
            this.wic.Dispose();
            this.textures.Dispose();
            this.Route.Dispose();
            this.target.Dispose();
            this.Directory.Delete(true);
        }
    }

    private sealed class ExportTexture(IDalamudTextureWrap source) : ForwardingTextureWrap
    {
        private readonly int initialReferences = CountReferences(source);
        private int shares;

        public int Disposals { get; private set; }

        public override IDalamudTextureWrap CreateWrapSharingLowLevelResource()
        {
            ++this.shares;
            return source.CreateWrapSharingLowLevelResource();
        }

        public void AssertReleased(bool leaveOpen)
        {
            Assert.Equal(1, this.shares);
            Assert.Equal(leaveOpen ? 0 : 1, this.Disposals);
            Assert.Equal(this.initialReferences, CountReferences(source));
        }

        protected override bool TryGetWrap(out IDalamudTextureWrap wrap) => throw new InvalidOperationException("Use the retained source.");

        protected override void Dispose(bool disposing) => ++this.Disposals;

        private static int CountReferences(IDalamudTextureWrap wrap)
        {
            var view = (nint)wrap.Handle.Handle;
            Marshal.AddRef(view);
            return Marshal.Release(view);
        }
    }

    private sealed class ExportStream : MemoryStream
    {
        public int Disposals { get; private set; }

        protected override void Dispose(bool disposing)
        {
            ++this.Disposals;
            base.Dispose(disposing);
        }
    }

    private sealed class EncodingProperties(Action onEncode) : Dictionary<string, object>, IReadOnlyDictionary<string, object>
    {
        public int Reads { get; private set; }

        IEnumerator<KeyValuePair<string, object>> IEnumerable<KeyValuePair<string, object>>.GetEnumerator()
        {
            ++this.Reads;
            onEncode();
            return this.GetEnumerator();
        }
    }

    // Never allow the real clipboard setter to run on a test machine.
    private sealed class RejectClipboardScheduler : TaskScheduler
    {
        public int Attempts { get; private set; }

        protected override IEnumerable<Task> GetScheduledTasks() => [];

        protected override void QueueTask(Task task)
        {
            ++this.Attempts;
            throw new InvalidOperationException("Isolated clipboard.");
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
    }
}
