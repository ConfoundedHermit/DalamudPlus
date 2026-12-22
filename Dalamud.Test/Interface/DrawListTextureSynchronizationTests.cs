using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.IoC.Internal;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

using NativeComObject = Dalamud.Test.Interface.BackendConstructionTests.NativeComObject;

namespace Dalamud.Test.Interface;

/// <summary>
/// Verifies that draw-list rendering and presentation work share framework admission.
/// </summary>
/// <remarks>
/// Admitted presentations use the fixture's configuration failure to stop after queue dispatch, before native ImGui access.
/// </remarks>
[Collection("Native framework render synchronization")]
public class DrawListTextureSynchronizationTests
{
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(5);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint AddViewReference(nint self);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyResizeRequiresTheCurrentPlaceholderAndNoLiveTargets(bool hasTarget)
    {
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var unavailable = new SceneService<InterfaceManager>();
        using var initial = new NativeComObject(3);
        using var replacement = new NativeComObject(3);
        using var draw = new DrawFixture(hasTarget, emptyView: initial.Address);
        var texture = draw.Texture;

        // The fixture can leave both render targets attached at the initial 0 x 0 size.
        texture.Width = 0;
        texture.Height = 0;
        Assert.Equal((2, hasTarget ? 1 : 0), (initial.ReferenceCount, initial.ReleaseCalls));
        draw.Handle = new(replacement.Address);
        texture.Width = 0;
        Assert.Equal(draw.Handle, texture.Handle);
        Assert.Equal(1, initial.ReferenceCount);

        texture.Height = 80;
        Assert.Equal(new Vector2(0, 80), texture.Size);
        texture.Height = 90;
        using (var share = texture.CreateWrapSharingLowLevelResource())
        {
            Assert.Equal(draw.Handle, share.Handle);
            Assert.Equal((0, 90), (share.Width, share.Height));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => texture.Width = -1);
        texture.RealDispose();
        Assert.Equal(1, replacement.ReferenceCount);
        Assert.Throws<ObjectDisposedException>(() => texture.Height = 90);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedCollapseRetiresBothAlphaTargetsOnceAndPreservesShares(bool shutdownBeforeCapture)
    {
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var fixture = new InterfaceShutdownTests.ShutdownFixture();
        fixture.PrepareServiceDisposal(() => { });
        using var scene = new SceneService<InterfaceManager>(fixture.Manager);
        var pending = (ConcurrentQueue<InterfaceManager.Retirement>)fixture.GetField("pendingRetireQueue")!;
        var capture = fixture.BindDetour<Action>("PostImGuiCopy");
        using var empty = new NativeComObject(3);
        using var draw = new DrawFixture(hasTarget: false, emptyView: empty.Address);
        var texture = draw.Texture;
        texture.Width = 0;
        Assert.Empty(pending);
        texture.Size = new Vector2(100, 80);
        capture();
        capture();
        Assert.Equal((1, 1), (empty.ReferenceCount, empty.ReleaseCalls));

        var original = draw.CreatedTargets.ToArray();
        Assert.Equal(6, original.Length);
        var originalView = Assert.Single(original, target => target.Address == (nint)texture.Handle.Handle);
        using var retained = texture.CreateWrapSharingLowLevelResource();
        texture.Width = 0;
        Assert.Single(pending);
        Assert.Equal(draw.Handle, texture.Handle);
        Assert.Equal((0, 80), (texture.Width, texture.Height));
        texture.Height = 80;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            texture.Width = 0;
            texture.Height = 80;
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Single(pending);
        Assert.Equal((2, 1), (empty.ReferenceCount, empty.ReleaseCalls));
        Assert.All(original, target => Assert.Equal(0, target.ReleaseCalls));
        if (!shutdownBeforeCapture)
        {
            // Promote the old targets, restore the same size, then retire only the displaced set.
            capture();
            Assert.All(original, target => Assert.Equal(0, target.ReleaseCalls));
            texture.Width = 100;
            Assert.Equal(new Vector2(100, 80), texture.Size);
            Assert.NotEqual(retained.Handle, texture.Handle);
            capture();
            Assert.All(original, target => Assert.Equal(1, target.ReleaseCalls));
            var restored = draw.CreatedTargets.GetRange(original.Length, original.Length);
            Assert.Contains(restored, target => target.Address == (nint)texture.Handle.Handle);
            Assert.All(restored, target => Assert.Equal(2, target.ReferenceCount));
        }

        fixture.BindDetour<Action>("DisposeInterfaceResources")();
        Assert.Empty(pending);
        Assert.All(original, target => Assert.Equal(1, target.ReleaseCalls));
        Assert.Equal(originalView.Address, (nint)retained.Handle.Handle);
        Assert.Equal((100, 80), (retained.Width, retained.Height));
        Assert.Equal(2, originalView.ReferenceCount);
        texture.RealDispose();
        Assert.Equal((1, 2), (empty.ReferenceCount, empty.ReleaseCalls));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharingPinsTheSelectedViewBeforeResizeOrRetirementCanReleaseIt(bool viewport)
    {
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var unavailable = new SceneService<InterfaceManager>();
        using var original = new NativeComObject(3);
        using var empty = new NativeComObject(3);
        using var draw = new DrawFixture(hasTarget: false) { Handle = new(empty.Address) };
        using var capture = new ViewportTextureWrap(default, null, null, default);
        IDalamudTextureWrap source = viewport ? capture : draw.Texture;
        var view = original.Acquire();
        Set("srv", Unsafe.As<nint, ComPtr<ID3D11ShaderResourceView>>(ref view));
        if (viewport)
            Set("desc", new D3D11_TEXTURE2D_DESC { Width = 37, Height = 23 });
        else
        {
            Set("width", 37);
            Set("height", 23);
        }

        // Stop inside IUnknown::AddRef, before the worker owns its reference. Keep the fixture's
        // own reference even on failure so premature retirement cannot free a live vtable.
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var timedOut = false;
        original.SetCallback(1, new AddViewReference(_ =>
        {
            entered.Set();
            timedOut = !resume.Wait(WorkerTimeout);
            original.Acquire();
            return (uint)original.ReferenceCount;
        }));
        var acquisition = Task.Run(source.CreateWrapSharingLowLevelResource, TestContext.Current.CancellationToken);
        var reachedAddRef = entered.Wait(WorkerTimeout, CancellationToken.None);
        ExceptionDispatchInfo? failure = null;
        var owner = new Thread(() =>
        {
            try
            {
                if (viewport)
                    capture.Dispose();
                else
                    draw.Texture.Width = 0;
            }
            catch (Exception e)
            {
                failure = ExceptionDispatchInfo.Capture(e);
            }
        }) { IsBackground = true };
        owner.Start();
        var waited = SpinWait.SpinUntil(
            () => !owner.IsAlive || (owner.ThreadState & ThreadState.WaitSleepJoin) != 0, WorkerTimeout);
        var blockedBeforeRelease = owner.IsAlive && original.ReleaseCalls == 0;
        resume.Set();
        var finished = owner.Join(WorkerTimeout);
        using (var retained = await acquisition)
        {
            failure?.Throw();
            Assert.True(reachedAddRef && waited && !timedOut && finished);
            Assert.True(blockedBeforeRelease, "The owner retired the view before AddRef returned.");
            Assert.Equal(original.Address, (nint)retained.Handle.Handle);
            Assert.Equal((37, 23), (retained.Width, retained.Height));
            Assert.Equal((2, 1), (original.ReferenceCount, original.ReleaseCalls));
        }

        // In the opposite order a share can only see the replacement, or a disposed viewport.
        if (viewport)
        {
            Assert.Throws<ObjectDisposedException>(() => source.CreateWrapSharingLowLevelResource());
        }
        else
        {
            using (var replacement = source.CreateWrapSharingLowLevelResource())
            {
                Assert.Equal(empty.Address, (nint)replacement.Handle.Handle);
                Assert.Equal((0, 23), (replacement.Width, replacement.Height));
            }

            draw.Texture.RealDispose();
            Assert.Equal((1, 2), (empty.ReferenceCount, empty.ReleaseCalls));
        }

        Assert.Equal((1, 2), (original.ReferenceCount, original.ReleaseCalls));

        void Set(string field, object value) =>
            source.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(source, value);
    }

    [Fact]
    public void MainThreadClearDefersWorkerPresentationAndPreservesQueuedWork()
    {
        using var presentation = new PresentationTestFixture(initialized: true);
        using var draw = new DrawFixture();
        var queuedCalls = 0;
        presentation.BeforeRender.Enqueue(() => queuedCalls++);
        draw.DuringClear = () =>
        {
            Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            RunOnThread(() => presentation.Present());
            Assert.Equal(0, queuedCalls);
            Assert.Single(presentation.BeforeRender);
            Assert.Equal(0, presentation.Manager.CumulativePresentCalls);
        };

        RunOnThread(() =>
        {
            draw.Draw();
            draw.CallbackFailure?.Throw();
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        }, mainThread: true);

        Assert.Equal(1, draw.ClearCalls);
        Assert.Equal(new Vector4(0.1f, 0.2f, 0.3f, 0.4f), draw.LastClearColor);
        RunOnThread(() => Assert.Equal(FrameTimingOutcome.MissingSnapshot, presentation.Present()));
        Assert.Equal(1, queuedCalls);
        Assert.Empty(presentation.BeforeRender);
    }

    [Fact]
    public void MainThreadDrawWaitsUntilAdmittedWorkerQueueFinishes()
    {
        using var presentation = new PresentationTestFixture(initialized: true);
        using var draw = new DrawFixture();
        using var drawAttempted = new ManualResetEventSlim();
        using var clearReached = new ManualResetEventSlim();
        var queueFinished = false;
        ExceptionDispatchInfo? drawFailure = null;
        var main = new Thread(() =>
        {
            try
            {
                ThreadSafety.MarkMainThread();
                drawAttempted.Set();
                draw.Draw();
                draw.CallbackFailure?.Throw();
                Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            }
            catch (Exception exception)
            {
                drawFailure = ExceptionDispatchInfo.Capture(exception);
            }
        }) { IsBackground = true };
        draw.DuringClear = () =>
        {
            clearReached.Set();
            Assert.True(queueFinished, "Draw changed the context before queued worker work finished.");
            Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        };

        ExceptionDispatchInfo? queueFailure = null;
        presentation.BeforeRender.Enqueue(() =>
        {
            try
            {
                Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                main.Start();
                Assert.True(drawAttempted.Wait(WorkerTimeout));
                Assert.False(clearReached.Wait(TimeSpan.FromMilliseconds(100)));
            }
            catch (Exception exception)
            {
                queueFailure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                queueFinished = true;
            }
        });

        RunOnThread(() => Assert.Equal(FrameTimingOutcome.MissingSnapshot, presentation.Present()));
        Assert.True(main.Join(WorkerTimeout), "The main thread draw did not finish after presentation released admission.");
        queueFailure?.Throw();
        drawFailure?.Throw();
        Assert.True(clearReached.IsSet);
        Assert.Equal(1, draw.ClearCalls);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public void EmptyTargetAndEmptyDrawDataPreserveFrameworkRecursion(int recursionDepth, bool hasTarget)
    {
        using var draw = new DrawFixture(hasTarget);
        draw.DuringClear = () => Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        RunOnThread(() =>
        {
            var guard = ThreadSafety.NativeFrameworkRenderSyncRoot;
            for (var i = 0; i < recursionDepth; i++)
                guard.Enter();

            try
            {
                draw.Draw();
                draw.CallbackFailure?.Throw();
                for (var i = 0; i < recursionDepth; i++)
                {
                    Assert.True(guard.IsHeldByCurrentThread);
                    guard.Exit();
                }

                Assert.False(guard.IsHeldByCurrentThread);
                RunOnThread(() =>
                {
                    Assert.True(guard.TryEnter());
                    guard.Exit();
                });
            }
            finally
            {
                while (guard.IsHeldByCurrentThread)
                    guard.Exit();
            }
        }, mainThread: true);
        Assert.Equal(hasTarget ? 1 : 0, draw.ClearCalls);
    }

    [Fact]
    public void DrawStillRejectsNonMainThreadBeforeChangingGraphicsState()
    {
        using var draw = new DrawFixture();
        RunOnThread(() =>
        {
            Assert.False(ThreadSafety.IsMainThread);
            Assert.Throws<InvalidOperationException>(draw.Draw);
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        });
        Assert.Equal(0, draw.ClearCalls);
    }

    [Fact]
    public void EmptyDrawClearsWhenTheDeviceHasNoMultithreadInterface()
    {
        using var draw = new DrawFixture(hasGate: false);
        RunOnThread(() =>
        {
            draw.Draw();
            draw.CallbackFailure?.Throw();
            Assert.Equal(1, draw.ClearCalls);
            Assert.Equal(0, draw.Entries);
            Assert.Equal(0, draw.Exits);
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        }, mainThread: true);
    }

    [Fact]
    public void EmptyDrawReusesTheDeviceGuardAndLeavesItOnDeviceLoss()
    {
        using var draw = new DrawFixture();
        RunOnThread(() =>
        {
            draw.DuringClear = () =>
            {
                draw.DuringClear = null;
                draw.Draw();
            };
            draw.Draw();
            draw.CallbackFailure?.Throw();
            Assert.Equal(2, draw.ClearCalls);
            Assert.Equal(1, draw.Entries);
            Assert.Equal(1, draw.Exits);

            draw.RemovalReason = unchecked((int)0x887A0005);
            Assert.Equal(draw.RemovalReason, Assert.Throws<COMException>(draw.Draw).HResult);
            Assert.Equal(2, draw.ClearCalls);
            Assert.Equal(2, draw.Entries);
            Assert.Equal(2, draw.Exits);
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        }, mainThread: true);
    }

    private static void RunOnThread(Action action, bool mainThread = false)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (mainThread)
                    ThreadSafety.MarkMainThread();
                action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(WorkerTimeout), "The graphics test thread did not finish.");
        failure?.Throw();
    }

    /// <summary>
    /// Exercises resizing and clearing through a controlled device and immediate context.
    /// </summary>
    private sealed class DrawFixture : IDalamudTextureWrap
    {
        private readonly NativeComObject device = new(41);
        private readonly NativeComObject context = new(87);
        private readonly NativeComObject predicate = new(3);
        private readonly NativeComObject gate = new(5);
        private readonly NativeComObject exposed = new(3);
        private readonly NativeComObject intermediate = new(3);
        private readonly DrawListTextureWrap texture;
        private nint activePredicate;
        private int predicateValue;

        public DrawFixture(bool hasTarget = true, bool hasGate = true, nint emptyView = 0)
        {
            this.Handle = new(emptyView);
            // Track each texture, shader resource view and render target view independently.
            this.device.SetCallback(5, new CreateResource((nint _, nint description, nint _, out nint result) =>
            {
                var desc = Marshal.PtrToStructure<D3D11_TEXTURE2D_DESC>(description);
                var texture = new NativeComObject(11);
                texture.SetCallback(10, new GetDescription((nint _, out D3D11_TEXTURE2D_DESC value) => value = desc));
                this.CreatedTargets.Add(texture);
                result = texture.Acquire();
                return 0;
            }));
            foreach (var slot in new[] { 7, 9 })
            {
                this.device.SetCallback(slot, new CreateResource((nint _, nint _, nint _, out nint result) =>
                {
                    var view = new NativeComObject(3);
                    this.CreatedTargets.Add(view);
                    result = view.Acquire();
                    return 0;
                }));
            }

            this.device.SetCallback(33, new CheckFeatureSupport((_, _, _, _) => unchecked((int)0x80070057)));
            this.device.SetCallback(37, new DeviceStatus(_ => (int)D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0));
            this.device.SetCallback(39, new DeviceStatus(_ => this.RemovalReason));
            this.device.SetCallback(40, new GetContext((nint _, out nint value) => value = this.context.Acquire()));
            if (hasGate)
            {
                this.context.SetCallback(0, new QueryInterface((nint _, nint _, out nint value) =>
                {
                    value = this.gate.Acquire();
                    return 0;
                }));
            }

            this.gate.SetCallback(3, new GuardCallback(_ => this.Entries++));
            this.gate.SetCallback(4, new GuardCallback(_ => this.Exits++));
            this.activePredicate = this.predicate.Address;
            this.predicateValue = 1;
            this.context.SetCallback(86, new GetPredication((nint _, out nint predicate, out int value) =>
            {
                predicate = this.activePredicate == 0 ? 0 : this.predicate.Acquire();
                value = this.predicateValue;
            }));
            this.context.SetCallback(30, new SetPredication((_, predicate, value) =>
            {
                this.activePredicate = predicate;
                this.predicateValue = value;
            }));
            this.context.SetCallback(50, new ClearCallback((_, target, color) =>
            {
                try
                {
                    this.ClearCalls++;
                    Assert.Equal(this.Exits + (hasGate ? 1 : 0), this.Entries);
                    Assert.Equal(0, this.activePredicate);
                    Assert.Equal(this.exposed.Address, target);
                    this.LastClearColor = Marshal.PtrToStructure<Vector4>(color);
                    this.DuringClear?.Invoke();
                }
                catch (Exception exception)
                {
                    // Rethrow assertions after returning across the COM boundary.
                    this.CallbackFailure = ExceptionDispatchInfo.Capture(exception);
                }
            }));

            var manager = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
            var textures = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
            GC.SuppressFinalize(manager);
            GC.SuppressFinalize(textures);
            typeof(TextureManager).GetField("interfaceManager", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(textures, manager);
            typeof(TextureManager).GetField("dalamudConfiguration", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(textures, new DalamudConfiguration { UseTexturePluginTracking = false });
            var device = this.device.Acquire();
            this.texture = new DrawListTextureWrap(Unsafe.As<nint, ComPtr<ID3D11Device>>(ref device), textures, this, null, "clear")
            {
                ClearColor = new Vector4(0.1f, 0.2f, 0.3f, 0.4f),
            };
            if (hasTarget)
            {
                SetTarget("rtv", this.exposed.Acquire());
                SetTarget("rtvPremultiplied", this.intermediate.Acquire());
            }

            void SetTarget(string name, nint address) =>
                typeof(DrawListTextureWrap).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(this.texture, Unsafe.As<nint, ComPtr<ID3D11RenderTargetView>>(ref address));
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateResource(nint self, nint input, nint options, out nint result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetDescription(nint self, out D3D11_TEXTURE2D_DESC description);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterface(nint self, nint iid, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CheckFeatureSupport(nint self, D3D11_FEATURE feature, nint data, uint size);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetContext(nint self, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetPredication(nint self, out nint predicate, out int value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void SetPredication(nint self, nint predicate, int value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ClearCallback(nint self, nint target, nint color);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DeviceStatus(nint self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GuardCallback(nint self);

        public ImTextureID Handle { get; set; }

        public List<NativeComObject> CreatedTargets { get; } = [];

        public DrawListTextureWrap Texture => this.texture;

        public int Width => 0;

        public int Height => 0;

        public int Entries { get; private set; }

        public int Exits { get; private set; }

        public int RemovalReason { get; set; }

        public int ClearCalls { get; private set; }

        public Vector4 LastClearColor { get; private set; }

        public Action? DuringClear { get; set; }

        public ExceptionDispatchInfo? CallbackFailure { get; private set; }

        public void Draw() => this.texture.Draw(default(ImDrawData));

        public void Dispose()
        {
            this.texture.RealDispose();
            Assert.Equal(this.predicate.Address, this.activePredicate);
            Assert.Equal(1, this.predicateValue);
            NativeComObject[] resources = [.. this.CreatedTargets, this.exposed, this.intermediate, this.gate, this.context, this.device, this.predicate];
            foreach (var item in resources)
            {
                item.Dispose();
                Assert.Equal(1, item.ReferenceCount);
            }
        }
    }
}
