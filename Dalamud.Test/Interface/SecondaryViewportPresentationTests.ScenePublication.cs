using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Bindings.ImPlot;
using Dalamud.Common;
using Dalamud.Configuration.Internal;
using Dalamud.Hooking.WndProcHook;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.Asserts;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Style;
using Dalamud.Interface.Utility;
using Dalamud.Utility;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    private static void WithUnpublishedScene(
        Action<GameTargetFixture, InterfaceShutdownTests.ShutdownFixture, PublicationStyle, Task<InterfaceManager.InterfaceManagerWithScene>> check)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(createBackend: false);
            using var hooks = new InterfaceShutdownTests.ShutdownFixture();
            using var asserts = new AssertHandler();
            var kernel = target.GetGameTarget().Kernel;
            var style = new PublicationStyle { Name = "Test scene" };
            var configuration = new DalamudConfiguration
            {
                IsDisableViewport = true,
                SavedStyles = [StyleModelV1.DalamudStandard, style],
                ChosenStyle = style.Name,
            };
            var host = (global::Dalamud.Dalamud)RuntimeHelpers.GetUninitializedObject(typeof(global::Dalamud.Dalamud));
            SetField(host, "<StartInfo>k__BackingField", new DalamudStartInfo
            {
                ConfigurationPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "test.json"),
            });
            using var settings = new SceneService<DalamudConfiguration>(configuration);
            using var dalamud = new SceneService<global::Dalamud.Dalamud>(host);
            using var service = new SceneService<InterfaceManager.InterfaceManagerWithScene>();
            var scene = Service<InterfaceManager.InterfaceManagerWithScene>.GetAsync();
            SetField(hooks.Manager, "getGameTarget", new Func<(nint, nint, nint)>(target.GetGameTarget));
            SetField(hooks.Manager, "getResizingChain", new Func<nint>(() => kernel));
            SetField(hooks.Manager, "hasFullFramePresent", (Func<bool>)(() => true));
            SetField(hooks.Manager, "assertHandler", asserts);
            SetField(hooks.Manager, "dalamudConfiguration", configuration);
            hooks.SetField("dalamudAtlas", DispatchProxy.Create<IFontAtlas, PresentationTestFixture.ReadyAtlasProxy>());
            using var destroy = new CancellationTokenSource();
            SetField(hooks.GetField("framework")!, "frameworkDestroy", destroy);
            hooks.SetField("runBeforeImGuiRender", new ConcurrentQueue<Action>());
            hooks.SetField("runAfterImGuiRender", new ConcurrentQueue<Action>());
            hooks.SetField("pendingRetireQueue", new ConcurrentQueue<InterfaceManager.Retirement>());
            hooks.SetField("frameRetireActions", new List<InterfaceManager.Retirement>());
            hooks.Manager.IsDispatchingEvents = true;
            check(target, hooks, style, scene);
        });
    }

    [Fact]
    public void GameSceneRetriesViewportClassCollisionOnlyOncePerGeneration()
    {
        WithUnpublishedScene((target, hooks, _, scene) =>
        {
            using var existingClass = new BackendConstructionTests.RegisteredInputWindowClass();
            var acquire = hooks.BindDetour<Func<nint, int, Dx11Win32Backend?>>("AcquireGameBackend");
            hooks.InstallHook("kernelSwapChainResizeHook", "kernelSwapChainResizeFallback",
                () => { }, () => Assert.Fail("Unexpected resize fallback."), 1);
            var resize = hooks.BindDetour<Func<nint, byte>>("KernelSwapChainResizeDetour");
            try
            {
                using var callback = ((InterfaceCallbackLifetime)hooks.GetField("callbackLifetime")!).Enter();
                using var framework = ThreadSafety.EnterFramework();
                Assert.ThrowsAny<ExternalException>(() => acquire(target.Kernel, 0));
                Assert.False(scene.IsCompleted);

                // A failed attempt on the old target must not consume the retry after resize.
                Assert.Equal((byte)1, resize(target.Kernel));
                var generation = (int)hooks.GetField("gameTargetGeneration")!;
                Assert.ThrowsAny<ExternalException>(() => acquire(target.Kernel, generation));
                Assert.False(scene.IsCompleted);
                var error = Assert.ThrowsAny<ExternalException>(() => acquire(target.Kernel, generation));
                Assert.Same(error, scene.Exception?.InnerException);
                Assert.Null(acquire(target.Kernel, generation));
                Assert.Null(hooks.Manager.Backend);
                Assert.True(existingClass.IsRegistered());
            }
            finally
            {
                hooks.ClearHooks().WaitAsync(Limit).GetAwaiter().GetResult();
            }
        });
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("nested display")]
    [InlineData("invalid style")]
    [InlineData("publication")]
    [InlineData("dependency")]
    [InlineData("shutdown")]
    [InlineData("resize")]
    [InlineData("reentrant resize")]
    public void GameScenePublicationRollsBackOnTheOwnerAndRetriesOnlyTransientFailures(string failure)
    {
        WithUnpublishedScene((target, hooks, style, scene) =>
        {
            var kernel = target.GetGameTarget().Kernel;
            var acquire = hooks.BindDetour<Func<nint, int, Dx11Win32Backend?>>("AcquireGameBackend");
            var lifetime = (InterfaceCallbackLifetime)hooks.GetField("callbackLifetime")!;
            var wndProc = typeof(WndProcHookManager).GetField("PreWndProc", PrivateInstance)!;
            var procedureOwner = hooks.GetField("wndProcHookManager");
            var initialReferences = CountReferences(target.Texture);
            var resizes = 0;
            hooks.InstallHook("kernelSwapChainResizeHook", "kernelSwapChainResizeFallback", () =>
            {
                Assert.Null(hooks.Manager.Backend);
                Assert.Equal(initialReferences, CountReferences(target.Texture));
                Interlocked.Increment(ref resizes);
            }, () => Assert.Fail("Used the resize fallback before shutdown."), 1);
            var resize = hooks.BindDetour<Func<nint, byte>>("KernelSwapChainResizeDetour");
            Task<byte>? pendingResize = null;
            var previousViewport = ImGuiHelpers.MainViewport;
            var previousGui = ImGui.CreateContext();
            ImGui.SetCurrentContext(previousGui);
            ImGuizmo.SetImGuiContext(previousGui);
            ImPlot.SetImGuiContext(previousGui);
            var previousPlot = ImPlot.CreateContext();
            ImPlot.SetCurrentContext(previousPlot);
            var configurationError = new InvalidOperationException("Interrupted scene configuration.");
            var nativeError = new EntryPointNotFoundException("Unavailable native dependency.");
            var attempts = 0;
            Func<nint, uint, uint, int>? display = null;
            var displayCalls = 0;
            var nestedResult = 0;
            style.OnApply = () =>
            {
                Assert.NotEqual(previousGui, ImGui.GetCurrentContext());
                Assert.NotEqual(previousPlot, ImPlot.GetCurrentContext());
                Assert.True(target.ConsoleManager.Entries.ContainsKey("imgui.log_mouse_events"));
                Assert.Null(hooks.Manager.Backend);
                ++attempts;
                if (failure == "invalid style")
                {
                    var incomplete = StyleModelV1.DalamudStandard;
                    incomplete.Colors.Remove(nameof(ImGuiCol.Text));
                    incomplete.Apply();
                }

                if (attempts > 1)
                {
                    ImGui.GetIO().Fonts.Build();
                    return;
                }

                switch (failure)
                {
                    case "configuration":
                        throw configurationError;
                    case "nested display":
                        nestedResult = display!(target.SwapChain, 0, 0);
                        throw configurationError;
                    case "dependency":
                        throw nativeError;
                    case "publication":
                        Service<InterfaceManager.InterfaceManagerWithScene>.ProvideException(configurationError);
                        break;
                    case "shutdown":
                        Assert.False(hooks.ClearHooks().IsCompleted);
                        break;
                    case "resize":
                        pendingResize = Task.Factory.StartNew(
                            () => resize(kernel), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        Assert.True(SpinWait.SpinUntil(() => Generation() != 0, Limit));
                        Assert.False(pendingResize.IsCompleted);
                        break;
                    case "reentrant resize":
                        Assert.Equal((byte)1, resize(kernel));
                        break;
                }
            };

            try
            {
                using (lifetime.Enter())
                using (ThreadSafety.EnterFramework())
                {
                    if (failure == "nested display")
                    {
                        // An early display call can start game initialization before the first kernel Step.
                        hooks.SetField("gameSetupStarted", true);
                        hooks.SetField("routeChain", target.SwapChain);
                        hooks.SetField("selectedRoute", new ReShadeRoute(SwapChainOrder.ReShadeAboveSystem, PresentationRoute.Dxgi, RouteReason.Ready));
                        hooks.InstallHook(
                            "dxgiSwapChainPresentHook", "dxgiSwapChainPresentFallback",
                            () => displayCalls++, () => Assert.Fail("Unexpected display fallback."), 17);
                        display = hooks.BindDetour<Func<nint, uint, uint, int>>("DxgiSwapChainPresentDetour");
                        Assert.Equal(17, display(target.SwapChain, 0, 0));
                        Assert.Equal(17, nestedResult);
                        Assert.Equal(2, displayCalls);
                    }
                    else if (failure == "invalid style")
                    {
                        Assert.Throws<KeyNotFoundException>(() => acquire(kernel, 0));
                        Assert.False(scene.IsCompleted);
                        var error = Assert.Throws<KeyNotFoundException>(() => acquire(kernel, 0));
                        Assert.Same(error, scene.Exception?.InnerException);
                        Assert.Null(acquire(kernel, 0));
                    }
                    else if (failure == "configuration")
                        Assert.Same(configurationError, Assert.Throws<InvalidOperationException>(() => acquire(kernel, 0)));
                    else if (failure == "dependency")
                        Assert.Same(nativeError, Assert.Throws<EntryPointNotFoundException>(() => acquire(kernel, 0)));
                    else if (failure == "publication")
                        Assert.Throws<InvalidOperationException>(() => acquire(kernel, 0));
                    else
                        Assert.Throws<OperationCanceledException>(() => acquire(kernel, 0));
                }

                if (pendingResize != null)
                    Assert.Equal((byte)1, pendingResize.WaitAsync(Limit).GetAwaiter().GetResult());
                Assert.Equal(failure.EndsWith("resize", StringComparison.Ordinal) ? 1 : 0, resizes);
                Assert.Equal(failure == "invalid style" ? 2 : 1, attempts);
                Assert.Null(hooks.Manager.Backend);
                Assert.Equal(previousGui, ImGui.GetCurrentContext());
                Assert.Equal(previousPlot, ImPlot.GetCurrentContext());
                Assert.Equal(previousViewport, ImGuiHelpers.MainViewport);
                Assert.Null(wndProc.GetValue(procedureOwner));
                Assert.False(target.ConsoleManager.Entries.ContainsKey("imgui.log_mouse_events"));
                Assert.Equal(initialReferences, CountReferences(target.Texture));
                if (failure == "invalid style")
                    return;

                if (failure is "dependency" or "publication")
                {
                    Assert.True((bool)hooks.GetField("backendInitializationFailed")!);
                    Assert.Same(failure == "dependency" ? nativeError : configurationError, scene.Exception!.InnerException);
                    Assert.Null(acquire(kernel, Generation()));
                    Assert.Equal(1, attempts);
                    return;
                }

                Assert.False(scene.IsCompleted);
                if (failure == "shutdown")
                {
                    Assert.Null(acquire(kernel, Generation()));
                    return;
                }

                // Retry through the same entry point. The display can initialize before Step,
                // but may draw only when the game hands off the current publication.
                var events = new List<string>();
                DrawCallback draw = (_, _) => events.Add("draw");
                var pointer = Marshal.GetFunctionPointerForDelegate(draw);
                hooks.Manager.Draw += () =>
                {
                    events.Add("build");
                    AddCallback(NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), pointer, 1);
                };
                if (display != null)
                {
                    Assert.Equal(17, display(target.SwapChain, 0, 0));
                    Assert.True(scene.IsCompletedSuccessfully);
                    Assert.Empty(events);
                }

                hooks.InstallHook(
                    "kernelDeviceSwapchainPresentHook", "kernelDeviceSwapchainPresentFallback",
                    () =>
                    {
                        if (display != null)
                            Assert.Equal(17, display(target.SwapChain, 0, 0));
                        events.Add("native");
                    }, () => Assert.Fail("Unexpected fallback after rollback."));
                var present = hooks.BindDetour<Action<nint>>("KernelDeviceSwapChainPresentDetour");
                present(kernel);
                var backend = Assert.IsType<Dx11Win32Backend>(hooks.Manager.Backend);
                present(kernel);
                GC.KeepAlive(draw);
                Assert.Equal<string>(["build", "draw", "native", "build", "draw", "native"], events);
                Assert.Equal(display == null ? 0 : 5, displayCalls);
                Assert.Equal(2, attempts);
                Assert.True(scene.IsCompletedSuccessfully);
                Assert.Same(hooks.Manager, scene.GetAwaiter().GetResult().Manager);
                Assert.Same(backend, hooks.Manager.Backend);
                Assert.Equal(ImGui.GetMainViewport(), ImGuiHelpers.MainViewport);
                Assert.Single(((Delegate)wndProc.GetValue(procedureOwner)!).GetInvocationList());
                Assert.True(target.ConsoleManager.Entries.ContainsKey("imgui.log_mouse_events"));
            }
            finally
            {
                hooks.ClearHooks().WaitAsync(Limit).GetAwaiter().GetResult();
                hooks.Manager.Backend?.Dispose();
                ImGuiHelpers.MainViewport = previousViewport;
                ImPlot.DestroyContext(previousPlot);
                ImPlot.SetImGuiContext(default);
                ImGuizmo.SetImGuiContext(default);
                ImGui.DestroyContext(previousGui);
            }

            int Generation() => (int)hooks.GetField("gameTargetGeneration")!;

            static int CountReferences(nint pointer)
            {
                Marshal.AddRef(pointer);
                return Marshal.Release(pointer);
            }
        });
    }

    // Configuration runs after all native resources have been constructed, before scene publication.
    private sealed class PublicationStyle : StyleModel
    {
        public Action OnApply { get; set; } = null!;

        public override void Apply() => this.OnApply();

        public override void Push() => throw new NotSupportedException();
    }
}
