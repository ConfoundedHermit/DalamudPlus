using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Game;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal;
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
            Assert.Equal(alreadyQueued ? 1 : 0, capture.Probe.Reads);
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

    // Observe the real WARP read without adding a production callback inside the graphics locks.
    public class ViewportReadProbe : DispatchProxy
    {
        internal IWin32Backend Backend { get; set; } = null!;

        internal Action? AfterCopy { get; set; }

        internal bool Closed { get; set; }

        internal int Reads { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name != nameof(IImGuiBackend.TryReadViewportBackBuffer))
                return targetMethod.Invoke(this.Backend, args);

            this.Reads++;
            var id = this.Closed ? 0u : (uint)args![0]!;
            return this.Backend.TryReadViewportBackBuffer(id, buffer =>
            {
                ((Action<nint>)args![1]!)(buffer);
                this.AfterCopy?.Invoke();
            });
        }
    }

    private sealed class AutomaticViewportFixture : IDisposable
    {
        private readonly BackendFixture scene = new();
        private readonly ThreadBoundTaskScheduler scheduler = new(Thread.CurrentThread);
        private readonly CancellationTokenSource destroyed = new();
        private readonly ConcurrentQueue<Action> after = new();
        private readonly SceneService<Framework> framework;
        private readonly SceneService<InterfaceManager> manager;
        private readonly ViewportTextureFixture textures;
        private readonly Lock render = new();
        private readonly Action drain;
        private readonly Action postCopy;

        public AutomaticViewportFixture(CancellationToken token = default, bool automatic = true)
        {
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
            GC.SuppressFinalize(manager);
            SetField(manager, "backend", backend);
            SetField(manager, "renderDalamudLock", this.render);
            SetField(manager, "runAfterImGuiRender", this.after);
            SetField(manager, "frameRetireActions", new List<InterfaceManager.Retirement>());
            SetField(manager, "pendingRetireQueue", new ConcurrentQueue<InterfaceManager.Retirement>());
            this.manager = new(manager);
            this.drain = typeof(InterfaceManager).GetMethod("PostImGuiRender", PrivateInstance)!.CreateDelegate<Action>(manager);
            this.postCopy = typeof(InterfaceManager).GetMethod("PostImGuiCopy", PrivateInstance)!.CreateDelegate<Action>(manager);

            this.textures = new(ReadComPointer(this.scene.Backend.Renderer, "device"), manager);

            this.Texture = new(
                new() { ViewportId = ImGui.GetPlatformIO().Viewports[1].ID, AutoUpdate = automatic },
                null, null, token);
            this.Texture.QueueUpdate();
        }

        public ViewportReadProbe Probe { get; }

        public ViewportTextureWrap Texture { get; }

        public void Tick() => this.scheduler.Run();

        public void Frame(bool queued = true, bool failAlphaRemoval = false)
        {
            this.scheduler.Run();
            Assert.Equal(queued ? 1 : 0, this.after.Count);
            using var framework = ThreadSafety.EnterFramework();
            using var render = this.render.EnterScope();
            this.scene.Backend.Render();
            if (!failAlphaRemoval)
            {
                this.drain();
                return;
            }

            using var bindings = this.scene.BindPipelineState();
            var drawer = this.textures.Textures.SimpleDrawer;
            var sample = ReadComPointer(drawer, "whiteTexture");
            var write = PointerWriter(drawer.GetType(), "whiteTexture");
            try
            {
                write(drawer, 0);
                this.drain();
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
