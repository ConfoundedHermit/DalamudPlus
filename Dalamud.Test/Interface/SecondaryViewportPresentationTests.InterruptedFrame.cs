using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Utility;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    public enum InterruptAt
    {
        BuildUi,
        AfterRender,
        AfterPlatformUpdate,
    }

    [Fact]
    public void GlobalDrawFailureForwardsPresentOnceAndDrawsTheNextFrame()
    {
        WithUnpublishedScene((target, hooks, style, scene) =>
        {
            var previousViewport = ImGuiHelpers.MainViewport;
            var events = new List<string>();
            DrawCallback draw = (_, _) => events.Add("draw");
            var pointer = Marshal.GetFunctionPointerForDelegate(draw);
            var builds = 0;
            var retired = 0;
            style.OnApply = () => ImGui.GetIO().Fonts.Build();
            hooks.Manager.Draw += () =>
            {
                events.Add("build");
                AddCallback(NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), pointer, ++builds);
                if (builds >= 3)
                    hooks.Manager.DeferUntilFrameRetired(() => retired++);
                if (builds != 2)
                    throw new InvalidOperationException("Interrupted global Draw");
            };
            hooks.InstallHook("kernelDeviceSwapchainPresentHook", "kernelDeviceSwapchainPresentFallback",
                () => events.Add("native"), () => Assert.Fail("Unexpected Present fallback."));
            var present = hooks.BindDetour<Action<nint>>("KernelDeviceSwapChainPresentDetour");
            try
            {
                present(target.Kernel);
                Assert.True(scene.IsCompletedSuccessfully);
                var backend = Assert.IsType<Dx11Win32Backend>(hooks.Manager.Backend);
                Assert.Equal<string>(["build", "native"], events);
                Assert.False(backend.HasGameSnapshot || backend.IsRenderingTerminated);
                Assert.Equal(1, ImGui.GetCurrentContext().FrameCountEnded);
                Assert.Equal(1, ImGui.GetCurrentContext().FrameCountPlatformEnded);

                present(target.Kernel);
                Assert.Same(backend, hooks.Manager.Backend);
                Assert.Equal<string>(["build", "native", "build", "draw", "native"], events);

                // A successful build resets the retry. Consecutive failures must still
                // settle requests and retire resources even if the subscriber never recovers.
                var queued = hooks.Manager.RunBeforeImGuiRender(() => builds);
                present(target.Kernel);
                Assert.False(backend.IsRenderingTerminated || queued.IsCompleted);
                present(target.Kernel);
                Assert.True(backend.IsRenderingTerminated);
                Assert.True(queued.IsCanceled);
                Assert.False(backend.IsDeviceLost);
                present(target.Kernel);
                Assert.Equal(2, retired);
                Assert.Equal(4, builds);
                Assert.Equal<string>(["build", "native", "build", "draw", "native", "build", "native", "build", "native", "native"], events);
            }
            finally
            {
                hooks.ClearHooks().WaitAsync(Limit).GetAwaiter().GetResult();
                hooks.Manager.Backend?.Dispose();
                ImGuiHelpers.MainViewport = previousViewport;
                GC.KeepAlive(draw);
            }
        });
    }

    [Theory]
    [InlineData(InterruptAt.BuildUi)]
    [InlineData(InterruptAt.AfterRender)]
    [InlineData(InterruptAt.AfterPlatformUpdate)]
    public void InterruptedFrameCompletesImGuiBookkeepingWithoutPublishingOrRepeatingCallbacks(InterruptAt interrupt)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var backend = target.Backend;
            var context = ImGui.GetCurrentContext();
            var draws = new List<int>();
            var dataOffset = (int)Marshal.OffsetOf<ImDrawCmd>("UserCallbackData");
            DrawCallback draw = (_, command) => draws.Add((int)Marshal.ReadIntPtr(command, dataOffset));
            var builds = 0;
            var failures = 0;
            backend.BuildUi += () =>
            {
                AddCallback(NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(draw), ++builds);
                if (builds != 2 || interrupt == InterruptAt.AfterPlatformUpdate)
                    return;

                // Reproduce the native state between Render and platform update without
                // inserting a failure callback into the production render loop.
                if (interrupt == InterruptAt.AfterRender)
                    ImGui.Render();
                Fail();
            };
            backend.PostCopy += () =>
            {
                if (builds == 2 && interrupt == InterruptAt.AfterPlatformUpdate)
                    Fail();
            };

            route.Present();
            var before = route.Manager.RunBeforeImGuiRender(() => draws.Count);
            var after = route.Manager.RunAfterImGuiRender(() => draws.Count);
            route.Present();

            Assert.Equal(1, failures);
            Assert.Equal(2, route.NativeCalls);
            Assert.Equal(2, context.FrameCount);
            Assert.Equal(2, context.FrameCountEnded);
            Assert.Equal(2, context.FrameCountPlatformEnded);
            Assert.Equal(interrupt == InterruptAt.BuildUi ? 1 : 2, context.FrameCountRendered);
            Assert.False(context.WithinFrameScope);
            Assert.False(backend.IsRenderingTerminated);
            Assert.False(backend.HasGameSnapshot);
            Assert.Equal(FrameTimingOutcome.MissingSnapshot, backend.Render(default));
            Assert.False(before.IsCompleted || after.IsCompleted);
            Assert.Equal(1, Assert.Single(draws));

            route.Present();
            Assert.Equal(3, builds);
            Assert.Equal(3, route.NativeCalls);
            Assert.Equal(3, context.FrameCountPlatformEnded);
            Assert.Equal<int>([1, 3], draws);
            Assert.True(before.IsCompletedSuccessfully && after.IsCompletedSuccessfully);
            Assert.Equal(1, before.GetAwaiter().GetResult());
            Assert.Equal(2, after.GetAwaiter().GetResult());
            GC.KeepAlive(draw);

            void Fail()
            {
                failures++;
                throw new InvalidOperationException("Interrupted frame");
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnbalancedFrameSuspendsInputAndPendingWorkWithoutReportingDeviceLoss(bool openWindow)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var backend = target.Backend;
            var builds = 0;
            var retired = 0;
            var suppressed = 0;
            var losses = 0;
            var queued = 0;
            route.Manager.DrawSuppressed += () => suppressed++;
            backend.RendererDeviceLost += _ => losses++;
            backend.BuildUi += () =>
            {
                builds++;
                ImGui.GetIO().WantCaptureMouse = true;
                ImGui.GetIO().WantCaptureKeyboard = true;
                if (openWindow)
                    ImGui.Begin("Unbalanced window", ImGuiWindowFlags.NoSavedSettings);
                else
                    ImGui.BeginGroup();
                throw new InvalidOperationException("Interrupted before balancing the ImGui stack");
            };
            var before = route.Manager.RunBeforeImGuiRender(() => queued++);
            var after = route.Manager.RunAfterImGuiRender(() => queued++);
            var optional = EnqueueOptional(route.Manager, OptionalRenderQueue.Phase.Before, () => true);
            route.Manager.DeferUntilFrameRetired(() => retired++);
            route.Present();

            Assert.True(backend.IsRenderingTerminated);
            Assert.False(backend.IsDeviceLost || backend.IsTargetIncompatible);
            Assert.False(ImGui.GetIO().WantCaptureMouse || ImGui.GetIO().WantCaptureKeyboard);
            Assert.False(backend.HasGameSnapshot);
            Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
            Assert.True(before.IsCanceled && after.IsCanceled);
            Assert.Throws<InvalidOperationException>(() => optional.WaitAsync(Limit, TestContext.Current.CancellationToken).GetAwaiter().GetResult());
            Assert.True(route.Manager.RunAfterImGuiRender(() => queued++).IsCanceled);
            Assert.Equal(0, retired);
            Assert.Equal(1, suppressed);

            // Cleanup must continue even after the game releases its back buffer.
            target.ActiveTexture = 0;
            route.Present();
            Assert.Equal(2, route.NativeCalls);
            Assert.Equal(1, builds);
            Assert.Equal(1, retired);
            Assert.Equal(1, suppressed);
            Assert.Equal(0, queued);
            Assert.Equal(0, losses);
        });
    }
}
