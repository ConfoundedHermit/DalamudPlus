using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Fact]
    public void OnlyConfirmedGameBufferReplacementResetsDisabledEvents()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var admission = new ReShadeEventAdmission(ReShadeHandlingMode.Default);
            SetField(route.Manager, "eventAdmission", admission);
            SetField(route.Manager, "routeChain", target.ActiveChain);
            SetField(route.Manager, "nativeChain", (nint)0x1234);
            SetField(route.Manager, "selectedRoute", new ReShadeRoute(
                SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Late, RouteReason.Ready));
            route.BeforeNative += () =>
            {
                if (route.NativeCalls is 2 or 4)
                    return;

                admission.ExecuteCommandList(1);
                admission.Present(1, 2, 0x1234, true);
                admission.RuntimeEvent(3, 1, 0x1234);
            };

            for (var i = 0; i < 4; i++)
                route.Present();

            Assert.Equal(RouteReason.Disabled, route.Manager.RouteStatus?.Reason);
            var resize = ComMethod<ResizeChain>(target.SwapChain, 13);
            route.NativeResize += () =>
            {
                // The kernel reports recovery in both cases. ReShade can emit the same
                // resize lifecycle pair even on an invalid call with an outstanding reference.
                admission.SwapChainLifecycle(0x1234);
                var result = resize(target.SwapChain, 0, 160, 100, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0);
                if (route.ResizeCalls == 1)
                    Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, result);
                else
                {
                    Assert.Equal(0, result);
                    target.AcquireTexture();
                }

                admission.SwapChainLifecycle(0x1234);
            };

            Assert.Equal(1, route.Resize());
            route.Present();
            Assert.Equal(2, admission.Strikes);
            Assert.Equal(RouteReason.Disabled, route.Manager.RouteStatus?.Reason);
            target.ReleaseTexture();
            Assert.Equal(1, route.Resize());
            Assert.False(admission.IsActive);
            route.Present();
            Assert.Equal(0, admission.Strikes);
            Assert.True(admission.IsActive);
            Assert.Equal(PresentationRoute.Late, route.Manager.RouteStatus?.Route);
        });
    }

    [Theory]
    [InlineData((int)ReShadeHandlingMode.Default, (int)PresentationRoute.Late, false)]
    [InlineData((int)ReShadeHandlingMode.Default, (int)PresentationRoute.Late, true)]
    [InlineData((int)ReShadeHandlingMode.ReShadeAddonPresent, (int)PresentationRoute.Present, false)]
    [InlineData((int)ReShadeHandlingMode.ReShadeAddonPresent, (int)PresentationRoute.Present, true)]
    [InlineData((int)ReShadeHandlingMode.ReShadeAddonReShadeOverlay, (int)PresentationRoute.Overlay, false)]
    [InlineData((int)ReShadeHandlingMode.ReShadeAddonReShadeOverlay, (int)PresentationRoute.Overlay, true)]
    public void ReShadeDrawsOnlyTheAssignedGamePublicationAndFallsBackAfterTwoStrikes(int setting, int selected, bool contended)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var pipeline = target.BindPipelineState(1, 2);
            var choice = (PresentationRoute)selected;
            var order = contended && choice != PresentationRoute.Late ? SwapChainOrder.ReShadeAboveSystem : SwapChainOrder.ReShadeAboveNvPresent;
            var admission = new ReShadeEventAdmission((ReShadeHandlingMode)setting);
            var manager = route.Manager;
            const nint native = 0x1234; // Opaque inner identity, never a DXGI interface.
            SetField(manager, "eventAdmission", admission);
            SetField(manager, "routeChain", target.ActiveChain);
            SetField(manager, "nativeChain", native);
            SetField(manager, "selectedRoute", new ReShadeRoute(order, choice, RouteReason.Ready));

            var execute = Bind<ReShadeAddonInterface.ExecuteCommandListDelegate>("ExecuteCommandList");
            var present = Bind<ReShadeAddonInterface.PresentDelegate>("Present");
            var runtime = choice == PresentationRoute.Present ? null :
                Bind<ReShadeAddonInterface.RuntimeDelegate>(choice == PresentationRoute.Late ? "ReShadePresent" : "ReShadeOverlay");

            // Give the queue, command list, swap chain and runtime stable, distinct addresses.
            // The first two have no methods. Only the runtime may supply the command queue.
            var objects = GC.AllocateArray<nint>(4, pinned: true);
            using var chainApi = new BackendConstructionTests.NativeComObject(3);
            using var runtimeApi = new BackendConstructionTests.NativeComObject(9);
            chainApi.SetCallback(0, new ReShadeObjectMethod(_ => native));
            runtimeApi.SetCallback(0, new ReShadeObjectMethod(_ => native));
            runtimeApi.SetCallback(8, new ReShadeObjectMethod(_ => Marshal.UnsafeAddrOfPinnedArrayElement(objects, 0)));
            objects[2] = Marshal.ReadIntPtr(chainApi.Address);
            objects[3] = Marshal.ReadIntPtr(runtimeApi.Address);

            var frame = 0;
            var source = PresentationRoute.Game;
            var draws = new List<(int Frame, PresentationRoute Source)>();
            var guarded = true;
            DrawCallback draw = (_, _) =>
            {
                guarded &= ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread &&
                           manager.IsCurrentThreadInPresent && target.Backend.IsSnapshotLockHeld;
                draws.Add((frame, source));
            };
            var callback = Marshal.GetFunctionPointerForDelegate(draw);
            target.Backend.BuildUi += () =>
            {
                source = PresentationRoute.Game;
                AddCallback(NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), callback, ++frame);
            };
            var nested = false;
            route.BeforeNative += () =>
            {
                pipeline.AssertRestored();
                if (frame == 2 && !nested)
                {
                    nested = true;
                    route.Present();
                    nested = false;
                    Assert.Single(draws);
                }

                if (frame == 3)
                {
                    if (contended)
                    {
                        DispatchUnderContention();
                        Dispatch(); // Even after guard release, a second attempt is forbidden.
                    }
                }
                else
                {
                    Dispatch();
                    if (frame == 5)
                        Dispatch();
                }

                pipeline.AssertRestored();
            };

            route.Present(); // The first complete delivery can only qualify a future publication.
            Assert.Equal((1, PresentationRoute.Game), Assert.Single(draws));
            Assert.True(admission.IsActive);
            var before = manager.RunBeforeImGuiRender(() => draws.Count);
            var after = manager.RunAfterImGuiRender(() => draws.Count);
            using (ThreadSafety.EnterFramework())
            using (ThreadSafety.EnterFramework())
            {
                route.Present();
                Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            }

            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            Assert.True(before.IsCompletedSuccessfully && after.IsCompletedSuccessfully);
            Assert.Equal(1, before.GetAwaiter().GetResult());
            Assert.Equal(2, after.GetAwaiter().GetResult());
            Assert.Equal((2, choice), draws[1]);
            Assert.Equal(1, admission.Deliveries);
            Assert.False(target.Backend.HasGameSnapshot);
            var deferred = manager.RunAfterImGuiRender(() => draws.Count);
            route.Present(); // Missing or contended.
            Dispatch(); // A late callback cannot recover the expired publication.
            Assert.False(deferred.IsCompleted);
            Assert.Equal(2, draws.Count);
            Assert.Equal(
                contended ? ReShadeEventAdmission.Failure.Contended | ReShadeEventAdmission.Failure.AmbiguousRepeat :
                    ReShadeEventAdmission.Failure.Missing, admission.LastStrike);
            route.Present(); // Requalify on the game route.
            Assert.True(deferred.IsCompletedSuccessfully);
            Assert.Equal(3, deferred.GetAwaiter().GetResult());
            Assert.True(admission.IsActive);
            route.Present(); // Repeated delivery after a successful draw.
            Assert.Equal(ReShadeEventAdmission.Failure.AmbiguousRepeat, admission.LastStrike);
            route.Present();
            Assert.Equal(2, admission.Strikes);
            Assert.False(admission.IsActive);
            Assert.Equal(RouteReason.Disabled, manager.RouteStatus?.Reason);
            Assert.Equal<(int, PresentationRoute)>(
                [(1, PresentationRoute.Game), (2, choice), (4, PresentationRoute.Game), (5, choice), (6, PresentationRoute.Game)], draws);
            Assert.True(guarded);
            Assert.Equal(6, frame);
            Assert.Equal(7, route.NativeCalls);
            GC.KeepAlive(draw);

            void Dispatch()
            {
                var api = MemoryMarshal.Cast<nint, ReShadeAddonInterface.ApiObject>(objects.AsSpan());
                execute(ref api[0], ref api[1]);
                source = PresentationRoute.Present;
                present(ref api[0], ref api[2], [], [], []);
                source = choice;
                runtime?.Invoke(ref MemoryMarshal.Cast<nint, ReShadeAddonInterface.EffectRuntime>(objects.AsSpan())[3]);
            }

            void DispatchUnderContention()
            {
                using var entered = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var timedOut = false;
                var owner = new Thread(() =>
                {
                    using var guard = ThreadSafety.NativeFrameworkRenderSyncRoot.EnterScope();
                    entered.Set();
                    timedOut = !release.Wait(Limit);
                }) { IsBackground = true };
                owner.Start();
                try
                {
                    Assert.True(entered.Wait(Limit));
                    Dispatch();
                }
                finally
                {
                    release.Set();
                    Assert.True(owner.Join(Limit));
                }

                Assert.False(timedOut, "Event callback waited on framework admission.");
            }

            T Bind<T>(string name) where T : Delegate =>
                typeof(InterfaceManager).GetMethod("ReShadeAddonInterfaceOn" + name, PrivateInstance)!.CreateDelegate<T>(manager);
        });
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint ReShadeObjectMethod(nint self);
}
