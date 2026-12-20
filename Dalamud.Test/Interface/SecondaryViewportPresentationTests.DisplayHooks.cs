using System;
using System.Linq;
using System.Numerics;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;
using Dalamud.Hooking.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;

using Xunit;

using DisplayHooks = Dalamud.Interface.Internal.InterfaceManager.DisplayHooks;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DisplayInstallationIsForwardOnlyUntilActivatedAndDrainsIndependently(bool useVTable, bool replaceDuringSetup)
    {
        WithUnpublishedScene((target, fixture, style, scene) =>
        {
            using var methods = new NativeModuleFixture(["Present", "ResizeBuffers"], null, returnValue: DXGI.DXGI_ERROR_INVALID_CALL);
            using var proxy = new SwapChainProxyFixture(target.SwapChain);
            var present = NativeLibrary.GetExport(methods.Handle, "Present");
            var resize = NativeLibrary.GetExport(methods.Handle, "ResizeBuffers");
            proxy.SetSlot(8, present);
            proxy.SetSlot(13, resize);
            var originalTable = Marshal.ReadIntPtr(proxy.Address);
            var mode = useVTable ? SwapChainHelper.HookMode.VTable : SwapChainHelper.HookMode.ByteCode;
            var notifications = 0;
            var reads = 0;
            var resizeResult = 0;
            var resizeEnabled = false;
            var presentEnabled = false;
            Delegate? lateResize = null;
            target.ActiveChain = proxy.Address;
            fixture.Manager.ResizeBuffers += () => notifications++;
            fixture.SetField("getGameTarget", (Func<(nint, nint, nint)>)(() =>
            {
                // Simulate a chain replacement between enabling the two hooks. Exercise the
                // installed inline resize entry and keep a caller that already read the detour.
                if (++reads == 2 && replaceDuringSetup)
                {
                    if (!useVTable)
                    {
                        var resizeHook = HookManager.TrackedHooks.Values.Single(info => info.Address == resize);
                        resizeEnabled = resizeHook.Hook.IsEnabled;
                        presentEnabled = HookManager.TrackedHooks.Values.Single(info => info.Address == present).Hook.IsEnabled;
                        lateResize = resizeHook.Delegate;
                        resizeResult = ComMethod<ResizeChain>(proxy.Address, 13)(proxy.Address, 0, 0, 0, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0);
                    }

                    target.ActiveChain = target.SwapChain;
                }

                return target.GetGameTarget();
            }));

            using var inspection = proxy.Inspect();
            Assert.Equal(SwapChainOrder.ReShadeAboveSystem, inspection.Order);
            var previousReferences = proxy.ReferenceCount;
            var installed = DisplayHooks.TryInstall(fixture.Manager, inspection, mode, false, 0, out var hooks, out var rollback);
            try
            {
                Assert.Equal(2, reads);
                Assert.Equal(!replaceDuringSetup, installed);
                if (replaceDuringSetup)
                {
                    Assert.Null(hooks);
                }
                else
                {
                    Assert.NotNull(hooks);
                    Assert.False(hooks.IsReady);
                    Assert.Equal(proxy.Address, hooks.DisplayChain);
                    Assert.Equal(proxy.Address, hooks.GameChain);
                    Assert.Equal(useVTable, Marshal.ReadIntPtr(proxy.Address) != originalTable);
                    Assert.Equal(!useVTable, IsTracked(present));
                    Assert.Equal(!useVTable, IsTracked(resize));
                    if (!useVTable)
                    {
                        Assert.Throws<InvalidOperationException>(() => HookManager.FollowJmp(present));
                        Assert.Throws<InvalidOperationException>(() => HookManager.FollowJmp(resize));
                    }

                    var callPresent = BindDisplayMethod<PresentChain>(proxy.GetSlot(8));
                    var callResize = BindDisplayMethod<ResizeChain>(proxy.GetSlot(13));
                    CheckForwarding(proxy.Address);
                    Assert.Equal(2, reads);
                    hooks.Activate();
                    Assert.True(hooks.IsReady);
                    var afterActivation = reads;
                    CheckForwarding(0);
                    CheckForwarding(target.SwapChain);
                    Assert.Equal(afterActivation, reads);

                    void CheckForwarding(nint chain)
                    {
                        Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, callPresent(chain, 1, 0));
                        Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, callResize(chain, 0, 0, 0, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0));
                        Assert.Equal(0, notifications);
                    }
                }
            }
            finally
            {
                rollback.WaitAsync(Limit).GetAwaiter().GetResult();
                if (hooks != null)
                {
                    var stop = hooks.Stop();
                    Assert.Same(stop, hooks.Stop());
                    stop.WaitAsync(Limit).GetAwaiter().GetResult();
                    Assert.False(hooks.IsReady);
                    Assert.Throws<InvalidOperationException>(hooks.Activate);
                }
            }

            Assert.Equal(previousReferences, proxy.ReferenceCount);
            Assert.Equal(originalTable, Marshal.ReadIntPtr(proxy.Address));
            Assert.True(inspection.GameMethods.Verified);
            Assert.False(IsTracked(present));
            Assert.False(IsTracked(resize));
            Assert.Equal(present, HookManager.FollowJmp(present));
            Assert.Equal(resize, HookManager.FollowJmp(resize));
            if (replaceDuringSetup && !useVTable)
            {
                Assert.True(resizeEnabled);
                Assert.False(presentEnabled);
                Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, resizeResult);
                Assert.NotNull(lateResize);
                var callLate = BindDisplayMethod<ResizeChain>(Marshal.GetFunctionPointerForDelegate(lateResize));
                Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, callLate(proxy.Address, 0, 0, 0, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0));
                Assert.Equal(0, notifications);
                GC.KeepAlive(lateResize);
            }

            Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, ComMethod<PresentChain>(proxy.Address, 8)(proxy.Address, 0, 0));
            Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, ComMethod<ResizeChain>(proxy.Address, 13)(proxy.Address, 0, 0, 0, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0));

            // The first kernel call after rollback must publish and draw without a display hook.
            target.ActiveChain = target.SwapChain;
            var kernel = target.GetGameTarget().Kernel;
            var previousViewport = ImGuiHelpers.MainViewport;
            var presents = 0;
            var resizes = 0;
            var draws = 0;
            DrawCallback draw = (_, _) => draws++;
            var callback = Marshal.GetFunctionPointerForDelegate(draw);
            style.OnApply = () => ImGui.GetIO().Fonts.Build();
            fixture.Manager.Draw += () =>
                AddCallback(NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), callback, 1);
            fixture.InstallHook("kernelDeviceSwapchainPresentHook", "kernelDeviceSwapchainPresentFallback",
                () => presents++, () => Assert.Fail("Unexpected Present fallback."));
            fixture.InstallHook("kernelSwapChainResizeHook", "kernelSwapChainResizeFallback",
                () => resizes++, () => Assert.Fail("Unexpected resize fallback."), 1);
            var gamePresent = fixture.BindDetour<Action<nint>>("KernelDeviceSwapChainPresentDetour");
            var gameResize = fixture.BindDetour<Func<nint, byte>>("KernelSwapChainResizeDetour");
            try
            {
                Assert.Null(fixture.Manager.Backend);
                Assert.False(scene.IsCompleted);
                gamePresent(kernel);
                Assert.True(scene.IsCompletedSuccessfully);
                Assert.Same(fixture.Manager, scene.GetAwaiter().GetResult().Manager);
                Assert.Equal(1, draws);
                Assert.Equal(1, gameResize(kernel));
                gamePresent(kernel);
                Assert.Equal(1, notifications);
                Assert.Equal(1, resizes);
                Assert.Equal(2, presents);
                Assert.Equal(2, draws);
            }
            finally
            {
                fixture.ClearHooks().WaitAsync(Limit).GetAwaiter().GetResult();
                fixture.Manager.Backend?.Dispose();
                ImGuiHelpers.MainViewport = previousViewport;
                GC.KeepAlive(draw);
            }
        });

        static bool IsTracked(nint method) =>
            HookManager.Unhookers.ContainsKey(method) || HookManager.TrackedHooks.Values.Any(info => info.Address == method);
    }

    [Fact]
    public void LegacyByteCodeRequiresVerifiedOwnerAndLeavesDxgiPresentUntouched()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(createBackend: false);
            using var fixture = new InterfaceShutdownTests.ShutdownFixture();
            using var methods = new NativeModuleFixture(["Present", "ResizeBuffers", "OnPresent"], null, returnValue: 17);
            using var proxy = new SwapChainProxyFixture(target.SwapChain);
            var present = NativeLibrary.GetExport(methods.Handle, "Present");
            var resize = NativeLibrary.GetExport(methods.Handle, "ResizeBuffers");
            var legacy = NativeLibrary.GetExport(methods.Handle, "OnPresent");
            proxy.SetSlot(8, present);
            proxy.SetSlot(13, resize);
            target.ActiveChain = proxy.Address;
            fixture.SetField("getGameTarget", (Func<(nint, nint, nint)>)target.GetGameTarget);
            using var unowned = proxy.Inspect();
            using var owned = SwapChainInspection.Inspect(
                proxy.Address, SwapChainProxyFixture.Module,
                (chain, address) => address == legacy ? proxy.Resolve(chain, present) : proxy.Resolve(chain, address));
            Assert.True(owned.DisplayMethodsVerified, owned.Reason);
            Assert.False(unowned.IsDirectReShadeMethod(legacy));
            Assert.True(owned.IsDirectReShadeMethod(legacy));
            var references = proxy.ReferenceCount;
            CheckRefused(unowned, SwapChainHelper.HookMode.ByteCode, legacy);
            CheckRefused(owned, SwapChainHelper.HookMode.VTable, legacy);
            CheckRefused(owned, SwapChainHelper.HookMode.ByteCode, present);

            var installed = DisplayHooks.TryInstall(fixture.Manager, owned, SwapChainHelper.HookMode.ByteCode, false, legacy, out var hooks, out var cleanup);
            cleanup.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.True(installed);
            Assert.NotNull(hooks);
            try
            {
                Assert.Contains(HookManager.TrackedHooks.Values, info => info.Address == legacy && info.Hook.IsEnabled);
                Assert.Contains(HookManager.TrackedHooks.Values, info => info.Address == resize && info.Hook.IsEnabled);
                Assert.DoesNotContain(HookManager.TrackedHooks.Values, info => info.Address == present);
                Assert.Equal(17, ComMethod<PresentChain>(proxy.Address, 8)(proxy.Address, 0, 0));
                var onPresent = Marshal.GetDelegateForFunctionPointer<LegacyHandler>(legacy);
                onPresent(proxy.Address, 0, 0);
                hooks.Activate();
                onPresent(target.SwapChain, 0, 0);
            }
            finally
            {
                hooks.Stop().WaitAsync(Limit).GetAwaiter().GetResult();
            }

            Assert.Equal(references, proxy.ReferenceCount);
            Assert.DoesNotContain(HookManager.TrackedHooks.Values, info => info.Address == legacy || info.Address == resize);

            void CheckRefused(SwapChainInspection inspection, SwapChainHelper.HookMode mode, nint address)
            {
                var success = DisplayHooks.TryInstall(fixture.Manager, inspection, mode, false, address, out var rejected, out var rollback);
                (rejected?.Stop() ?? rollback).WaitAsync(Limit).GetAwaiter().GetResult();
                Assert.False(success);
                Assert.Equal(references, proxy.ReferenceCount);
            }
        });
    }

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void LegacyHandler(nint chain, uint flags, nint parameters);

    [Fact]
    public void UnwrappedDisplayRouteHooksOnlyTheSystemChainAndRejectsChangedGameIdentity()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(createBackend: false);
            using var fixture = new InterfaceShutdownTests.ShutdownFixture();
            using var proxy = new SwapChainProxyFixture(target.SwapChain);
            using var inspection = proxy.Inspect();
            Assert.True(inspection.DisplayMethodsVerified, inspection.Reason);
            var gameTable = Marshal.ReadIntPtr(proxy.Address);
            var systemTable = Marshal.ReadIntPtr(target.SwapChain);
            target.ActiveChain = proxy.Address;
            fixture.SetField("getGameTarget", (Func<(nint, nint, nint)>)target.GetGameTarget);
            Assert.True(DisplayHooks.TryInstall(fixture.Manager, inspection, SwapChainHelper.HookMode.VTable, true, 0, out var hooks, out var rollback));
            try
            {
                Assert.True(rollback.IsCompletedSuccessfully);
                Assert.Equal(proxy.Address, hooks.GameChain);
                Assert.Equal(target.SwapChain, hooks.DisplayChain);
                Assert.Equal(gameTable, Marshal.ReadIntPtr(proxy.Address));
                Assert.NotEqual(systemTable, Marshal.ReadIntPtr(target.SwapChain));
                target.ActiveChain = target.SwapChain;
                Assert.Throws<InvalidOperationException>(hooks.Activate);
                Assert.False(hooks.IsReady);
            }
            finally
            {
                hooks.Stop().WaitAsync(Limit).GetAwaiter().GetResult();
            }

            Assert.Equal(systemTable, Marshal.ReadIntPtr(target.SwapChain));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnwrappedSystemPresentDrawsOneGamePublicationAndSharesKernelResize(bool useClientSize)
    {
        RunOnOwner(() =>
        {
            // The backend keeps the outer proxy for window queries and draws to the game's WARP texture.
            using var proxy = new SwapChainProxyFixture(0);
            using var target = new GameTargetFixture(createBackend: false);
            proxy.Inner = target.SwapChain;
            var describe = ComMethod<ReadChainDescription>(target.SwapChain, 12);
            proxy.SetCallback(12, new ReadChainDescription((nint _, out DXGI_SWAP_CHAIN_DESC result) =>
                describe(target.SwapChain, out result)));
            proxy.SetCallback(11, new GameFullscreen((nint _, out int fullscreen, nint _) =>
            {
                fullscreen = 0;
                return 0;
            }));
            target.ActiveChain = proxy.Address;
            target.CreateBackend(false);
            using var inspection = proxy.Inspect();
            using var route = new GameRouteFixture(target);
            var installed = DisplayHooks.TryInstall(route.Manager, inspection, SwapChainHelper.HookMode.VTable, true, 0, out var hooks, out var rollback);
            rollback.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.True(installed, inspection.Reason);
            Assert.NotNull(hooks);
            SetField(route.Manager, "routeChain", proxy.Address);
            SetField(route.Manager, "displayHooks", hooks);
            hooks.Activate();
            var table = Marshal.ReadIntPtr(target.SwapChain);
            var present = BindDisplayMethod<PresentChain>(Marshal.ReadIntPtr(table, 8 * nint.Size));
            var resize = BindDisplayMethod<ResizeChain>(Marshal.ReadIntPtr(table, 13 * nint.Size));
            var notifications = 0;
            var builds = 0;
            var draws = 0;
            var skip = false;
            var initial = route.Manager.RunBeforeImGuiRender(() => draws);
            Assert.False(initial.IsCompleted);
            Assert.True(present(target.SwapChain, 0, 0) >= 0);
            Assert.True(initial.IsCompletedSuccessfully);
            Assert.Equal(0, initial.GetAwaiter().GetResult());
            Assert.False(target.Backend.HasGameSnapshot);
            DrawCallback draw = (_, _) => draws++;
            var callback = Marshal.GetFunctionPointerForDelegate(draw);
            target.Backend.BuildUi += () =>
            {
                builds++;
                AddCallback(NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), callback, builds);
            };
            route.Manager.ResizeBuffers += () => notifications++;
            route.BeforeNative += () =>
            {
                if (skip)
                    return;

                Assert.True(target.Backend.HasGameSnapshot);
                Assert.Equal(builds - 1, draws);
                Assert.True(present(target.SwapChain, 0, DXGI.DXGI_PRESENT_TEST) >= 0);
                Assert.Equal(builds - 1, draws);
                Assert.True(present(target.SwapChain, 0, 0) >= 0);
                Assert.Equal(builds, draws);
                Assert.False(target.Backend.HasGameSnapshot);
                Assert.True(present(target.SwapChain, 0, 0) >= 0);
                Assert.Equal(builds, draws);
            };
            route.NativeResize += () =>
            {
                Assert.True(target.Backend.IsResizeInProgress);
                Assert.Equal(2, notifications);
                Assert.Equal(0, resize(target.SwapChain, 0, 230, 110, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0));
                target.AcquireTexture();
            };

            var before = route.Manager.RunBeforeImGuiRender(() => draws);
            var after = route.Manager.RunAfterImGuiRender(() => draws);
            route.Present();
            Assert.True(before.IsCompletedSuccessfully && after.IsCompletedSuccessfully);
            Assert.Equal(0, before.GetAwaiter().GetResult());
            Assert.Equal(1, after.GetAwaiter().GetResult());

            // A second display Present outside the kernel call must not consume the next frame's copies.
            var nextBefore = route.Manager.RunBeforeImGuiRender(() => draws);
            var nextAfter = route.Manager.RunAfterImGuiRender(() => draws);
            Assert.True(present(target.SwapChain, 0, 0) >= 0);
            Assert.False(nextBefore.IsCompleted);
            Assert.False(nextAfter.IsCompleted);

            // A standalone resize with the game's live reference fails. Reacquire the surviving target.
            Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, resize(target.SwapChain, 0, 210, 115, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0));
            Assert.Equal(1, notifications);
            route.Present();
            Assert.True(nextBefore.IsCompletedSuccessfully && nextAfter.IsCompletedSuccessfully);
            Assert.Equal(1, nextBefore.GetAwaiter().GetResult());
            Assert.Equal(2, nextAfter.GetAwaiter().GetResult());
            Assert.Equal(new Vector2(160, 100), ImGui.GetIO().DisplaySize);

            target.ReleaseTexture();
            Assert.Equal(1, route.Resize());
            Assert.Equal(2, notifications);
            route.Present();
            Assert.Equal(new Vector2(230, 110), ImGui.GetIO().DisplaySize);
            Assert.Equal(3, builds);
            Assert.Equal(3, draws);
            Assert.Equal(3, route.NativeCalls);
            Assert.False(target.Backend.ObserveGameTextureReplacement());

            // Test both same-size and client-size replacements. Do not even AddRef a stale kernel
            // texture token. Resume with DXGI's actual size after the game publishes the buffer.
            target.ReleaseTexture();
            Assert.Equal(0, resize(target.SwapChain, 0, useClientSize ? 0u : 230u, useClientSize ? 0u : 110u, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0));
            Assert.Equal(0, describe(target.SwapChain, out var actual));
            var size = new Vector2(actual.BufferDesc.Width, actual.BufferDesc.Height);
            Assert.True(size.X > 0 && size.Y > 0);
            Assert.Equal(useClientSize, size != new Vector2(230, 110));
            Assert.Equal(3, notifications);
            target.ActiveTexture = 1;
            skip = true;
            route.Present();
            Assert.Equal(3, builds);
            target.AcquireTexture();
            skip = false;
            route.Present();
            Assert.Equal(4, draws);
            Assert.Equal(size, ImGui.GetIO().DisplaySize);
            Assert.True(target.Backend.ObserveGameTextureReplacement());
            Assert.False(target.Backend.ObserveGameTextureReplacement());

            // Losing a previously verified display callback must not keep starving the UI.
            skip = true;
            route.Present();
            Assert.Equal(4, draws);
            route.Present();
            Assert.Equal(5, draws);
            Assert.Equal(6, builds);
            GC.KeepAlive(draw);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingDisplayValidationExpiresWithItsInstallationEvenWhenAnAddressIsReused(bool retireDuringLookup)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var other = new GameTargetFixture(createBackend: false);
            using var route = new GameRouteFixture(target);
            route.InstallDisplayPresent();
            var hooks = Assert.IsType<DisplayHooks>(typeof(InterfaceManager).GetField("displayHooks", PrivateInstance)!.GetValue(route.Manager));
            var refresh = typeof(InterfaceManager).GetMethod("RefreshPresentationRoute", PrivateInstance)!
                .CreateDelegate<Action<IFramework>>(route.Manager);
            var retire = false;
            var notifications = 0;
            var builds = 0;
            var forwards = 0;
            route.Manager.ResizeBuffers += () => notifications++;
            target.Backend.BuildUi += () => builds++;
            SetField(route.Manager, "getGameTarget", (Func<(nint, nint, nint)>)(() =>
            {
                var sample = target.GetGameTarget();
                if (retire && retireDuringLookup)
                    ReplaceChain();
                return sample;
            }));
            var resize = route.InstallDisplayResize(() =>
            {
                forwards++;
                if (retire && !retireDuringLookup)
                    ReplaceChain();
            }, 0);

            // A missing buffer followed by a mismatched texture must keep the original display
            // chain available for validation, even after the route stopped receiving Present.
            target.ActiveTexture = 0;
            Assert.Equal(0, resize(target.SwapChain));
            target.ActiveTexture = other.Texture;
            SetField(route.Manager, "displayUnavailable", true);
            refresh(null!);
            Assert.True(hooks.IsReady);
            route.Present();
            Assert.Equal(0, builds);
            Assert.False(target.Backend.IsTargetIncompatible);

            // Retire the installation during an admitted callback, either as it samples the
            // old chain or after announcing the resize. It must never mark the next route.
            retire = true;
            Assert.Equal(0, resize(target.SwapChain));
            Assert.False(hooks.IsReady);
            hooks.Stop().WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(2, forwards);
            Assert.Equal(retireDuringLookup ? 1 : 2, notifications);

            // A game-only chain can now reuse the address without a display hook.
            target.ActiveChain = target.SwapChain;
            target.ActiveTexture = target.Texture;
            route.Present();
            Assert.Equal(1, builds);
            Assert.Equal(2, route.NativeCalls);

            void ReplaceChain()
            {
                retire = false;
                target.ActiveChain = other.SwapChain;
                refresh(null!);
            }
        });
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void DisplayResizeChecksTheRetainedDeviceBeforeTheNextMissingTarget(bool nested, bool removed, bool retire)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var forwards = 0;
            var notifications = 0;
            const int status = DXGI.DXGI_ERROR_DEVICE_RESET;
            var present = route.InstallDisplayPresent();
            var stop = typeof(InterfaceManager).GetMethod("StopPresentationRoute", PrivateInstance)!.CreateDelegate<Action>(route.Manager);
            var resize = route.InstallDisplayResize(() =>
            {
                if (++forwards == 2 && retire)
                    stop();
            }, status);
            route.Manager.ResizeBuffers += () => notifications++;
            void DisplayPresent() => Assert.Equal(0, present(target.SwapChain, 0, 0));
            route.BeforeNative += DisplayPresent;
            Assert.False(FrameTimingRecorder.Instance.IsEnabled);
            route.Present();
            if (retire)
                route.BeforeNative -= DisplayPresent;

            target.ActiveTexture = 0;
            var checks = 0;
            using var renderer = new BackendConstructionTests.NativeComObject(40);
            renderer.SetCallback(39, new GetDeviceRemovedReasonCallback(_ =>
            {
                checks++;
                return removed ? DXGI.DXGI_ERROR_DEVICE_REMOVED : 0;
            }));
            var write = PointerWriter(target.Backend.GetType(), "device");
            try
            {
                write(target.Backend, renderer.Address);
                Assert.Equal(status, resize(0));
                Assert.Equal(0, checks);
                if (nested)
                {
                    route.NativeResize += () => Assert.Equal(status, resize(target.SwapChain));
                    Assert.Equal(1, route.Resize());
                }
                else
                {
                    Assert.Equal(status, resize(target.SwapChain));
                }

                Assert.Equal(2, forwards);
                Assert.Equal(1, notifications);
                Assert.Equal(1, checks);
                Assert.Equal(removed, target.Backend.IsDeviceLost);
                Assert.False(target.Backend.IsResizeInProgress);
            }
            finally
            {
                write(target.Backend, target.Device);
            }

            if (removed)
            {
                var queued = route.Manager.RunBeforeImGuiRender(() => target.Backend.IsDeviceLost);
                route.Present();
                Assert.True(queued.IsCompletedSuccessfully && queued.Result);
            }
            else
            {
                target.ActiveTexture = target.Texture;
                route.Present();
                Assert.Equal(2, route.Manager.CumulativePresentCalls);
            }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OnlyDisplacedVTablesAndTheirCopiedDetoursSurviveOwnerCleanup(bool replaceTable, bool replaceSlot)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(createBackend: false);
            using var fixture = new InterfaceShutdownTests.ShutdownFixture();
            using var proxy = new SwapChainProxyFixture(target.SwapChain);
            using var inspection = proxy.Inspect();
            target.ActiveChain = proxy.Address;
            fixture.SetField("getGameTarget", (Func<(nint, nint, nint)>)target.GetGameTarget);
            var original = Marshal.ReadIntPtr(target.SwapChain);
            using var replacement = new BackendConstructionTests.NativeComObject(41);
            var newer = Marshal.ReadIntPtr(replacement.Address);
            try
            {
                var displaced = replaceTable || replaceSlot;
                var (table, installed) = Install(fixture.Manager, inspection, target.SwapChain, displaced ? newer : 0, replaceSlot);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Assert.Equal(replaceSlot ? installed : replaceTable ? newer : original, Marshal.ReadIntPtr(target.SwapChain));
                Assert.Equal(displaced, table.IsAlive);
                using (HookManager.HookEnableSyncRoot.EnterScope())
                {
                    foreach (var slot in new[] { 0, 8, 13, 40 })
                        Assert.Equal(displaced, HookManager.TemporaryTargets.Contains(installed + slot * nint.Size));
                }

                if (displaced)
                {
                    if (replaceSlot)
                        Assert.Equal(Marshal.ReadIntPtr(original, 8 * nint.Size), Marshal.ReadIntPtr(installed, 8 * nint.Size));

                    // The second owner can call its copied detour even after the first owner has drained.
                    Marshal.WriteIntPtr(target.SwapChain, original);
                    var present = BindDisplayMethod<PresentChain>(Marshal.ReadIntPtr(newer, 8 * nint.Size));
                    Assert.True(present(target.SwapChain, 0, DXGI.DXGI_PRESENT_TEST) >= 0);
                }
            }
            finally
            {
                Marshal.WriteIntPtr(target.SwapChain, original);
            }
        });

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WeakReference Table, nint Address) Install(
            InterfaceManager manager, SwapChainInspection inspection, nint chain, nint newer, bool replaceSlot)
        {
            var original = Marshal.ReadIntPtr(chain);
            Assert.True(DisplayHooks.TryInstall(manager, inspection, SwapChainHelper.HookMode.VTable, true, 0, out var hooks, out _));
            try
            {
                hooks.Activate();
                var table = typeof(DisplayHooks).GetField("dxgiSwapChainHook", PrivateInstance)!.GetValue(hooks);
                var installed = Marshal.ReadIntPtr(chain);
                var slot = installed + 8 * nint.Size;
                Assert.Throws<InvalidOperationException>(() => Hook<PresentChain>.FromFunctionPointerVariable(slot, (_, _, _) => 0));
                Assert.Throws<InvalidOperationException>(() => HookManager.RegisterUnhooker(slot, nint.Size, nint.Size));
                Assert.False(HookManager.Unhookers.ContainsKey(slot));
                if (newer != 0)
                {
                    // The original IUnknown slots still own the chain references released by Stop.
                    for (var i = 0; i < 41; i++)
                        Marshal.WriteIntPtr(newer, i * nint.Size, Marshal.ReadIntPtr(installed, i * nint.Size));
                    if (replaceSlot)
                        Marshal.WriteIntPtr(slot, Marshal.ReadIntPtr(original, 8 * nint.Size));
                    else
                        Marshal.WriteIntPtr(chain, newer);
                }

                return (new WeakReference(table), installed);
            }
            finally
            {
                hooks.Stop().WaitAsync(Limit).GetAwaiter().GetResult();
            }
        }
    }

    [Fact]
    public void VTableRollbackLeavesNewerOwnersAlone()
    {
        using var target = new BackendConstructionTests.NativeComObject(18);
        using var replacement = new BackendConstructionTests.NativeComObject(18);
        var original = Marshal.ReadIntPtr(target.Address);
        var newer = Marshal.ReadIntPtr(replacement.Address);
        using var table = new ObjectVTableHook(target.Address, 18);
        table.Enable();
        Assert.Equal(table.OverridenVTableAddress, Marshal.ReadIntPtr(target.Address));
        Marshal.WriteIntPtr(target.Address, newer);
        table.Disable();
        Assert.Equal(newer, Marshal.ReadIntPtr(target.Address));
        Assert.Throws<InvalidOperationException>(table.Enable);
        table.Dispose();
        Assert.Equal(newer, Marshal.ReadIntPtr(target.Address));
        Marshal.WriteIntPtr(target.Address, original);
    }

    // Enter through the native slot, even when it contains a reverse-P/Invoke stub for a private delegate.
    private static T BindDisplayMethod<T>(nint address)
        where T : Delegate
    {
        var parameters = typeof(T).GetMethod("Invoke")!.GetParameters().Select(p => p.ParameterType).ToArray();
        var method = new DynamicMethod("InvokeDisplaySlot", typeof(int), parameters);
        var il = method.GetILGenerator();
        for (short index = 0; index < parameters.Length; index++)
            il.Emit(OpCodes.Ldarg, index);
        il.Emit(OpCodes.Ldc_I8, address.ToInt64());
        il.Emit(OpCodes.Conv_I);
        il.EmitCalli(OpCodes.Calli, CallingConvention.StdCall, typeof(int), parameters);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<T>();
    }
}
