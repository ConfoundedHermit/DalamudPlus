using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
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
            route.Manager.DeferUntilFrameRetired(() => retired++);
            route.Present();

            Assert.True(backend.IsRenderingTerminated);
            Assert.False(backend.IsDeviceLost || backend.IsTargetIncompatible);
            Assert.False(ImGui.GetIO().WantCaptureMouse || ImGui.GetIO().WantCaptureKeyboard);
            Assert.False(backend.HasGameSnapshot);
            Assert.Equal(FrameTimingOutcome.Suspended, backend.Render(default));
            Assert.True(before.IsCanceled && after.IsCanceled);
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
