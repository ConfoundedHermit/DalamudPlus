using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Game;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.Internal.SharedImmediateTextures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Services;
using Dalamud.Storage.Assets;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Lumina.Data.Files;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstPreviewChecksTheRetainedViewWhenTheOwnerChanges(bool replaceBeforeAcquisition)
    {
        RunOnOwner(() =>
        {
            using var backend = new BackendFixture();
            using var fixture = new InterfaceShutdownTests.ShutdownFixture();
            fixture.PrepareServiceDisposal(() => { });
            using var scene = new SceneService<InterfaceManager>(fixture.Manager);
            using var textures = new ViewportTextureFixture(ReadComPointer(backend.Backend.Renderer, "device"), fixture.Manager);
            var original = textures.CreateSource();
            var replacement = textures.CreateSource();
            var fallback = textures.CreateSource();
            var assets = (DalamudAssetManager)RuntimeHelpers.GetUninitializedObject(typeof(DalamudAssetManager));
            var slots = new Task<IDalamudTextureWrap>?[(int)DalamudAsset.Empty4X4 + 1];
            slots[(int)DalamudAsset.Empty4X4] = Task.FromResult(fallback);
            SetField(assets, "textureWraps", slots);
            using var cache = new SceneService<DalamudAssetManager>(assets);

            var manager = textures.Textures;
            SetField(manager, "dalamudConfiguration", new DalamudConfiguration { UseTexturePluginTracking = true });
            var owner = new PreviewSource(original);
            manager.Blame(owner, null);
            var tag = Assert.Single(manager.BlameTracker.Entries);
            if (replaceBeforeAcquisition)
                owner.Current = replacement;
            else
                owner.OnShare = () => ((IDeferredDisposable)original).RealDispose();

            // Either the original owner releases its last view during acquisition, or the
            // captured view belongs to a different generation and must never be displayed.
            var preview = tag.Handle;
            Assert.Equal(1, owner.Shares);
            if (replaceBeforeAcquisition)
            {
                Assert.Equal(fallback.Handle, preview);
                Assert.Null(tag.TrySharePreview());
                Assert.Equal(nint.Zero, ReadComPointer(tag, "srvDebugPreview"));
            }
            else
            {
                Assert.Throws<ObjectDisposedException>(() => original.Handle);
                Assert.Equal((nint)preview.Handle, ReadComPointer(tag, "srvDebugPreview"));
                Assert.Equal(preview, tag.Handle);
                Assert.Equal(1, owner.Shares);
            }

            manager.BlameTracker.Close();
            fixture.BindDetour<Action>("DisposeInterfaceResources")();
            GC.KeepAlive(owner);
        });
    }

    [Fact]
    public void TrackedCopyStillProvidesThePreviewAfterTheOriginalRetires()
    {
        RunOnOwner(() =>
        {
            using var backend = new BackendFixture();
            using var fixture = new InterfaceShutdownTests.ShutdownFixture();
            fixture.PrepareServiceDisposal(() => { });
            using var scene = new SceneService<InterfaceManager>(fixture.Manager);
            using var textures = new ViewportTextureFixture(ReadComPointer(backend.Backend.Renderer, "device"), fixture.Manager);
            var manager = textures.Textures;
            SetField(manager, "dalamudConfiguration", new DalamudConfiguration { UseTexturePluginTracking = true });
            var original = textures.CreateSource();
            var tag = Assert.Single(manager.BlameTracker.Entries);
            var copy = original.CreateWrapSharingLowLevelResource();
            var capture = fixture.BindDetour<Action>("PostImGuiCopy");
            original.Dispose();
            capture();
            capture();
            Assert.Throws<ObjectDisposedException>(() => original.Handle);
            Assert.Equal(copy.Handle, tag.Handle);
            var export = tag.TrySharePreview();
            Assert.NotNull(export);
            Assert.Equal(copy.Handle, export.Handle);

            copy.Dispose();
            manager.BlameTracker.Update(long.MaxValue);
            capture();
            capture();
            Assert.Throws<ObjectDisposedException>(() => copy.Handle);
            Assert.False(export.Handle.IsNull);
            Assert.Null(tag.TrySharePreview());
            export.Dispose();
            fixture.BindDetour<Action>("DisposeInterfaceResources")();
            Assert.Throws<ObjectDisposedException>(() => export.Handle);
        });
    }

    [Fact]
    public void ExpiredPreviewRetiresOnceAndShutdownDrainsItsReplacementWithoutAnotherTick()
    {
        RunOnOwner(() =>
        {
            using var backend = new BackendFixture();
            var device = ReadComPointer(backend.Backend.Renderer, "device");
            using var fixture = new InterfaceShutdownTests.ShutdownFixture();
            fixture.PrepareServiceDisposal(() => { });
            using var scene = new SceneService<InterfaceManager>(fixture.Manager);
            using var textures = new ViewportTextureFixture(device, fixture.Manager);
            var manager = textures.Textures;
            var config = new DalamudConfiguration { UseTexturePluginTracking = true };
            SetField(manager, "dalamudConfiguration", config);
            var source = textures.CreateSource();
            var tag = Assert.Single(manager.BlameTracker.Entries);
            Assert.Same(tag, manager.GetBlame(source));
            config.UseTexturePluginTracking = false;
            Assert.Null(manager.GetBlame(textures.CreateSource()));

            // Identical D3D views may share an address. Give the old view its own release counter.
            using var old = new BackendConstructionTests.NativeComObject(3);
            PointerWriter(tag.GetType(), "srvDebugPreview")(tag, old.Address);
            var pending = (ConcurrentQueue<InterfaceManager.Retirement>)fixture.GetField("pendingRetireQueue")!;
            var now = Environment.TickCount64;
            Assert.Equal(old.Address, (nint)tag.Handle.Handle);
            manager.BlameTracker.Update(now);
            Assert.Empty(pending);

            SetField(tag, "srvDebugPreviewExpiryTick", 0L);
            var update = typeof(TextureManager).GetMethod("BlameTrackerUpdate", PrivateInstance)!
                .CreateDelegate<Action<IFramework>>(manager);
            update(null!);
            update(null!);
            Assert.Single(pending);
            Assert.Equal(nint.Zero, ReadComPointer(tag, "srvDebugPreview"));
            var replacement = (nint)tag.Handle.Handle;
            Assert.NotEqual(nint.Zero, replacement);
            var capture = fixture.BindDetour<Action>("PostImGuiCopy");
            capture();
            Assert.Equal(0, old.ReleaseCalls);
            capture();
            Assert.Equal(1, old.ReleaseCalls);
            Assert.Equal(replacement, ReadComPointer(tag, "srvDebugPreview"));

            // Retain a probe on the replacement and give the service its own device reference.
            var references = Marshal.AddRef(replacement);
            try
            {
                Marshal.AddRef(device);
                ((IInternalAsyncDisposableService)manager).DisposeServiceAsync().WaitAsync(Limit).GetAwaiter().GetResult();
                Assert.Empty(manager.BlameTracker.Entries);
                Assert.Equal(nint.Zero, ReadComPointer(tag, "srvDebugPreview"));
                Assert.Single(pending);
                fixture.BindDetour<Action>("DisposeInterfaceResources")();
                Assert.Empty(pending);
                Assert.Equal(1, old.ReleaseCalls);
                Marshal.AddRef(replacement);
                Assert.Equal(references - 1, Marshal.Release(replacement));
            }
            finally
            {
                Marshal.Release(replacement);
            }
        });
    }

    [Fact]
    public void ShutdownDrainsEachPendingSharedTextureLookupInOrderWithoutAnotherCapture()
    {
        RunOnOwner(() =>
        {
            using var fixture = new InterfaceShutdownTests.ShutdownFixture();
            fixture.PrepareServiceDisposal(() => { });
            using var scene = new SceneService<InterfaceManager>(fixture.Manager);
            using var loader = new DynamicPriorityQueueLoader(0);
            using var textures = UseTextureLoader(loader);
            var pending = (ConcurrentQueue<InterfaceManager.Retirement>)fixture.GetField("pendingRetireQueue")!;
            var shared = FileSystemSharedImmediateTexture.CreatePlaceholder("pending.png");
            var once = FileSystemSharedImmediateTexture.CreatePlaceholder("once.png");
            var records = CaptureOptionalWork(DetailGroup.Retirement, () =>
            {
                Assert.Null(shared.PublicUseInstance.GetWrapOrDefault());
                Assert.Null(once.PublicUseInstance.GetWrapOrDefault());
                Assert.Null(shared.PublicUseInstance.GetWrapOrDefault());
                var batch = pending.ToArray();
                Assert.Equal(3, batch.Length);
                Assert.Same(batch[0].Callback, batch[2].Callback);
                Assert.NotSame(batch[0].Callback, batch[1].Callback);
                fixture.BindDetour<Action>("PostImGuiCopy")();

                Assert.Null(shared.PublicUseInstance.GetWrapOrDefault());
                Assert.Same(batch[0].Callback, Assert.Single(pending).Callback);
                Assert.Equal(4, shared.RefCountForDebug);
                Assert.Equal(2, once.RefCountForDebug);
                Assert.Equal(3, shared.ReleaseSelfReference(true));
                Assert.Equal(1, once.ReleaseSelfReference(true));
                var load = shared.UnderlyingWrap!;
                var singleLoad = once.UnderlyingWrap!;
                Assert.False(load.IsCompleted || singleLoad.IsCompleted);

                fixture.BindDetour<Action>("DisposeInterfaceResources")();
                Assert.Empty(pending);
                Assert.Equal(0, shared.RefCountForDebug);
                Assert.Equal(0, once.RefCountForDebug);
                Assert.True(load.IsCanceled && singleLoad.IsCanceled);
                Assert.Null(shared.UnderlyingWrap);
                Assert.Null(once.UnderlyingWrap);
            });

            var requests = records.Where(r => r.Phase == DetailPhase.RetireRequest).Select(r => r.Id).ToArray();
            Assert.Equal(4, requests.Distinct().Count());
            Assert.Equal(requests.Take(3), records.Where(r => r.Phase == DetailPhase.RetirePromotion).Select(r => r.Link));
            Assert.Equal(requests, records.Where(r => r.Phase == DetailPhase.RetireAction).Select(r => r.Link));

            // After closure only the self-reference survives the lookup.
            Assert.Null(shared.PublicUseInstance.GetWrapOrDefault());
            Assert.Empty(pending);
            Assert.Equal(1, shared.RefCountForDebug);
            Assert.Equal(0, shared.ReleaseSelfReference(true));
        });
    }

    [Fact]
    public void SharedTextureOwnersRegisterOnceAndSkipTheLockOnRepeatedLookups()
    {
        RunOnOwner(() =>
        {
            using var backend = new BackendFixture();
            using var fixture = new InterfaceShutdownTests.ShutdownFixture();
            using var textures = new ViewportTextureFixture(ReadComPointer(backend.Backend.Renderer, "device"), fixture.Manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            var manager = textures.Textures;
            var config = new DalamudConfiguration { UseTexturePluginTracking = false };
            SetField(manager, "dynamicPriorityTextureLoader", loader);
            SetField(manager, "dalamudConfiguration", config);
            var source = textures.CreateSource();
            var shared = new ControlledSharedTexture();
            var first = CreateTextureOwner();
            var second = CreateTextureOwner();
            var late = CreateTextureOwner();
            using var start = new Barrier(2);
            Task.WhenAll(Task.Run(Register), Task.Run(Register)).WaitAsync(Limit).GetAwaiter().GetResult();

            // A hit must finish even while another thread holds the registration lock.
            using (shared.OwnerLock.EnterScope())
            {
                var bytes = Task.Run(() =>
                {
                    shared.PublicUseInstance.AddOwnerPlugin(first);
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < 1024; i++)
                        shared.PublicUseInstance.AddOwnerPlugin(first);
                    return GC.GetAllocatedBytesForCurrentThread() - before;
                }).WaitAsync(Limit).GetAwaiter().GetResult();
                Assert.Equal(0, bytes);
            }

            var load = shared.BeginLoad();
            shared.AddOwnerPlugin(second);
            config.UseTexturePluginTracking = true;
            load.SetResult(source);
            shared.WaitForAttribution();
            var tag = Assert.Single(manager.BlameTracker.Entries);
            Assert.Equal([first, second], tag.OwnerPlugins);

            config.UseTexturePluginTracking = false;
            shared.AddOwnerPlugin(CreateTextureOwner());
            shared.WaitForAttribution();
            config.UseTexturePluginTracking = true;
            shared.AddOwnerPlugin(first);
            shared.AddOwnerPlugin(late);
            shared.WaitForAttribution();
            Assert.Equal([first, second, late], tag.OwnerPlugins);
            Assert.Equal(0, shared.Release());
            Assert.True(SpinWait.SpinUntil(() => tag.IsReleased, Limit));

            void Register()
            {
                Assert.True(start.SignalAndWait(Limit));
                shared.PublicUseInstance.AddOwnerPlugin(first);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedTextureOwnersSurviveFailedAndCanceledLoads(bool cancel)
    {
        RunOnOwner(() =>
        {
            using var loader = new DynamicPriorityQueueLoader(1);
            using var service = UseTextureLoader(loader);
            SetField(Service<TextureManager>.Get(), "dalamudConfiguration", new DalamudConfiguration { UseTexturePluginTracking = true });
            var shared = new ControlledSharedTexture();
            shared.AddOwnerPlugin(CreateTextureOwner());
            var load = shared.BeginLoad();
            shared.AddOwnerPlugin(CreateTextureOwner());
            if (cancel)
                load.SetCanceled();
            else
                load.SetException(new IOException());
            shared.WaitForAttribution();
            Assert.True(cancel ? shared.UnderlyingWrap!.IsCanceled : shared.UnderlyingWrap!.IsFaulted);
            Assert.Equal(0, shared.Release());

            var next = new LoadedTextureWrap(2);
            shared.BeginLoad().SetResult(next);
            shared.WaitForAttribution();
            Assert.Equal(2, next.HandleReads);
            Assert.Equal(0, shared.Release());
            next.Released.Task.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(1, next.Disposals);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedTextureReleaseAndRevivalDoNotRedirectAttribution(bool releaseDuringTracking)
    {
        RunOnOwner(() =>
        {
            using var loader = new DynamicPriorityQueueLoader(2);
            using var service = UseTextureLoader(loader);
            SetField(Service<TextureManager>.Get(), "dalamudConfiguration", new DalamudConfiguration { UseTexturePluginTracking = true });
            using var entered = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var resumed = false;
            var original = new LoadedTextureWrap(1)
            {
                OnHandle = () =>
                {
                    entered.Set();
                    resumed = resume.Wait(Limit);
                },
            };
            var replacement = new LoadedTextureWrap(2);
            var shared = new ControlledSharedTexture();
            shared.AddOwnerPlugin(CreateTextureOwner());
            var load = shared.BeginLoad();
            try
            {
                if (releaseDuringTracking)
                {
                    load.SetResult(original);
                    Assert.True(entered.Wait(Limit));
                }

                // Both registration and final release must progress while Blame is inside Handle.
                shared.AddOwnerPlugin(CreateTextureOwner());
                Assert.Equal(0, shared.Release());
                Assert.Null(shared.UnderlyingWrap);
                shared.BeginLoad().SetResult(replacement);
                shared.WaitForAttribution();
                Assert.Equal(2, replacement.HandleReads);
                Assert.Equal(0, original.Disposals);
            }
            finally
            {
                resume.Set();
                load.TrySetResult(original);
            }

            original.Released.Task.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(releaseDuringTracking, resumed);
            Assert.Equal(releaseDuringTracking ? 1 : 0, original.HandleReads);
            Assert.Equal(1, original.Disposals);
            Assert.Equal(2, replacement.HandleReads);
            Assert.Equal(0, replacement.Disposals);
            Assert.Equal(0, shared.Release());
            replacement.Released.Task.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(1, replacement.Disposals);
        });
    }

    [Fact]
    public void LastSharedTextureRentReleasesALoadedTextureWithoutAnotherTick()
    {
        RunOnOwner(() =>
        {
            var token = TestContext.Current.CancellationToken;
            using var loader = new DynamicPriorityQueueLoader(1);
            using var service = UseTextureLoader(loader);
            var shared = new LoadedSharedTexture();
            var rented = shared.PublicUseInstance.RentAsync(token).WaitAsync(Limit, token).GetAwaiter().GetResult();
            var loaded = Assert.IsType<LoadedTextureWrap>(shared.UnderlyingWrap!.GetAwaiter().GetResult());
            var scheduler = new ThreadBoundTaskScheduler(Thread.CurrentThread);
            var release = new TaskFactory(scheduler).StartNew(rented.Dispose, token);
            scheduler.Run();
            release.GetAwaiter().GetResult();
            Assert.Equal(0, shared.RefCountForDebug);
            Assert.Null(shared.UnderlyingWrap);
            loaded.Released.Task.WaitAsync(Limit, token).GetAwaiter().GetResult();
        });
    }

    [Fact]
    public void SharedTextureRentReleasesEachWaiterWithoutAnotherTick()
    {
        RunOnOwner(() =>
        {
            var token = TestContext.Current.CancellationToken;
            using var caller = new CancellationTokenSource();
            using var loader = new DynamicPriorityQueueLoader(0);
            using var service = UseTextureLoader(loader);
            var shared = FileSystemSharedImmediateTexture.CreatePlaceholder("pending.png");
            var scheduler = new ThreadBoundTaskScheduler(Thread.CurrentThread);
            var start = new TaskFactory(scheduler).StartNew(
                () => (shared.PublicUseInstance.RentAsync(caller.Token), shared.PublicUseInstance.RentAsync()),
                token);
            scheduler.Run();
            var (first, second) = start.GetAwaiter().GetResult();
            Assert.False(first.IsCompleted || second.IsCompleted);
            Assert.Equal(2, shared.RefCountForDebug);
            var load = shared.UnderlyingWrap!;

            // No more ticks. Canceling one renter must leave the other attached to the same pending load.
            Task.Run(caller.Cancel, token).WaitAsync(Limit, token).GetAwaiter().GetResult();
            Assert.ThrowsAny<OperationCanceledException>(() => first.WaitAsync(Limit, token).GetAwaiter().GetResult());
            Assert.Equal(1, shared.RefCountForDebug);
            Assert.Same(load, shared.UnderlyingWrap);
            Assert.False(load.IsCompleted || second.IsCompleted);

            Task.Run(loader.Dispose, token).WaitAsync(Limit, token).GetAwaiter().GetResult();
            Assert.ThrowsAny<OperationCanceledException>(() => second.WaitAsync(Limit, token).GetAwaiter().GetResult());
            Assert.True(load.IsCanceled);
            Assert.Equal(0, shared.RefCountForDebug);
            Assert.Null(shared.UnderlyingWrap);
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void PluginTextureCreationCancelsWithoutAnotherTick(bool managerReady, bool cancelCaller)
    {
        RunOnOwner(() =>
        {
            var testToken = TestContext.Current.CancellationToken;
            using var caller = new CancellationTokenSource();
            var token = caller.Token;
            var ready = new TaskCompletionSource<TextureManager>(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = (TextureManagerPluginScoped)RuntimeHelpers.GetUninitializedObject(typeof(TextureManagerPluginScoped));
            SetField(provider, "managerTaskNullable", ready.Task);

            // With a ready manager, hold requests in the loader and at STA service readiness.
            using var loader = new DynamicPriorityQueueLoader(0);
            using var sta = new SceneService<StaThreadService>();
            if (managerReady)
            {
                var manager = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
                GC.SuppressFinalize(manager);
                SetField(manager, "dynamicPriorityTextureLoader", loader);
                ready.SetResult(manager);
            }

            using var image = new ExportStream();
            using var raw = new ExportStream();
            using var borrowedImage = new ExportStream();
            using var borrowedRaw = new ExportStream();
            var scheduler = new ThreadBoundTaskScheduler(Thread.CurrentThread);
            var start = new TaskFactory(scheduler).StartNew<Task[]>(
                () =>
                [
                    provider.CreateFromImageAsync(image, cancellationToken: token),
                    provider.CreateFromRawAsync(default, raw, cancellationToken: token),
                    provider.CreateFromImageAsync(borrowedImage, leaveOpen: true, cancellationToken: token),
                    provider.CreateFromRawAsync(default, borrowedRaw, leaveOpen: true, cancellationToken: token),
                    provider.CreateFromImageAsync(ReadOnlyMemory<byte>.Empty, cancellationToken: token),
                    provider.CreateFromRawAsync(default, ReadOnlyMemory<byte>.Empty, cancellationToken: token),
                    provider.CreateFromTexFileAsync(new TexFile(), cancellationToken: token),
                    provider.CreateFromClipboardAsync(cancellationToken: token),
                ],
                testToken);
            scheduler.Run();
            var requests = start.GetAwaiter().GetResult();
            Assert.All(requests, request => Assert.False(request.IsCompleted, request.Exception?.ToString()));
            Assert.True(image.CanRead && raw.CanRead);

            // A cancellation on the bound thread could inline a captured continuation.
            var cancel = Task.Run(cancelCaller ? caller.Cancel : ready.SetCanceled, testToken);
            cancel.WaitAsync(Limit, testToken).GetAwaiter().GetResult();
            Assert.ThrowsAny<OperationCanceledException>(() => Task.WhenAll(requests).WaitAsync(Limit, testToken).GetAwaiter().GetResult());
            Assert.All(requests, request => Assert.True(request.IsCanceled));
            Assert.Equal(1, image.Disposals);
            Assert.Equal(1, raw.Disposals);
            Assert.Equal(0, borrowedImage.Disposals);
            Assert.Equal(0, borrowedRaw.Disposals);
            Assert.True(borrowedImage.CanRead && borrowedRaw.CanRead);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PluginStreamOwnershipSurvivesManagerFailureAndLoaderShutdown(bool leaveOpen)
    {
        var provider = (TextureManagerPluginScoped)RuntimeHelpers.GetUninitializedObject(typeof(TextureManagerPluginScoped));
        var failure = new InvalidOperationException("Texture manager failed to start.");
        SetField(provider, "managerTaskNullable", Task.FromException<TextureManager>(failure));
        await CheckFailure<InvalidOperationException>(failure);

        var manager = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
        GC.SuppressFinalize(manager);
        SetField(provider, "managerTaskNullable", Task.FromResult(manager));
        await CheckFailure<ObjectDisposedException>();

        var loader = new DynamicPriorityQueueLoader(1);
        loader.Dispose();
        SetField(manager, "dynamicPriorityTextureLoader", loader);
        await CheckFailure<ObjectDisposedException>();

        async Task CheckFailure<T>(Exception? expected = null) where T : Exception
        {
            var token = TestContext.Current.CancellationToken;
            using var image = new ExportStream();
            using var raw = new ExportStream();
            var imageError = await Assert.ThrowsAsync<T>(() => provider.CreateFromImageAsync(image, leaveOpen, cancellationToken: token));
            var rawError = await Assert.ThrowsAsync<T>(() => provider.CreateFromRawAsync(default, raw, leaveOpen, cancellationToken: token));
            if (expected is not null)
            {
                Assert.Same(expected, imageError);
                Assert.Same(expected, rawError);
            }

            Assert.Equal(leaveOpen ? 0 : 1, image.Disposals);
            Assert.Equal(leaveOpen ? 0 : 1, raw.Disposals);
            Assert.Equal(leaveOpen, image.CanRead);
            Assert.Equal(leaveOpen, raw.CanRead);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PluginTextureRequestsSettleWithoutAnotherTickOrPresent(bool waitingForManager, bool cancelCaller)
    {
        RunOnOwner(() =>
        {
            var testToken = TestContext.Current.CancellationToken;
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            route.BeforeNative += events.Dispatch;
            route.Present();
            Assert.True(events.Admission.IsActive);
            route.BeforeNative -= events.Dispatch;

            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            var manager = textures.Textures;
            SetField(manager, "dynamicPriorityTextureLoader", loader);
            var before = (ConcurrentQueue<Action>)typeof(InterfaceManager).GetField("runBeforeImGuiRender", PrivateInstance)!.GetValue(route.Manager)!;
            var after = (ConcurrentQueue<Action>)typeof(InterfaceManager).GetField("runAfterImGuiRender", PrivateInstance)!.GetValue(route.Manager)!;
            var framework = (Framework)RuntimeHelpers.GetUninitializedObject(typeof(Framework));
            var scheduler = new ThreadBoundTaskScheduler(Thread.CurrentThread);
            using var destroyed = new CancellationTokenSource();
            SetField(framework, "frameworkDestroy", destroyed);
            SetField(framework, "frameworkDestroyed", destroyed);
            SetField(framework, "frameworkThreadTaskScheduler", scheduler);
            SetField(framework, "<FrameworkThreadTaskFactory>k__BackingField", new TaskFactory(
                destroyed.Token, TaskCreationOptions.None, TaskContinuationOptions.None, scheduler));
            using var frameworkService = new SceneService<Framework>(framework);

            using var caller = new CancellationTokenSource();
            using var unload = new CancellationTokenSource();
            using var stop = unload.Token.Register(route.Manager.CloseRenderQueues);
            var token = caller.Token;
            var provider = (TextureManagerPluginScoped)RuntimeHelpers.GetUninitializedObject(typeof(TextureManagerPluginScoped));
            var observe = typeof(TextureManagerPluginScoped).GetMethod("ObserveManagerAsync", PrivateInstance)!
                .CreateDelegate<Func<Task<TextureManager>, CancellationToken, Task<TextureManager>>>(provider);
            var ready = new TaskCompletionSource<TextureManager>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!waitingForManager)
                ready.SetResult(manager);

            var inputs = Enumerable.Range(0, 6).Select(_ =>
            {
                var view = (nint)textures.CreateSource().Handle.Handle;
                Marshal.AddRef(view);
                return new ReadbackSource(view);
            }).ToArray();
            // Cleanup failures before loader handoff must preserve the original cancellation.
            if (waitingForManager)
                inputs[0].ThrowOnDispose = true;
            var destination = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            var stream = new ExportStream();
            var format = GUID.GUID_ContainerFormatPng;
            // These captures reach both presentation queues on the last tick. The plugin's
            // capture below will still be waiting for its own tick when the event is missed.
            using var interfaceService = new SceneService<InterfaceManager>(route.Manager);
            var viewport = ImGui.GetMainViewport().ID;
            var beforeCopy = manager.CreateFromImGuiViewportAsync(new() { ViewportId = viewport, TakeBeforeImGuiRender = true }, null);
            var afterCopy = manager.CreateFromImGuiViewportAsync(new() { ViewportId = viewport }, null);
            Task[] requests = [];
            var start = framework.Run(
                () =>
                {
                    Assert.Same(scheduler, TaskScheduler.Current);
                    SetField(provider, "managerTaskNullable", observe(ready.Task, unload.Token));
                    requests =
                    [
                        provider.CreateFromExistingTextureAsync(inputs[0], cancellationToken: token),
                        provider.GetRawImageAsync(inputs[1], cancellationToken: token),
                        provider.GetAllRawImagesAsync(inputs[2], cancellationToken: token),
                        provider.SaveToStreamAsync(inputs[3], format, stream, cancellationToken: token),
                        provider.SaveToFileAsync(inputs[4], format, destination, cancellationToken: token),
                        provider.CopyToClipboardAsync(inputs[5], cancellationToken: token),
                        provider.CreateFromImGuiViewportAsync(new() { ViewportId = viewport, AutoUpdate = true }, cancellationToken: token),
                    ];
                },
                testToken);
            scheduler.Run();
            start.GetAwaiter().GetResult();
            // Stop pumping the scheduler here.
            if (!waitingForManager)
            {
                WaitForConversionHandoff(route.Manager, requests[0]);
                Assert.True(SpinWait.SpinUntil(() => before.Count == 6 || requests.Any(t => t.IsCompleted), Limit));
            }
            Assert.All(requests, task => Assert.False(task.IsCompleted, task.Exception?.ToString()));
            var calls = 0;
            var early = route.Manager.RunBeforeImGuiRender(() => ++calls, testToken);
            var late = route.Manager.RunAfterImGuiRender(() => ++calls, testToken);
            route.Present();
            Assert.Equal(ReShadeEventAdmission.Failure.Missing, events.Admission.LastStrike);
            Assert.Equal(0, calls);
            Assert.False(beforeCopy.IsCompleted || afterCopy.IsCompleted);
            Assert.Equal(waitingForManager ? 2 : 7, before.Count);
            Assert.Equal(2, after.Count);

            var cancel = Task.Run(cancelCaller ? caller.Cancel : unload.Cancel, testToken);
            cancel.WaitAsync(Limit, testToken).GetAwaiter().GetResult();
            if (!cancelCaller)
                StopService();
            Assert.ThrowsAny<OperationCanceledException>(() => Task.WhenAll(requests).WaitAsync(Limit, testToken).GetAwaiter().GetResult());
            Assert.All(requests, task => Assert.True(task.IsCanceled));
            if (cancelCaller)
            {
                Assert.False(early.IsCompleted || late.IsCompleted);
                Assert.False(beforeCopy.IsCompleted || afterCopy.IsCompleted);
                unload.Cancel();
                StopService();
            }

            Assert.True(early.IsCanceled && late.IsCanceled);
            Assert.True(beforeCopy.IsCanceled && afterCopy.IsCanceled);
            Assert.All(inputs, input =>
            {
                Assert.Equal(1, input.Disposals);
                Assert.Equal(1, Assert.Single(input.Shares).Disposals);
            });
            Assert.Equal(1, stream.Disposals);
            Assert.False(File.Exists(destination));
            Assert.Throws<ObjectDisposedException>(() => manager.DynamicPriorityTextureLoader);
            Assert.Throws<ObjectDisposedException>(() => manager.SimpleDrawer);
            foreach (var stale in before.Concat(after))
                stale();
            Assert.Equal(0, calls);
            ((IInternalDisposableService)provider).DisposeService();

            void StopService()
            {
                // The fixture borrows the WARP device. Transfer one independent reference for service disposal.
                Marshal.AddRef(target.Device);
                ((IInternalAsyncDisposableService)manager).DisposeServiceAsync().WaitAsync(Limit, testToken).GetAwaiter().GetResult();
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PluginConversionRetainsTheOriginalViewWhileWaitingForTheManager(bool leaveOpen)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var device = ReadComPointer(fixture.Backend.Renderer, "device");
            var context = ReadComPointer(fixture.Backend.Renderer, "context");
            var manager = CreateReadbackManager(out var renderLock, out var queue);
            using var textures = new ViewportTextureFixture(device, manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            SetField(textures.Textures, "dynamicPriorityTextureLoader", loader);
            var provider = (TextureManagerPluginScoped)RuntimeHelpers.GetUninitializedObject(typeof(TextureManagerPluginScoped));
            var ready = new TaskCompletionSource<TextureManager>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetField(provider, "managerTaskNullable", ready.Task);
            var source = CreateArraySource(device, context);
            source.ThrowOnDispose = !leaveOpen;
            var token = TestContext.Current.CancellationToken;
            var converted = provider.CreateFromExistingTextureAsync(source, new() { MakeOpaque = true }, leaveOpen, cancellationToken: token);
            var retained = Assert.Single(source.Shares);
            if (leaveOpen)
                source.Dispose();
            ready.SetResult(textures.Textures);

            Assert.True(SpinWait.SpinUntil(() => !queue.IsEmpty || converted.IsCompleted, Limit));
            Assert.Single(queue);
            using var scope = renderLock.EnterScope();
            PresentationTestFixture.Drain(queue);
            using var result = converted.WaitAsync(Limit, token).GetAwaiter().GetResult();
            Assert.Equal(0xFF634221u, textures.ReadPixel(result));
            Assert.Equal(1, retained.Disposals);
            Assert.Equal(1, source.Disposals);
            Assert.Empty(retained.Shares);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConversionHandoffReservesSourceAndTargetAndFallsBackOnceWhenFull(bool cancel)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            using var caller = new CancellationTokenSource();
            var manager = textures.Textures;
            SetField(manager, "dynamicPriorityTextureLoader", loader);
            var optional = new OptionalRenderQueue(new(MaxJobs: 2, MaxBytes: 8192));
            SetField(route.Manager, "optionalRenderQueue", optional);
            var before = new ConcurrentQueue<Action>();
            SetField(route.Manager, "runBeforeImGuiRender", before);

            // The source and target are each charged one page. The second request has a slot but no bytes.
            var first = Source();
            var second = Source();
            var transferred = manager.CreateFromExistingTextureAsync(first, new() { MakeOpaque = true }, cancellationToken: caller.Token);
            WaitForConversionHandoff(route.Manager, transferred);
            Assert.Empty(before);
            var fallback = manager.CreateFromExistingTextureAsync(second);
            Assert.True(SpinWait.SpinUntil(() => !before.IsEmpty || fallback.IsCompleted, Limit));
            Assert.Single(before);
            var next = loader.LoadAsync(null, _ => Task.FromResult(17), default);
            Assert.False(next.IsCompleted);
            Assert.Equal(0, Assert.Single(first.Shares).Disposals);
            Assert.Equal(0, Assert.Single(second.Shares).Disposals);
            if (cancel)
            {
                caller.Cancel();
                Assert.ThrowsAny<OperationCanceledException>(() => transferred.WaitAsync(Limit, CancellationToken.None).GetAwaiter().GetResult());
                Assert.False(optional.BeginPhase(OptionalRenderQueue.Phase.Before).HasBudget);
                Assert.False(next.IsCompleted);
            }

            route.Present();
            using var copy = fallback.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(17, next.WaitAsync(Limit).GetAwaiter().GetResult());
            Assert.Empty(before);
            Assert.False(optional.BeginPhase(OptionalRenderQueue.Phase.Before).HasBudget);
            var renderLock = (Lock)typeof(InterfaceManager).GetField("renderDalamudLock", PrivateInstance)!.GetValue(route.Manager)!;
            using (renderLock.EnterScope())
                Assert.Equal(0x80634221u, textures.ReadPixel(copy));
            if (!cancel)
            {
                using var opaque = transferred.WaitAsync(Limit).GetAwaiter().GetResult();
                using var guard = renderLock.EnterScope();
                Assert.Equal(0xFF634221u, textures.ReadPixel(opaque));
            }

            Assert.All(new[] { first, second }, source =>
            {
                Assert.Equal(1, source.Disposals);
                Assert.Equal(1, Assert.Single(source.Shares).Disposals);
            });

            ReadbackSource Source()
            {
                var view = (nint)textures.CreateSource().Handle.Handle;
                Marshal.AddRef(view);
                return new(view);
            }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void StagedReadSettlesAfterSubmissionWithoutAnotherPresent(bool lost, bool unload)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var caller = new CancellationTokenSource();
            var source = CreateArraySource(target.Device, target.Context);
            var read = textures.Textures.GetRawImageAsync(source, cancellationToken: caller.Token);
            route.Present();
            Assert.False(read.IsCompleted);
            Assert.True(route.Manager.OptionalRenderQueue.BeginPhase(OptionalRenderQueue.Phase.Before).HasBudget);
            var retained = Assert.Single(source.Shares);
            Assert.Equal(0, retained.Disposals);

            if (lost)
            {
                target.Backend.ReportDeviceFailure(DXGI.DXGI_ERROR_DEVICE_REMOVED);
                Assert.Throws<InvalidOperationException>(() => read.WaitAsync(Limit, TestContext.Current.CancellationToken).GetAwaiter().GetResult());
            }
            else
            {
                if (unload)
                {
                    Marshal.AddRef(target.Device);
                    ((IInternalAsyncDisposableService)textures.Textures).DisposeServiceAsync().WaitAsync(Limit).GetAwaiter().GetResult();
                }
                else
                {
                    caller.Cancel();
                }

                Assert.ThrowsAny<OperationCanceledException>(() => read.WaitAsync(Limit, CancellationToken.None).GetAwaiter().GetResult());
            }

            Assert.False(route.Manager.OptionalRenderQueue.BeginPhase(OptionalRenderQueue.Phase.Before).HasBudget);
            Assert.Equal(1, source.Disposals);
            Assert.Equal(1, retained.Disposals);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptionalJobsFailWithoutAnotherFrameOnRemovalOrIncompatibleReplacement(bool replacement)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var queue = route.Manager.OptionalRenderQueue;
            var releases = 0;
            var before = EnqueueOptional(route.Manager, OptionalRenderQueue.Phase.Before, () => false, Release);
            var after = EnqueueOptional(route.Manager, OptionalRenderQueue.Phase.After, () => false, Release);
            if (replacement)
            {
                using var foreign = new GameTargetFixture(createBackend: false);
                target.ActiveTexture = foreign.Texture;
                using var resize = target.Backend.BeginResize();
                target.Backend.OnPreResize();
                Assert.False(target.TryUpdate());
                Assert.True(target.Backend.IsTargetIncompatible);
            }
            else
            {
                target.Backend.ReportDeviceFailure(DXGI.DXGI_ERROR_DEVICE_REMOVED);
                Assert.True(target.Backend.IsDeviceLost);
            }

            Assert.False(queue.TryEnqueue<int>(OptionalRenderQueue.Phase.Before, new(1, 1), () => throw new InvalidOperationException(), out _));
            queue.Drained.WaitAsync(Limit).GetAwaiter().GetResult();
            var error = TextureManager.GetRenderDeviceError(target.Backend)!;
            Assert.Equal(error.Message, Assert.Throws<InvalidOperationException>(() => before.GetAwaiter().GetResult()).Message);
            Assert.Equal(error.Message, Assert.Throws<InvalidOperationException>(() => after.GetAwaiter().GetResult()).Message);
            Assert.Equal(2, releases);
            Assert.False(route.Manager.RenderQueueShutdown.IsCancellationRequested);

            void Release() => Interlocked.Increment(ref releases);
        });
    }

    [Fact]
    public void OptionalShutdownAfterMissedDeliveryUnblocksLoaderWithoutAnotherPresent()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            route.BeforeNative += events.Dispatch;
            route.Present();
            route.BeforeNative -= events.Dispatch;
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            SetField(textures.Textures, "dynamicPriorityTextureLoader", loader);
            using var waiting = new ManualResetEventSlim();
            var releases = 0;
            var request = loader.LoadAsync(null, _ =>
            {
                var job = EnqueueOptional(route.Manager, OptionalRenderQueue.Phase.Before, () => true, () => releases++);
                waiting.Set();
                return job;
            }, default);
            Assert.True(waiting.Wait(Limit));
            route.Present();
            Assert.Equal(ReShadeEventAdmission.Failure.Missing, events.Admission.LastStrike);
            Assert.False(request.IsCompleted);
            Marshal.AddRef(target.Device);
            ((IInternalAsyncDisposableService)textures.Textures).DisposeServiceAsync().WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.True(request.IsCanceled);
            Assert.Equal(1, releases);
        });
    }

    [Fact]
    public void OptionalShutdownKeepsTheDrawerAliveUntilTheClaimedJobReleasesItsInputs()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            var manager = textures.Textures;
            var drawer = manager.SimpleDrawer;
            using var caller = new CancellationTokenSource();
            using var entered = new ManualResetEventSlim();
            using var closing = new ManualResetEventSlim();
            var releases = 0;
            var queue = route.Manager.OptionalRenderQueue;
            var pending = EnqueueOptional(route.Manager, OptionalRenderQueue.Phase.After, () => true);
            Task<int>? job = null;
            Assert.True(queue.TryEnqueue<int>(
                OptionalRenderQueue.Phase.Before, new(1, 1), () => new OptionalJob(Execute, Release), out job, caller.Token));
            Marshal.AddRef(target.Device);
            var shutdown = Task.Run(() =>
            {
                Assert.True(entered.Wait(Limit));
                caller.Cancel();
                var stop = ((IInternalAsyncDisposableService)manager).DisposeServiceAsync();
                closing.Set();
                return stop;
            });
            route.Present();
            shutdown.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.True(job.IsCompletedSuccessfully, job.Exception?.ToString());
            Assert.Equal(1, releases);
            Assert.Throws<ObjectDisposedException>(() => manager.SimpleDrawer);

            bool Execute()
            {
                entered.Set();
                Assert.True(closing.Wait(Limit));
                Assert.True(pending.IsCanceled);
                Assert.False(job!.IsCompleted || queue.Drained.IsCompleted);
                Assert.Equal(0, releases);
                Assert.Same(drawer, manager.SimpleDrawer);
                return true;
            }

            void Release()
            {
                if (ReferenceEquals(drawer, manager.SimpleDrawer))
                    releases++;
            }
        });
    }

    [Fact]
    public void ShutdownRetainsDrawerThroughActiveInlineWorkAndRejectsLaterAdmission()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            var manager = textures.Textures;
            var drawer = manager.SimpleDrawer;
            var render = (Lock)typeof(InterfaceManager).GetField("renderDalamudLock", PrivateInstance)!.GetValue(route.Manager)!;
            var dispatch = typeof(TextureManager).GetMethods(PrivateInstance)
                .Single(method => method.Name == "RunDuringPresent" && !method.IsGenericMethod)
                .CreateDelegate<Func<Action, CancellationToken, Task>>(manager);
            var token = TestContext.Current.CancellationToken;
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var work = Task.Run(
                () =>
                {
                    using var scope = render.EnterScope();
                    return dispatch(
                        () =>
                        {
                            started.Set();
                            Assert.True(release.Wait(Limit, token));
                            Assert.Same(drawer, manager.SimpleDrawer);
                        },
                        token);
                },
                token);
            Assert.True(started.Wait(Limit, token));
            Marshal.AddRef(target.Device);
            var shutdown = ((IInternalAsyncDisposableService)manager).DisposeServiceAsync();
            try
            {
                Assert.False(shutdown.IsCompleted);
                Assert.Same(drawer, manager.SimpleDrawer);
            }
            finally
            {
                release.Set();
            }

            Task.WhenAll(work, shutdown).WaitAsync(Limit, token).GetAwaiter().GetResult();
            Assert.Throws<ObjectDisposedException>(() => manager.SimpleDrawer);
            using var scope = render.EnterScope();
            Assert.True(dispatch(() => Assert.Fail("Late inline work ran."), token).IsCanceled);
        });
    }

    private static void WaitForConversionHandoff(InterfaceManager manager, Task request)
    {
        var queue = manager.OptionalRenderQueue;
        Assert.True(SpinWait.SpinUntil(() => queue.BeginPhase(OptionalRenderQueue.Phase.Before).HasBudget || request.IsCompleted, Limit));
        Assert.False(request.IsCompleted, request.Exception?.ToString());
    }

    private static SceneService<TextureManager> UseTextureLoader(DynamicPriorityQueueLoader loader)
    {
        var manager = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
        GC.SuppressFinalize(manager);
        SetField(manager, "dynamicPriorityTextureLoader", loader);
        return new SceneService<TextureManager>(manager);
    }

    private static LocalPlugin CreateTextureOwner() => (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));

    private sealed class ControlledSharedTexture() : SharedImmediateTexture("controlled")
    {
        private TaskCompletionSource started = null!;
        private TaskCompletionSource<IDalamudTextureWrap> pending = null!;

        public Lock OwnerLock => (Lock)typeof(SharedImmediateTexture).GetField("ownerPluginsLock", PrivateInstance)!.GetValue(this)!;

        public TaskCompletionSource<IDalamudTextureWrap> BeginLoad()
        {
            this.started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.AddRef();
            Assert.Equal(1, this.RefCountForDebug);
            this.started.Task.WaitAsync(Limit).GetAwaiter().GetResult();
            return this.pending;
        }

        public void WaitForAttribution()
        {
            Task? attribution;
            using (this.OwnerLock.EnterScope())
                attribution = (Task?)typeof(SharedImmediateTexture).GetField("ownerAttribution", PrivateInstance)!.GetValue(this);
            attribution?.WaitAsync(Limit).GetAwaiter().GetResult();
        }

        protected override Task<IDalamudTextureWrap> CreateTextureAsync(CancellationToken cancellationToken)
        {
            // A claimed loader operation may still succeed after its last caller releases it.
            var result = this.pending.Task;
            this.started.SetResult();
            return result.WaitAsync(Limit);
        }
    }

    private sealed class PreviewSource(IDalamudTextureWrap initial) : ForwardingTextureWrap
    {
        public IDalamudTextureWrap Current { get; set; } = initial;

        public Action? OnShare { get; set; }

        public int Shares { get; private set; }

        public override IDalamudTextureWrap CreateWrapSharingLowLevelResource()
        {
            var retained = this.Current.CreateWrapSharingLowLevelResource();
            this.Shares++;
            this.OnShare?.Invoke();
            return retained;
        }

        protected override bool TryGetWrap(out IDalamudTextureWrap wrap)
        {
            wrap = this.Current;
            return true;
        }
    }

    private sealed class LoadedSharedTexture() : SharedImmediateTexture("loaded"), IDisposable
    {
        private int generation;

        public int Retirements { get; private set; }

        void IDisposable.Dispose()
        {
            this.Retirements++;
            this.Release();
        }

        protected override Task<IDalamudTextureWrap> CreateTextureAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IDalamudTextureWrap>(new LoadedTextureWrap(++this.generation));
    }

    private sealed class LoadedTextureWrap(int width) : IDalamudTextureWrap
    {
        private int disposals;
        private int handleReads;

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action? OnHandle { get; init; }

        public int Disposals => Volatile.Read(ref this.disposals);

        public int HandleReads => Volatile.Read(ref this.handleReads);

        public ImTextureID Handle
        {
            get
            {
                Interlocked.Increment(ref this.handleReads);
                this.OnHandle?.Invoke();
                return default;
            }
        }

        public int Width => width;

        public int Height => 1;

        public void Dispose()
        {
            Interlocked.Increment(ref this.disposals);
            this.Released.SetResult();
        }
    }
}
