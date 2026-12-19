using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void KernelResizeMatchesChainBeforeNotificationAndRechecksTheActualTarget(byte nativeStatus)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var hooks = new InterfaceShutdownTests.ShutdownFixture();
            var events = new List<string>();
            var backend = target.Backend;
            var kernel = target.Kernel;
            hooks.SetField("backend", backend);
            hooks.SetField("getResizingChain", (Func<nint>)(() => kernel));
            hooks.SetField("getGameTarget", (Func<(nint, nint, nint)>)target.GetGameTarget);
            hooks.Manager.ResizeBuffers += () => events.Add(backend.IsResizeInProgress ? "notify" : "late");
            var resize = hooks.BindDetour<Func<nint, byte>>("KernelSwapChainResizeDetour");
            hooks.InstallHook("kernelSwapChainResizeHook", "kernelSwapChainResizeFallback", () =>
            {
                events.Add(backend.IsResizeInProgress ? "resize" : "foreign");
                if (backend.IsResizeInProgress)
                {
                    Assert.False(backend.HasGameSnapshot);
                    Assert.False(backend.TryReadViewportBackBuffer(0, _ => Assert.Fail("Read during resize.")));
                    // A failed setup can leave a non-null texture until the caller destroys it.
                    target.ActiveTexture = target.Texture;
                }
            }, () => Assert.Fail("Unexpected late callback."), nativeStatus);

            backend.Step();
            Assert.True(backend.HasGameSnapshot);
            Assert.Equal(nativeStatus, resize(kernel + 1));
            Assert.True(backend.HasGameSnapshot);
            target.ActiveTexture = 0;
            Assert.Equal(nativeStatus, resize(kernel));
            Assert.Equal<string>(["foreign", "notify", "resize"], events);
            Assert.False(backend.IsResizeInProgress);
            Assert.False(backend.HasGameSnapshot);
            if (nativeStatus == 0)
            {
                Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
                target.ActiveTexture = 0;
                var read = route.Manager.RunBeforeImGuiRender(() => target.ActiveTexture);
                route.Present();
                Assert.False(read.IsCompleted);
                target.ActiveTexture = target.Texture;
                route.Present();
                Assert.True(read.IsCompletedSuccessfully);
                Assert.Equal(target.Texture, read.GetAwaiter().GetResult());
            }
            else
            {
                Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
                Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));
            }

            hooks.ClearHooks().WaitAsync(Limit).GetAwaiter().GetResult();
        });
    }

    [Fact]
    public void NestedGameResizeAndInterruptedNativeReturnReleaseEveryScopeOnce()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var backend = target.Backend;
            var notifications = 0;
            var outerResumedWithScope = false;
            route.Manager.ResizeBuffers += () => notifications++;
            var interrupted = new InvalidOperationException("Interrupted native resize");
            route.NativeResize += () =>
            {
                Assert.True(backend.IsResizeInProgress);
                Assert.Equal(route.ResizeCalls, notifications);
                if (route.ResizeCalls == 1)
                {
                    Assert.Equal(1, route.Resize());
                    outerResumedWithScope = backend.IsResizeInProgress;
                }
                else if (route.ResizeCalls == 3)
                {
                    throw interrupted;
                }
            };

            route.Present();
            Assert.Equal(1, route.Resize());
            Assert.Equal(2, route.ResizeCalls);
            Assert.True(outerResumedWithScope);
            Assert.False(backend.IsResizeInProgress);
            route.Present();
            Assert.Equal(2, route.Manager.CumulativePresentCalls);
            Assert.Same(interrupted, Assert.Throws<InvalidOperationException>(() => route.Resize()));
            Assert.False(backend.IsResizeInProgress);
            Assert.Equal(3, notifications);
            Assert.Equal(3, route.ResizeCalls);
            Assert.False(backend.HasGameSnapshot);
            route.Present();
            Assert.Equal(3, route.Manager.CumulativePresentCalls);
        });
    }

    [Fact]
    public void GameResizeDrainsReadersBeforeNotificationAndShutdownDrainsNativeReturn()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var hooks = new InterfaceShutdownTests.ShutdownFixture();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var backend = target.Backend;
            var notifications = 0;
            hooks.SetField("backend", backend);
            hooks.SetField("getResizingChain", (Func<nint>)(() => target.Kernel));
            hooks.SetField("getGameTarget", (Func<(nint, nint, nint)>)target.GetGameTarget);
            hooks.Manager.ResizeBuffers += () => Interlocked.Increment(ref notifications);
            var hook = hooks.InstallHook("kernelSwapChainResizeHook", "kernelSwapChainResizeFallback", () =>
            {
                entered.Set();
                Assert.True(release.Wait(Limit));
            }, () => Assert.Fail("Unexpected late resize."), 1);
            var resize = hooks.BindDetour<Func<nint, byte>>("KernelSwapChainResizeDetour");
            Task<byte>? replacing = null;
            try
            {
                backend.Step();
                Assert.True(backend.TryReadViewportBackBuffer(ImGui.GetMainViewport().ID, _ =>
                {
                    replacing = Task.Factory.StartNew(() => resize(target.Kernel),
                        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Assert.True(SpinWait.SpinUntil(() => backend.IsResizeInProgress, Limit));
                    Assert.Equal(0, Volatile.Read(ref notifications));
                    Assert.False(entered.IsSet);
                }));
                Assert.True(entered.Wait(Limit));
                Assert.Equal(1, notifications);
                Assert.False(hooks.ClearHooks().IsCompleted);
                Assert.False(hook.IsDisposed);
            }
            finally
            {
                release.Set();
                if (replacing is not null)
                    Assert.Equal(1, replacing.WaitAsync(Limit).GetAwaiter().GetResult());
                hooks.ClearHooks().WaitAsync(Limit).GetAwaiter().GetResult();
            }

            Assert.True(hook.IsDisposed);
            Assert.False(backend.IsResizeInProgress);
            Assert.False(backend.HasGameSnapshot);
        });
    }
}
