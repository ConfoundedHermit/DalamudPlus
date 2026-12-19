using System;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.Utility;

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
        RunOnThread(() => Assert.Throws<NullReferenceException>(() => presentation.Present()));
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

        RunOnThread(() => Assert.Throws<NullReferenceException>(() => presentation.Present()));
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
    /// Exercises clearing and early returns through a controlled immediate context.
    /// </summary>
    private sealed class DrawFixture : IDalamudTextureWrap
    {
        private readonly NativeComObject device = new(41);
        private readonly NativeComObject context = new(51);
        private readonly NativeComObject gate = new(5);
        private readonly NativeComObject exposed = new(3);
        private readonly NativeComObject intermediate = new(3);
        private readonly DrawListTextureWrap texture;

        public DrawFixture(bool hasTarget = true, bool hasGate = true)
        {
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
            this.context.SetCallback(50, new ClearCallback((_, target, color) =>
            {
                try
                {
                    this.ClearCalls++;
                    Assert.Equal(this.Exits + (hasGate ? 1 : 0), this.Entries);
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
        private delegate int QueryInterface(nint self, nint iid, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CheckFeatureSupport(nint self, D3D11_FEATURE feature, nint data, uint size);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetContext(nint self, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ClearCallback(nint self, nint target, nint color);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DeviceStatus(nint self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GuardCallback(nint self);

        public ImTextureID Handle => default;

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
            foreach (var item in new[] { this.exposed, this.intermediate, this.gate, this.context, this.device })
            {
                item.Dispose();
                Assert.Equal(1, item.ReferenceCount);
            }
        }
    }
}
