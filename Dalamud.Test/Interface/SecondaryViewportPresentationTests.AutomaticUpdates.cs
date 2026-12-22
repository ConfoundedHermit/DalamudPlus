using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Game;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticCapturesSurviveCancellationOfTheFirstRegistrantAndDisposalOfAnother(bool queued)
    {
        RunOnOwner(() =>
        {
            using var caller = new CancellationTokenSource();
            using var capture = new AutomaticViewportFixture(caller.Token);
            capture.Tick();
            using var disposed = capture.Create();
            using var survivor = capture.Create();
            capture.Frame(before: 0, after: 3);
            Assert.Equal(4, capture.ScheduledTicks);
            Assert.Equal(3, capture.PendingUpdates);
            var published = capture.Texture.Handle;
            if (queued)
                capture.Tick();

            Task.Run(() =>
            {
                caller.Cancel();
                disposed.Dispose();
            }).WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(queued ? 0 : 1, capture.PendingUpdates);
            capture.Frame(before: 0, after: queued ? 3 : 1);
            Assert.Equal(4, capture.Probe.Reads);
            Assert.Equal(5, capture.ScheduledTicks);
            Assert.Equal(1, capture.PendingUpdates);
            capture.Retire();
            Assert.Equal(0, ReadComPointer(disposed, "srv"));
            Assert.Equal(published, capture.Texture.Handle);
            Assert.Same(survivor, survivor.FirstUpdateTask.GetAwaiter().GetResult());
            capture.Manager.CloseRenderQueues();
            Assert.Equal(0, capture.PendingUpdates);
            capture.AssertStopped();
        });
    }

    [Fact]
    public void AutomaticCapturesShareRetriesOnlyAfterPublicationAndStopIndependently()
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture();
            using var other = capture.Create(before: true);
            using var once = capture.Create(automatic: false);
            using (capture.Probe.Backend.BeginResize())
            {
                capture.Frame(before: 1, after: 2);
                Assert.Equal(6, capture.ScheduledTicks);
                Assert.Equal(0, capture.PendingUpdates);
                Assert.False(once.FirstUpdateTask.IsCompleted);
            }

            capture.Frame(before: 1, after: 2);
            Assert.Same(once, once.FirstUpdateTask.GetAwaiter().GetResult());
            Assert.Equal(7, capture.ScheduledTicks);
            var published = other.Handle;
            using (capture.Probe.Backend.BeginResize())
            {
                capture.Frame(before: 1, after: 1);
                Assert.Equal(8, capture.ScheduledTicks);
                Assert.Equal(2, capture.PendingUpdates);
            }

            // Fail the first copy after recovery. The second still updates and requests another tick.
            capture.Tick();
            capture.Probe.Closed = true;
            _ = capture.Manager.RunBeforeImGuiRender(() => capture.Probe.Closed = false);
            capture.Frame(before: 2, after: 1);
            Assert.Equal(9, capture.ScheduledTicks);
            Assert.Equal(1, capture.PendingUpdates);
            capture.Frame();
            Assert.Equal(11, capture.Probe.Reads);
            Assert.Equal(published, other.Handle);
            Assert.Same(other, other.FirstUpdateTask.GetAwaiter().GetResult());
        });
    }

    [Fact]
    public void AutomaticCaptureRequestedDuringDispatchWaitsForTheNextTick()
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture();
            using var early = capture.Create(before: true);
            capture.Frame(before: 1, after: 1);
            var checks = 0;
            TaskScheduler? scheduler = null;
            capture.Probe.OnDeviceCheck = () =>
            {
                if (++checks != 2)
                    return;

                // The first copy completes while QueueCopy is still checking the second.
                capture.Probe.OnDeviceCheck = null;
                scheduler = TaskScheduler.Current;
                capture.DrainRequests(1);
            };

            capture.Tick();
            Assert.Same(TaskScheduler.Default, scheduler);
            Assert.Equal(3, capture.Probe.Reads);
            Assert.Equal(1, capture.PendingUpdates);
            Assert.Equal(4, capture.ScheduledTicks);
            capture.Frame(before: 1, after: 1);
            Assert.Equal(5, capture.Probe.Reads);
            Assert.Equal(2, capture.PendingUpdates);
            Assert.Equal(5, capture.ScheduledTicks);
        });
    }

    [Fact]
    public void AutomaticCaptureSchedulingFailureStopsTheWholeBatchAndAllowsANewTick()
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture();
            using var early = capture.Create(before: true);
            capture.Tick();
            capture.RejectTickAfterJoiningSecondCopy();
            capture.Frame(before: 1, after: 1);
            Assert.Equal(3, capture.ScheduledTicks);
            Assert.Equal(0, capture.PendingUpdates);
            Assert.Same(early, early.FirstUpdateTask.GetAwaiter().GetResult());
            Assert.Same(capture.Texture, capture.Texture.FirstUpdateTask.GetAwaiter().GetResult());
            capture.AssertStopped();

            using var replacement = capture.Create();
            capture.Frame();
            capture.Frame();
            Assert.Equal(4, capture.Probe.Reads);
            Assert.Equal(1, capture.PendingUpdates);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticCaptureStopsOnClosedViewportOrFailedFirstAlphaRemoval(bool failAlphaRemoval)
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture();
            capture.Probe.Closed = !failAlphaRemoval;
            capture.Frame(failAlphaRemoval: failAlphaRemoval);
            Assert.Equal(1, capture.Probe.Reads);
            var task = capture.Texture.FirstUpdateTask;
            Assert.True(task.IsFaulted);
            if (failAlphaRemoval)
            {
                // The missing white sample fails the alpha pass after copying the destination.
                Assert.IsType<InvalidOperationException>(task.Exception!.InnerException);
                Assert.True(capture.Texture.Width > 0);
            }
            else
            {
                Assert.IsType<ArgumentOutOfRangeException>(task.Exception!.InnerException);
            }

            capture.AssertReleased();
            capture.AssertStopped();
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AutomaticCaptureStopsAtNextTickOrQueuedCopyAfterTerminalFailure(bool moved, bool alreadyQueued)
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture();
            if (alreadyQueued)
                capture.Tick();
            if (moved)
                SetField(capture.Probe.Backend, "targetIncompatible", true);
            else
                ((Dx11Win32Backend)capture.Probe.Backend).ReportDeviceFailure(DXGI.DXGI_ERROR_DEVICE_REMOVED);

            if (alreadyQueued)
                capture.Frame();
            else
                capture.Tick();
            Assert.True(capture.Texture.FirstUpdateTask.IsFaulted);
            var error = Assert.IsType<InvalidOperationException>(capture.Texture.FirstUpdateTask.Exception!.InnerException);
            Assert.Contains(moved ? "incompatible" : "lost", error.Message);
            Assert.Equal(!moved, capture.Probe.Backend.IsDeviceLost);
            Assert.Equal(0, capture.Probe.Reads);
            capture.AssertReleased();
            capture.AssertStopped();
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ClosingRenderQueuesStopsPendingTicksAndCopiesWithoutDisposingPublishedWrap(bool published, bool queued)
    {
        RunOnOwner(() =>
        {
            using var caller = new CancellationTokenSource();
            using var capture = new AutomaticViewportFixture(caller.Token);
            if (published)
                capture.Frame();
            if (queued)
                capture.Tick();

            var srv = ReadComPointer(capture.Texture, "srv");
            var reads = capture.Probe.Reads;
            Task.Run(capture.Manager.CloseRenderQueues).WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.False(caller.IsCancellationRequested);
            Assert.Equal(0, capture.PendingUpdates);
            Assert.Equal(!published, capture.Texture.FirstUpdateTask.IsCanceled);
            Assert.Equal(published, capture.Texture.FirstUpdateTask.IsCompletedSuccessfully);
            Assert.Equal(published, srv != 0);

            // A stale tick or queued delegate may still run after cancellation.
            capture.Frame(queued);
            capture.Retire();
            Assert.Equal(reads, capture.Probe.Reads);
            Assert.Equal(srv, ReadComPointer(capture.Texture, "srv"));
            capture.AssertStopped();
        });
    }

    [Fact]
    public void ClosingRenderQueuesDuringFirstCopyReleasesTheUnpublishedViewAfterTheRead()
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture();
            nint duringRead = 0;
            capture.Probe.AfterCopy = () =>
            {
                capture.Manager.CloseRenderQueues();
                duringRead = ReadComPointer(capture.Texture, "srv");
            };
            capture.Frame();
            Assert.NotEqual(0, duringRead);
            Assert.True(capture.Texture.FirstUpdateTask.IsCanceled);
            capture.AssertReleased();
            capture.AssertStopped();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticCaptureCancellationBeforeTickOrDuringCopyNeverPublishes(bool duringCopy)
    {
        RunOnOwner(() =>
        {
            using var cancellation = new CancellationTokenSource();
            using var capture = new AutomaticViewportFixture(cancellation.Token);
            nint duringRead = 0;
            if (duringCopy)
            {
                capture.Probe.AfterCopy = () =>
                {
                    cancellation.Cancel();
                    duringRead = ReadComPointer(capture.Texture, "srv");
                };
                capture.Frame();
                Assert.NotEqual(0, duringRead);
            }
            else
            {
                cancellation.Cancel();
            }

            Assert.True(capture.Texture.FirstUpdateTask.IsCanceled);
            capture.AssertReleased();
            capture.AssertStopped();
            Assert.Equal(duringCopy ? 1 : 0, capture.Probe.Reads);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuspendedCaptureRetriesAndLaterFailurePreservesCallerOwnership(bool automatic)
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture(automatic: automatic);
            using (capture.Probe.Backend.BeginResize())
            {
                capture.Frame();
                Assert.False(capture.Texture.FirstUpdateTask.IsCompleted);
                capture.AssertReleased();
            }

            capture.Frame();
            var task = capture.Texture.FirstUpdateTask;
            Assert.True(task.IsCompletedSuccessfully);
            Assert.Same(capture.Texture, task.GetAwaiter().GetResult());
            var published = ReadComPointer(capture.Texture, "srv");
            Assert.NotEqual(0, published);
            if (automatic)
            {
                capture.Probe.Closed = true;
                capture.Frame();
            }

            Assert.Equal(automatic ? 3 : 2, capture.Probe.Reads);
            capture.AssertStopped();
            Assert.Same(capture.Texture, task.GetAwaiter().GetResult());
            capture.Retire();
            Assert.Equal(published, ReadComPointer(capture.Texture, "srv"));
            capture.Texture.Dispose();
            capture.Retire();
            capture.AssertReleased();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ViewportAndSharedWrapReleaseWhenTheInterfaceServiceIsUnavailable(bool faulted)
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture();
            capture.Frame();
            using var unavailable = new SceneService<InterfaceManager>();
            if (faulted)
            {
                var source = (TaskCompletionSource<InterfaceManager>)typeof(Service<InterfaceManager>)
                    .GetField("instanceTcs", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                source.SetException(new InvalidOperationException());
                _ = source.Task.Exception;
            }

            var shared = capture.Texture.CreateWrapSharingLowLevelResource();
            var handle = capture.Texture.Handle;
            capture.Texture.Dispose();
            capture.AssertReleased();
            Assert.Equal(handle, shared.Handle);
            shared.Dispose();
            Assert.Throws<ObjectDisposedException>(() => shared.Handle);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ConversionAndReadbackKeepOneGenerationAcrossTextureReplacement(bool viewport, bool forwarded)
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture();
            using var offscreen = new OffscreenFixture((Dx11Win32Backend)capture.Probe.Backend);
            capture.Frame();
            offscreen.Texture.Draw(default(ImDrawDataPtr));
            IDalamudTextureWrap source = viewport ? capture.Texture : offscreen.Texture;
            using var specialized = new PausedTextureShare(source);
            using var adapter = new SharingAdapter(specialized);
            var input = forwarded ? adapter : source;
            var oldHandle = source.Handle;
            var oldSize = source.Size;
            using var loader = new DynamicPriorityQueueLoader(2);
            SetField(capture.Textures, "dynamicPriorityTextureLoader", loader);

            // Hold the conversion jobs until after snapshots have released the original view.
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockers = new Task[2];
            using var started = new CountdownEvent(2);
            for (var i = 0; i < blockers.Length; i++)
            {
                blockers[i] = loader.LoadAsync<int>(null, async ct =>
                {
                    started.Signal();
                    await resume.Task.WaitAsync(ct);
                    return 0;
                }, default);
            }

            Assert.True(started.Wait(Limit));
            var pending = Task.Run(Request);
            if (forwarded)
                Assert.True(specialized.Acquired.Wait(Limit));
            else
                pending.WaitAsync(Limit).GetAwaiter().GetResult();

            if (viewport)
            {
                capture.Probe.Replacement = ReadComPointer(offscreen.Texture, "tex");
                capture.Frame();
            }
            else
            {
                offscreen.Texture.Size = new(72, 48);
            }

            capture.Retire();
            Assert.NotEqual(oldHandle, source.Handle);
            Assert.NotEqual(oldSize, source.Size);
            specialized.Resume.Set();
            var original = pending.WaitAsync(Limit).GetAwaiter().GetResult();
            var replacement = Task.Run(Request).WaitAsync(Limit).GetAwaiter().GetResult();
            resume.SetResult();
            Task.WhenAll(blockers).WaitAsync(Limit).GetAwaiter().GetResult();
            capture.DrainRequests(4, Task.WhenAll(original.Read, replacement.Read));
            AssertSize(oldSize, original);
            AssertSize(source.Size, replacement);
            Assert.Equal(forwarded ? 4 : 0, adapter.Lookups);
            capture.Retire();
            Assert.Equal(adapter.Lookups, specialized.Shares.Count);
            Assert.All(specialized.Shares, shared => Assert.Throws<ObjectDisposedException>(() => shared.Handle));

            (Task<(RawImageSpecification Specification, byte[] RawData)> Read, Task<IDalamudTextureWrap> Convert) Request() =>
                (capture.Textures.GetRawImageAsync(input, leaveWrapOpen: true),
                 capture.Textures.CreateFromExistingTextureAsync(input, leaveWrapOpen: true));

            void AssertSize(Vector2 size, (Task<(RawImageSpecification Specification, byte[] RawData)> Read, Task<IDalamudTextureWrap> Convert) requests)
            {
                using var converted = requests.Convert.WaitAsync(Limit).GetAwaiter().GetResult();
                Assert.Equal(size, converted.Size);
                var spec = requests.Read.WaitAsync(Limit).GetAwaiter().GetResult().Specification;
                Assert.Equal(size, new Vector2(spec.Width, spec.Height));
            }
        });
    }

    // Observe the real WARP read without adding a production callback inside the graphics locks.
    public class ViewportReadProbe : DispatchProxy
    {
        internal IWin32Backend Backend { get; set; } = null!;

        internal Action? OnDeviceCheck { get; set; }

        internal Action? AfterCopy { get; set; }

        internal nint Replacement { get; set; }

        internal bool Closed { get; set; }

        internal int Reads { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "get_IsDeviceLost")
                this.OnDeviceCheck?.Invoke();

            if (targetMethod.Name != nameof(IImGuiBackend.TryReadViewportBackBuffer))
                return targetMethod.Invoke(this.Backend, args);

            this.Reads++;
            var id = this.Closed ? 0u : (uint)args![0]!;
            return this.Backend.TryReadViewportBackBuffer(id, buffer =>
            {
                ((Action<nint>)args![1]!)(this.Replacement != 0 ? this.Replacement : buffer);
                this.AfterCopy?.Invoke();
            });
        }
    }

    private sealed class SharingAdapter(IDalamudTextureWrap source) : ForwardingTextureWrap
    {
        public int Lookups { get; private set; }

        protected override bool TryGetWrap([NotNullWhen(true)] out IDalamudTextureWrap? wrap)
        {
            this.Lookups++;
            wrap = source;
            return true;
        }
    }

    // A specialized inner adapter keeps the conversion in its synchronous acquisition while
    // the owner replaces and retires the old view. No subsequent lookup of the source is safe.
    private sealed class PausedTextureShare(IDalamudTextureWrap source) : ForwardingTextureWrap
    {
        public ManualResetEventSlim Acquired { get; } = new();

        public ManualResetEventSlim Resume { get; } = new();

        public List<IDalamudTextureWrap> Shares { get; } = [];

        public override IDalamudTextureWrap CreateWrapSharingLowLevelResource()
        {
            var shared = source.CreateWrapSharingLowLevelResource();
            this.Shares.Add(shared);
            if (this.Shares.Count == 2)
            {
                this.Acquired.Set();
                Assert.True(this.Resume.Wait(Limit));
            }

            return shared;
        }

        protected override bool TryGetWrap(out IDalamudTextureWrap wrap) => throw new InvalidOperationException();

        protected override void Dispose(bool disposing)
        {
            this.Resume.Set();
            this.Resume.Dispose();
            this.Acquired.Dispose();
        }
    }

    private sealed class AutomaticViewportFixture : IDisposable
    {
        private readonly BackendFixture scene = new();
        private readonly ThreadBoundTaskScheduler scheduler = new(Thread.CurrentThread);
        private readonly CancellationTokenSource destroyed = new();
        private readonly ConcurrentQueue<Action> before = new();
        private readonly ConcurrentQueue<Action> after = new();
        private readonly SceneService<Framework> framework;
        private readonly SceneService<InterfaceManager> manager;
        private readonly ViewportTextureFixture textures;
        private readonly Lock render = new();
        private readonly Action postCopy;

        public AutomaticViewportFixture(CancellationToken token = default, bool automatic = true)
        {
            this.scheduler.TaskQueued += () => this.ScheduledTicks++;
            this.scene.Backend.Step();
            this.scene.Backend.Step();
            var backend = DispatchProxy.Create<IWin32Backend, ViewportReadProbe>();
            this.Probe = (ViewportReadProbe)backend;
            this.Probe.Backend = this.scene.Backend;

            var ticks = (Framework)RuntimeHelpers.GetUninitializedObject(typeof(Framework));
            SetField(ticks, "frameworkDestroyed", this.destroyed);
            SetField(ticks, "frameworkThreadTaskScheduler", this.scheduler);
            SetField(ticks, "<FrameworkThreadTaskFactory>k__BackingField", new TaskFactory(
                this.destroyed.Token, TaskCreationOptions.None, TaskContinuationOptions.None, this.scheduler));
            this.framework = new(ticks);

            var manager = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
            this.Manager = manager;
            GC.SuppressFinalize(manager);
            SetField(manager, "backend", backend);
            SetField(manager, "renderDalamudLock", this.render);
            SetField(manager, "runBeforeImGuiRender", this.before);
            SetField(manager, "runAfterImGuiRender", this.after);
            SetField(manager, "frameRetireActions", new List<InterfaceManager.Retirement>());
            SetField(manager, "pendingRetireQueue", new ConcurrentQueue<InterfaceManager.Retirement>());
            this.manager = new(manager);
            this.postCopy = typeof(InterfaceManager).GetMethod("PostImGuiCopy", PrivateInstance)!.CreateDelegate<Action>(manager);

            this.textures = new(ReadComPointer(this.scene.Backend.Renderer, "device"), manager);
            var updates = new ViewportTextureWrap.UpdateQueue(ticks.GetTaskFactory(), manager.RenderQueueShutdown);
            SetField(this.Textures, "<ViewportUpdates>k__BackingField", updates);
            this.Texture = this.Create(automatic: automatic, token: token);
        }

        public ViewportReadProbe Probe { get; }

        public InterfaceManager Manager { get; }

        public TextureManager Textures => this.textures.Textures;

        public ViewportTextureWrap Texture { get; }

        public int ScheduledTicks { get; private set; }

        public int PendingUpdates =>
            (typeof(ViewportTextureWrap.UpdateQueue).GetField("pending", PrivateInstance)!.GetValue(this.Textures.ViewportUpdates)
             as LinkedList<ViewportTextureWrap>)?.Count ?? 0;

        public ViewportTextureWrap Create(
            bool automatic = true, bool before = false, bool keepTransparency = false, CancellationToken token = default)
        {
            var texture = new ViewportTextureWrap(
                new()
                {
                    ViewportId = ImGui.GetPlatformIO().Viewports[1].ID,
                    AutoUpdate = automatic,
                    TakeBeforeImGuiRender = before,
                    KeepTransparency = keepTransparency,
                },
                null, null, token, this.Manager.RenderQueueShutdown);
            texture.QueueUpdate();
            return texture;
        }

        public void DrainRequests(int count, Task? read = null)
        {
            Assert.True(SpinWait.SpinUntil(() => this.before.Count == count, Limit));
            using var framework = ThreadSafety.EnterFramework();
            using var render = this.render.EnterScope();
            PresentationTestFixture.Drain(this.before);
            if (read != null)
                DrainReadbackPolls(this.Manager, this.render, read);
        }

        public void Tick() => this.scheduler.Run();

        public void RejectTickAfterJoiningSecondCopy()
        {
            this.scheduler.TaskQueued += Reject;

            void Reject()
            {
                this.scheduler.TaskQueued -= Reject;
                PresentationTestFixture.Drain(this.after);
                throw new InvalidOperationException("Controlled framework scheduling failure.");
            }
        }

        public void Frame(bool queued = true, bool failAlphaRemoval = false) =>
            this.Frame(null, queued ? 1 : 0, failAlphaRemoval);

        public void Frame(int? before, int after, bool failAlphaRemoval = false)
        {
            this.Tick();
            Assert.Equal(after, this.after.Count);
            using var framework = ThreadSafety.EnterFramework();
            using var render = this.render.EnterScope();
            // Replacement tests deliberately hold readbacks across this render.
            if (before.HasValue)
            {
                Assert.Equal(before.Value, this.before.Count);
                PresentationTestFixture.Drain(this.before);
            }

            this.scene.Backend.Render();
            if (!failAlphaRemoval)
            {
                PresentationTestFixture.Drain(this.after);
                return;
            }

            using var bindings = this.scene.BindPipelineState();
            var drawer = this.textures.Textures.SimpleDrawer;
            var sample = ReadComPointer(drawer, "whiteTexture");
            var write = PointerWriter(drawer.GetType(), "whiteTexture");
            try
            {
                write(drawer, 0);
                PresentationTestFixture.Drain(this.after);
                bindings.AssertRestored();
            }
            finally
            {
                write(drawer, sample);
            }
        }

        public void AssertStopped()
        {
            var reads = this.Probe.Reads;
            this.Frame(queued: false);
            Assert.Equal(reads, this.Probe.Reads);
        }

        public void AssertReleased()
        {
            Assert.Equal(0, ReadComPointer(this.Texture, "srv"));
            Assert.Equal(0, ReadComPointer(this.Texture, "rtv"));
            Assert.Equal(0, ReadComPointer(this.Texture, "tex"));
        }

        public void Retire()
        {
            this.postCopy();
            this.postCopy();
        }

        public void Dispose()
        {
            this.Texture.Dispose();
            this.Retire();
            this.textures.Dispose();
            this.manager.Dispose();
            this.framework.Dispose();
            this.destroyed.Dispose();
            this.scene.Dispose();
        }
    }
}
