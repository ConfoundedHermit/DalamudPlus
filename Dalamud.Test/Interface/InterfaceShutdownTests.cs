using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Game;
using Dalamud.Hooking;
using Dalamud.Hooking.WndProcHook;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.ImGuiBackend.Delegates;
using Dalamud.Interface.ImGuiBackend.InputHandler;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.IoC.Internal;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

using AddonEvent = Dalamud.Interface.Internal.ReShadeHandling.ReShadeAddonInterface.AddonEvent;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class InterfaceShutdownTests
{
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(5);

    [Theory(Timeout = 60_000)]
    [InlineData("DxgiSwapChainPresentDetour", "dxgiSwapChainPresentHook", "dxgiSwapChainPresentFallback")]
    [InlineData("ReShadeDxgiSwapChainOnPresentDetour", "reShadeDxgiSwapChainPresentHook", "reShadeDxgiSwapChainPresentFallback")]
    [InlineData("AsHookDxgiSwapChainResizeBuffersDetour", "dxgiSwapChainResizeBuffersHook", "dxgiSwapChainResizeBuffersFallback")]
    [InlineData("KernelSwapChainResizeDetour", "kernelSwapChainResizeHook", "kernelSwapChainResizeFallback")]
    [InlineData("KernelDeviceSwapChainPresentDetour", "kernelDeviceSwapchainPresentHook", "kernelDeviceSwapchainPresentFallback")]
    [InlineData("SetCursorDetour", "setCursorHook", "setCursorFallback")]
    public async Task ShutdownDisablesHooksWithoutBlockingAndDrainsOriginalContinuation(
        string detourName,
        string hookField,
        string fallbackField)
    {
        using var fixture = new ShutdownFixture();
        using var originalEntered = new ManualResetEventSlim();
        using var releaseOriginal = new ManualResetEventSlim();
        var testToken = TestContext.Current.CancellationToken;
        var fallbackCalls = 0;
        var originalCalls = 0;
        var hook = fixture.InstallHook(hookField, fallbackField, () =>
        {
            Interlocked.Increment(ref originalCalls);
            originalEntered.Set();
            // Only the coordinator may release the callback, even if its continuation is delayed.
            releaseOriginal.Wait(testToken);
        }, () => Interlocked.Increment(ref fallbackCalls));
        var invoke = fixture.CreateDetourInvoker(detourName);
        Exception? workerFailure = null;
        Exception? dispatcherFailure = null;
        Task? cleanup = null;
        var dispatcherStarted = false;
        using var dispatcherReturned = new ManualResetEventSlim();
        var worker = new Thread(() =>
        {
            try
            {
                invoke(false);
            }
            catch (Exception exception)
            {
                workerFailure = exception;
            }
        }) { IsBackground = true };
        var dispatcher = new Thread(() =>
        {
            try
            {
                cleanup = fixture.ClearHooks();
            }
            catch (Exception exception)
            {
                dispatcherFailure = exception;
            }
            finally
            {
                dispatcherReturned.Set();
            }
        }) { IsBackground = true };

        worker.Start();
        try
        {
            Assert.True(originalEntered.Wait(WorkerTimeout, testToken), "The detour did not reach its original continuation.");
            dispatcher.Start();
            dispatcherStarted = true;
            Assert.True(dispatcherReturned.Wait(WorkerTimeout, testToken), "Hook detachment blocked the framework dispatcher.");
            Assert.Null(dispatcherFailure);
            Assert.NotNull(cleanup);
            Assert.True(hook.DisableCalls > 0);
            await Task.Delay(TimeSpan.FromMilliseconds(100), testToken);
            Assert.False(cleanup.IsCompleted, "Cleanup completed before the original continuation returned.");
            Assert.False(hook.IsDisposed);
            Assert.Same(hook, fixture.GetField(hookField));
        }
        finally
        {
            releaseOriginal.Set();
            Assert.True(worker.Join(WorkerTimeout), "The callback worker did not finish.");
            if (dispatcherStarted)
                Assert.True(dispatcher.Join(WorkerTimeout), "The cleanup dispatcher did not finish.");
            if (cleanup is not null)
                await cleanup.WaitAsync(WorkerTimeout, CancellationToken.None);
        }

        Assert.Null(workerFailure);
        Assert.True(hook.IsDisposed);
        Assert.Null(fixture.GetField(hookField));
        Assert.Equal(1, originalCalls);
        Assert.Equal(0, fallbackCalls);

        // A caller holding a stale detour must use the native fallback after hooks are released.
        invoke(true);
        Assert.Equal(1, originalCalls);
        Assert.Equal(1, fallbackCalls);
        Assert.Same(cleanup, fixture.ClearHooks());
    }

    [Theory]
    [InlineData("DxgiSwapChainPresentDetour", "dxgiSwapChainPresentHook", "dxgiSwapChainPresentFallback")]
    [InlineData("ReShadeDxgiSwapChainOnPresentDetour", "reShadeDxgiSwapChainPresentHook", "reShadeDxgiSwapChainPresentFallback")]
    [InlineData("KernelSwapChainResizeDetour", "kernelSwapChainResizeHook", "kernelSwapChainResizeFallback")]
    [InlineData("KernelDeviceSwapChainPresentDetour", "kernelDeviceSwapchainPresentHook", "kernelDeviceSwapchainPresentFallback")]
    public async Task OriginalFailureReleasesCallbackSoCleanupCanFinish(
        string detourName,
        string hookField,
        string fallbackField)
    {
        using var fixture = new ShutdownFixture();
        var failure = new ContinuationException();
        var hook = fixture.InstallHook(hookField, fallbackField, () => throw failure, () => { });
        var invoke = fixture.CreateDetourInvoker(detourName);

        Assert.Same(failure, Assert.Throws<ContinuationException>(() => invoke(false)));
        await fixture.ClearHooks().WaitAsync(WorkerTimeout, CancellationToken.None);
        Assert.True(hook.IsDisposed);
    }

    [Theory]
    [InlineData(DXGI.DXGI_PRESENT_TEST, false, 7)]
    [InlineData(0u, false, DXGI.DXGI_ERROR_INVALID_CALL)]
    [InlineData(0u, true, 7)]
    public void DxgiPresentRecordsAdmissionAndPreservesOriginalResult(uint flags, bool contended, int originalStatus)
    {
        using var fixture = new ShutdownFixture();
        using var presentation = new PresentationTestFixture(manager: fixture.Manager);
        // Model a call through the selected interface after the kernel has switched chains.
        fixture.SelectDisplayRoute(presentation.ForeignSwapChain);
        var recorder = FrameTimingRecorder.Instance;
        FrameTimingSummary? duringOriginal = null;
        var originalCalls = 0;
        fixture.InstallHook(
            "dxgiSwapChainPresentHook",
            "dxgiSwapChainPresentFallback",
            () =>
            {
                originalCalls++;
                duringOriginal = recorder.ReadSummary();
            },
            () => throw new InvalidOperationException("Unexpected DXGI Present fallback."),
            originalStatus);
        var present = fixture.BindDetour<Func<nint, uint, uint, int>>("DxgiSwapChainPresentDetour");
        var (expectedOutcome, expectedTarget) = (contended, flags) switch
        {
            (true, _) => (FrameTimingOutcome.Contended, FrameTimingTarget.Unknown),
            (false, DXGI.DXGI_PRESENT_TEST) => (FrameTimingOutcome.Test, FrameTimingTarget.Unknown),
            _ => (FrameTimingOutcome.OtherTarget, FrameTimingTarget.Other),
        };

        Assert.True(recorder.SetEnabled(true));
        try
        {
            int InvokePresent() => present(presentation.ForeignSwapChain, 0, flags);
            var status = contended ? PresentWithFrameworkContention(InvokePresent) : InvokePresent();

            Assert.Equal(originalStatus, status);
            Assert.Equal(1, originalCalls);
            Assert.Equal(0, presentation.DescriptorCalls);
            Assert.NotNull(duringOriginal);
            var entry = Assert.Single(duringOriginal.Records, record => record.Kind == FrameTimingRecordKind.Cadence);
            Assert.Equal(FrameTimingSource.DxgiPresent, entry.Source);
            var rejected = Assert.Single(duringOriginal.Records, record => record.Span == FrameTimingSpan.MainRejected);
            Assert.Equal(entry.OperationId, rejected.OperationId);
            Assert.Equal(FrameTimingTarget.Other, rejected.Target);
            Assert.DoesNotContain(duringOriginal.Records, record => record.Kind == FrameTimingRecordKind.Elapsed &&
                record.Span is FrameTimingSpan.OverlayCallback or FrameTimingSpan.DxgiNativePresent);

            var summary = recorder.ReadSummary()!;
            var callback = AssertOverlayTiming(summary, FrameTimingSource.DxgiPresent, expectedOutcome, expectedTarget);
            var native = Assert.Single(summary.Records, record => record.Span == FrameTimingSpan.DxgiNativePresent);
            Assert.Equal(entry.OperationId, callback.OperationId);
            Assert.Equal(entry.OperationId, native.OperationId);
            Assert.Equal(FrameTimingSource.DxgiPresent, native.Source);
            Assert.Equal(FrameTimingRecordKind.Elapsed, native.Kind);
            Assert.Equal(expectedTarget, native.Target);
            Assert.Equal(status, native.NativeStatus);
            Assert.Equal(status >= 0 ? FrameTimingOutcome.Completed : FrameTimingOutcome.Failed, native.Outcome);
            Assert.True(callback.StartTick <= native.StartTick && native.EndTick <= callback.EndTick);
        }
        finally
        {
            recorder.SetEnabled(false);
        }
    }

    [Fact]
    public void ReShadeCallbacksRecordDistinctCadenceSources()
    {
        using var fixture = new ShutdownFixture();
        using var presentation = new PresentationTestFixture(manager: fixture.Manager);
        fixture.SelectDisplayRoute(presentation.ForeignSwapChain);
        var originalCalls = 0;
        fixture.InstallHook(
            "reShadeDxgiSwapChainPresentHook",
            "reShadeDxgiSwapChainPresentFallback",
            () => originalCalls++,
            () => throw new InvalidOperationException("Unexpected legacy ReShade Present fallback."));
        var legacyPresent = fixture.BindDetour<Action<nint, uint, nint>>("ReShadeDxgiSwapChainOnPresentDetour");
        var recorder = FrameTimingRecorder.Instance;
        Assert.True(recorder.SetEnabled(true));
        try
        {
            legacyPresent(presentation.ForeignSwapChain, 0, 0);
            fixture.InvokeReShadeAddonPresentation();

            var summary = recorder.ReadSummary()!;
            var legacy = AssertOverlayTiming(summary, FrameTimingSource.LegacyReShadePresent, FrameTimingOutcome.OtherTarget, FrameTimingTarget.Other);
            var present = AssertOverlayTiming(
                summary, FrameTimingSource.ReShadePresent, FrameTimingOutcome.OtherTarget, FrameTimingTarget.Other, FrameTimingRole.Correlation);
            var late = AssertOverlayTiming(
                summary, FrameTimingSource.ReShadeLatePresent, FrameTimingOutcome.OtherTarget, FrameTimingTarget.Other, FrameTimingRole.Observation);
            var overlay = AssertOverlayTiming(
                summary, FrameTimingSource.ReShadeOverlay, FrameTimingOutcome.OtherTarget, FrameTimingTarget.Other, FrameTimingRole.Observation);
            Assert.NotEqual(present.OperationId, late.OperationId);
            Assert.NotEqual(legacy.OperationId, present.OperationId);
            Assert.NotEqual(legacy.OperationId, overlay.OperationId);
            Assert.NotEqual(present.OperationId, overlay.OperationId);

            var continuation = Assert.Single(summary.Records, record => record.Span == FrameTimingSpan.LegacyReShadeContinuation);
            Assert.Equal(legacy.OperationId, continuation.OperationId);
            Assert.Equal(FrameTimingSource.LegacyReShadePresent, continuation.Source);
            Assert.Equal(FrameTimingOutcome.Completed, continuation.Outcome);
            Assert.Equal(1, originalCalls);
            Assert.All(summary.Records, record => Assert.Null(record.NativeStatus));
        }
        finally
        {
            recorder.SetEnabled(false);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResizeForForeignOrReplacedChainOnlyForwards(bool replaced)
    {
        using var fixture = new ShutdownFixture();
        using var presentation = new PresentationTestFixture(manager: fixture.Manager);
        // The two chains have the same vtable and HWND. Either the callback came from an
        // unrelated chain, or it came through our old hook after the game switched targets.
        fixture.SelectDisplayRoute(replaced ? presentation.ForeignSwapChain : presentation.SwapChain);
        fixture.SetField("getResizingChain", (Func<nint>)(() => 1));
        var notifications = 0;
        fixture.Manager.ResizeBuffers += () => notifications++;
        var originals = 0;
        fixture.InstallHook(
            "dxgiSwapChainResizeBuffersHook", "dxgiSwapChainResizeBuffersFallback",
            () => originals++, () => Assert.Fail("Unexpected resize fallback."), DXGI.DXGI_ERROR_INVALID_CALL);
        var resize = fixture.BindDetour<Func<nint, uint, uint, uint, int, uint, int>>("AsHookDxgiSwapChainResizeBuffersDetour");

        Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, resize(presentation.ForeignSwapChain, 0, 0, 0, 0, 0));
        Assert.Equal(1, originals);
        Assert.Equal(0, notifications);
        Assert.Equal(0, (int)fixture.GetField("gameTargetGeneration")!);
        Assert.Equal(0, presentation.DescriptorCalls);
        Assert.Equal(0, presentation.GetDeviceCalls);
        Assert.Equal(0, presentation.ConstructorCalls);
        await fixture.ClearHooks().WaitAsync(WorkerTimeout, CancellationToken.None);
    }

    [Fact]
    public async Task KernelPresentKeepsCadenceAndCallsOriginalOnceAfterStepFails()
    {
        using var fixture = new ShutdownFixture();
        fixture.PrepareStepBackend();
        using var originalEntered = new ManualResetEventSlim();
        using var releaseOriginal = new ManualResetEventSlim();
        var originalCalls = 0;
        var originalEntryTick = 0L;
        fixture.InstallHook("kernelDeviceSwapchainPresentHook", "kernelDeviceSwapchainPresentFallback", () =>
        {
            originalCalls++;
            originalEntryTick = Stopwatch.GetTimestamp();
            originalEntered.Set();
            Assert.True(releaseOriginal.Wait(WorkerTimeout));
        }, () => throw new InvalidOperationException("Unexpected kernel Present fallback."));
        var invoke = fixture.CreateDetourInvoker("KernelDeviceSwapChainPresentDetour");
        Exception? workerFailure = null;
        var worker = new Thread(() =>
        {
            try
            {
                // Invoke Step off the main thread to trigger its affinity check before graphics access.
                invoke(false);
            }
            catch (Exception exception)
            {
                workerFailure = exception;
            }
        }) { IsBackground = true };

        var recorder = FrameTimingRecorder.Instance;
        Assert.True(recorder.SetEnabled(true));
        try
        {
            var releaseTick = 0L;
            worker.Start();
            try
            {
                Assert.True(originalEntered.Wait(WorkerTimeout, TestContext.Current.CancellationToken));
                var stalled = recorder.ReadSummary()!;
                Assert.Single(stalled.Records, record => record.Source == FrameTimingSource.KernelPresent && record.Kind == FrameTimingRecordKind.Cadence);
                var step = Assert.Single(stalled.Records, record => record.Span == FrameTimingSpan.Step);
                Assert.Equal(FrameTimingOutcome.Failed, step.Outcome);
                Assert.DoesNotContain(stalled.Records, record => record.Span == FrameTimingSpan.KernelNativePresent);
            }
            finally
            {
                releaseTick = Stopwatch.GetTimestamp();
                releaseOriginal.Set();
                Assert.True(worker.Join(WorkerTimeout));
            }

            Assert.Null(workerFailure);
            Assert.Equal(1, originalCalls);
            var completed = recorder.ReadSummary()!;
            var native = Assert.Single(completed.Records, record => record.Span == FrameTimingSpan.KernelNativePresent);
            var kernel = Assert.Single(completed.Records, record => record.Span == FrameTimingSpan.KernelPresent && record.Kind == FrameTimingRecordKind.Elapsed);
            Assert.Equal(FrameTimingOutcome.Completed, native.Outcome);
            Assert.Equal(FrameTimingOutcome.Failed, kernel.Outcome);
            Assert.Equal(kernel.OperationId, native.OperationId);
            Assert.True(kernel.StartTick <= native.StartTick && native.StartTick <= originalEntryTick);
            Assert.True(releaseTick <= native.EndTick && native.EndTick <= kernel.EndTick);
        }
        finally
        {
            recorder.SetEnabled(false);
            await fixture.ClearHooks().WaitAsync(WorkerTimeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task KernelPresentReportsSuspendedStepAndCallsOriginalOnceDuringResize()
    {
        using var fixture = new ShutdownFixture();
        using var drawDataLock = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);
        var backend = fixture.PrepareStepBackend(drawDataLock);
        using var resize = backend.BeginResize();
        var originalCalls = 0;
        fixture.InstallHook(
            "kernelDeviceSwapchainPresentHook",
            "kernelDeviceSwapchainPresentFallback",
            () => originalCalls++,
            () => throw new InvalidOperationException("Unexpected kernel Present fallback."));
        var invoke = fixture.CreateDetourInvoker("KernelDeviceSwapChainPresentDetour");
        Exception? workerFailure = null;
        var worker = new Thread(() =>
        {
            try
            {
                ThreadSafety.MarkMainThread();
                invoke(false);
            }
            catch (Exception exception)
            {
                workerFailure = exception;
            }
        }) { IsBackground = true };

        var recorder = FrameTimingRecorder.Instance;
        Assert.True(recorder.SetEnabled(true));
        try
        {
            worker.Start();
            Assert.True(worker.Join(WorkerTimeout));
            Assert.Null(workerFailure);
            Assert.Equal(1, originalCalls);

            var records = recorder.ReadSummary()!.Records;
            var step = Assert.Single(records, record => record.Span == FrameTimingSpan.Step && record.Kind == FrameTimingRecordKind.Elapsed);
            var kernel = Assert.Single(records, record => record.Span == FrameTimingSpan.KernelPresent && record.Kind == FrameTimingRecordKind.Elapsed);
            var native = Assert.Single(records, record => record.Span == FrameTimingSpan.KernelNativePresent);
            Assert.Equal(FrameTimingOutcome.Suspended, step.Outcome);
            Assert.Equal(FrameTimingOutcome.Suspended, kernel.Outcome);
            Assert.Equal(FrameTimingOutcome.Completed, native.Outcome);
            Assert.Equal(kernel.OperationId, step.OperationId);
            Assert.Equal(kernel.OperationId, native.OperationId);
            Assert.DoesNotContain(records, record => record.Kind == FrameTimingRecordKind.Publication);
        }
        finally
        {
            recorder.SetEnabled(false);
            await fixture.ClearHooks().WaitAsync(WorkerTimeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ClearHooksBeforeHookInstallationIsSafeAndIdempotent()
    {
        using var fixture = new ShutdownFixture();
        var cleanup = fixture.ClearHooks();
        await cleanup.WaitAsync(WorkerTimeout, CancellationToken.None);
        Assert.Same(cleanup, fixture.ClearHooks());
    }

    [Fact]
    public async Task StoppedEventCallbacksSkipNativeAndBackendState()
    {
        using var fixture = new ShutdownFixture();
        fixture.InvokeStoppedEventCallbacks();
        await fixture.ClearHooks().WaitAsync(WorkerTimeout, CancellationToken.None);
    }

    [Theory]
    [InlineData(nameof(AddonEvent.DestroySwapChain), false)]
    [InlineData(nameof(AddonEvent.DestroySwapChain), true)]
    [InlineData(nameof(AddonEvent.InitSwapChain), false)]
    [InlineData(nameof(AddonEvent.InitSwapChain), true)]
    [InlineData(nameof(AddonEvent.DestroyEffectRuntime), false)]
    public async Task ReShadeLifecycleRevokesReservedDrawWithoutResizing(string eventName, bool resize)
    {
        using var fixture = new ShutdownFixture();
        var registration = new ReShadeAddonLifetimeTests.RegistrationFixture();
        using var receiver = fixture.AttachReceiver(registration);
        using var api = new BackendConstructionTests.NativeComObject(9);
        api.SetCallback(0, new ShutdownFixture.GetNativeCallback(_ => 10));
        api.SetCallback(8, new ShutdownFixture.GetNativeCallback(_ => 20));
        var notifications = 0;
        fixture.Manager.ResizeBuffers += () => ++notifications;
        var admission = Assert.IsType<ReShadeEventAdmission>(fixture.GetField("eventAdmission"));

        Deliver(false);
        admission.EndFrame(true);
        Assert.True(admission.BeginFrame(10, 1));
        admission.Publish();
        Assert.Equal(1, admission.EndFrame(true).Strike);
        Deliver(false);
        admission.EndFrame(true);
        Deliver(true);
        fixture.BindDetour<Action<bool, bool>>("ReportFrameRoute")(true, false);
        Assert.Equal(PresentationRoute.Late, fixture.Manager.RouteStatus?.Route);

        var id = Enum.Parse<AddonEvent>(eventName);
        registration.DispatchLifecycle(id, api.Address, resize);

        Assert.Null(receiver.CallbackError);
        Assert.False(admission.CanDraw(1));
        Assert.Equal(0, admission.EndFrame(true).Strike);
        Assert.Equal(ReShadeEventAdmission.Observation.Observing, admission.Reason);
        Assert.Equal(1, admission.Strikes);
        Assert.Equal(PresentationRoute.Game, fixture.Manager.RouteStatus?.Route);

        // Only a distinct runtime on the same queue following runtime destruction proves a restart.
        using var replacement = new BackendConstructionTests.NativeComObject(9);
        replacement.SetCallback(0, new ShutdownFixture.GetNativeCallback(_ => 10));
        replacement.SetCallback(8, new ShutdownFixture.GetNativeCallback(_ => 20));
        registration.DispatchLifecycle(AddonEvent.InitEffectRuntime, replacement.Address);
        Assert.Null(receiver.CallbackError);
        Assert.Equal(id == AddonEvent.DestroyEffectRuntime ? 0 : 1, admission.Strikes);
        Assert.False(admission.IsActive);
        Assert.Equal(0, notifications);
        await fixture.ClearHooks().WaitAsync(WorkerTimeout, TestContext.Current.CancellationToken);

        void Deliver(bool active)
        {
            Assert.Equal(active, admission.BeginFrame(10, 1));
            admission.Publish();
            admission.ExecuteCommandList(20);
            Assert.False(admission.Present(20, 30, 10, true));
            Assert.Equal(active, admission.RuntimeEvent(api.Address, 20, 10));
        }
    }

    [Fact]
    public async Task ClearHooksDrainsTheReShadeReceiverAfterTheManagerCallbackReturns()
    {
        using var fixture = new ShutdownFixture();
        var registration = new ReShadeAddonLifetimeTests.RegistrationFixture();
        using var receiver = fixture.AttachReceiver(registration);
        using var runtime = new BackendConstructionTests.NativeComObject(9);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var calls = 0;
        // The manager subscribed first. Only the receiver's own lifetime still covers this subscriber.
        receiver.DestroyEffectRuntime += (ref ReShadeAddonInterface.EffectRuntime _) =>
        {
            ++calls;
            entered.TrySetResult();
            if (!resume.Wait(WorkerTimeout))
                throw new TimeoutException();
        };

        var worker = Task.Factory.StartNew(Dispatch, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task cleanup;
        try
        {
            await entered.Task.WaitAsync(WorkerTimeout, TestContext.Current.CancellationToken);
            cleanup = fixture.ClearHooks();
            Assert.Null(fixture.GetField("eventAdmission"));
            Assert.Null(fixture.GetField("reShadeAddonInterface"));
            Assert.False(registration.TryAttach(out _));
            await Assert.ThrowsAsync<TimeoutException>(() =>
                cleanup.WaitAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        }
        finally
        {
            resume.Set();
            await worker.WaitAsync(WorkerTimeout, CancellationToken.None);
        }

        await cleanup.WaitAsync(WorkerTimeout, TestContext.Current.CancellationToken);
        Assert.Null(receiver.CallbackError);
        Dispatch();
        Assert.Equal(1, calls);
        Assert.True(registration.TryAttach(out var replacement));
        replacement!.Dispose();

        void Dispatch() => registration.DispatchLifecycle(AddonEvent.DestroyEffectRuntime, runtime.Address);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ServiceUnloadYieldsFrameworkUntilOriginalContinuationAndPreservesDisposalOrder(
        bool startOnFrameworkThread, bool recordingEnabled)
    {
        using var fixture = new ShutdownFixture();
        var recorder = FrameTimingRecorder.Instance;
        var framework = (Framework)fixture.GetField("framework")!;
        using var dispatcher = new FrameworkDispatcher(framework);
        // Let the test coordinator yield its pool thread while queued unload work makes progress.
        var originalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hooksDetached = new ManualResetEventSlim();
        var frameworkWorkRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseOriginal = new ManualResetEventSlim();
        var unloadReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resourcesDisposed = new ManualResetEventSlim();
        using var followingServiceDisposed = new ManualResetEventSlim();
        var windowCallbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWindowCallback = new ManualResetEventSlim();
        var order = new ConcurrentQueue<string>();
        var originalCalls = 0;
        var hook = fixture.InstallHook("dxgiSwapChainPresentHook", "dxgiSwapChainPresentFallback", () =>
        {
            Interlocked.Increment(ref originalCalls);
            originalEntered.TrySetResult();
            Assert.True(hooksDetached.Wait(WorkerTimeout), "Service unload did not detach interception.");

            // Native Present may need the framework/window thread before it can return.
            var frameworkWork = framework.RunOnFrameworkThread(() =>
            {
                frameworkWorkRan.TrySetResult();
            });
            Assert.True(frameworkWork.Wait(WorkerTimeout), "The drain prevented native-dependent framework work.");
            Assert.True(releaseOriginal.Wait(WorkerTimeout), "The original continuation was not released.");
        }, () => throw new InvalidOperationException("Unexpected native fallback before drain."));
        var invoke = fixture.CreateDetourInvoker("DxgiSwapChainPresentDetour");
        fixture.PrepareServiceDisposal(() =>
        {
            Assert.True(framework.IsInFrameworkUpdateThread, "The backend was released away from the window owner thread.");
            Assert.True(hook.IsDisposed);
            order.Enqueue("resources");
            resourcesDisposed.Set();
        });
        Assert.True(recorder.SetEnabled(recordingEnabled));
        var testToken = TestContext.Current.CancellationToken;
        var worker = Task.Factory.StartNew(() => invoke(false), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? unload = null;
        Task? windowCallback = null;

        try
        {
            await originalEntered.Task.WaitAsync(WorkerTimeout, testToken);
            var admitted = recorder.ReadSummary();
            Assert.Equal(recordingEnabled, admitted?.Collecting ?? false);

            Task BeginUnload()
            {
                // Close admission at unload entry with a reversible disable for the shared recorder.
                recorder.SetEnabled(false);
                // Exercise service ordering with the real interface disposer and isolated neighboring services.
                var result = ServiceManager.UnloadServices(framework,
                [
                    () =>
                    {
                        Assert.True(framework.IsInFrameworkUpdateThread);
                        Assert.Equal(0, hook.DisableCalls);
                        order.Enqueue("preceding service");
                        return Task.CompletedTask;
                    },
                    () =>
                    {
                        Assert.True(framework.IsInFrameworkUpdateThread);
                        var cleanup = fixture.DisposeServiceAsync();
                        order.Enqueue("detach");
                        hooksDetached.Set();
                        return cleanup;
                    },
                    () =>
                    {
                        Assert.True(framework.IsInFrameworkUpdateThread);
                        Assert.True(resourcesDisposed.IsSet);
                        order.Enqueue("following service");
                        followingServiceDisposed.Set();
                        return Task.CompletedTask;
                    },
                ]);
                unloadReturned.TrySetResult();
                return result;
            }

            unload = startOnFrameworkThread ? framework.RunOnFrameworkThread(BeginUnload) : Task.Run(BeginUnload, CancellationToken.None);
            await unloadReturned.Task.WaitAsync(WorkerTimeout, testToken);
            await frameworkWorkRan.Task.WaitAsync(WorkerTimeout, testToken);
            Assert.False(worker.IsCompleted);
            Assert.False(unload.IsCompleted);
            var hookCleanup = Assert.IsAssignableFrom<Task>(fixture.GetField("hookCleanupTask"));
            Assert.False(hookCleanup.IsCompleted);
            Assert.False(hook.IsDisposed);
            Assert.False(resourcesDisposed.IsSet);
            Assert.False(followingServiceDisposed.IsSet);

            var draining = recorder.ReadSummary(admitted?.SessionId);
            Assert.False(draining?.Collecting ?? false);
            if (recordingEnabled)
            {
                Assert.NotNull(draining);
                Assert.Single(draining.Records, record => record.Source == FrameTimingSource.DxgiPresent &&
                    record.Kind == FrameTimingRecordKind.Cadence);
                Assert.DoesNotContain(draining.Records, record => record.Kind == FrameTimingRecordKind.Elapsed &&
                    record.Span is FrameTimingSpan.OverlayCallback or FrameTimingSpan.DxgiNativePresent);
            }

            // Secondary WndProc callbacks are outside the hook drain; owner-thread dispatch must serialize teardown.
            windowCallback = framework.RunOnFrameworkThread(() =>
            {
                windowCallbackEntered.TrySetResult();
                Assert.True(releaseWindowCallback.Wait(WorkerTimeout), "The owner-thread operation was not released.");
                Assert.False(resourcesDisposed.IsSet);
            });
            await windowCallbackEntered.Task.WaitAsync(WorkerTimeout, testToken);
            var releaseTick = Stopwatch.GetTimestamp();
            releaseOriginal.Set();
            await worker.WaitAsync(WorkerTimeout, testToken);
            await hookCleanup.WaitAsync(WorkerTimeout, testToken);
            Assert.False(resourcesDisposed.IsSet);
            Assert.False(unload.IsCompleted);
            releaseWindowCallback.Set();
            await windowCallback.WaitAsync(WorkerTimeout, testToken);
            await unload.WaitAsync(WorkerTimeout, testToken);
            Assert.True(hook.IsDisposed);
            Assert.True(resourcesDisposed.IsSet);
            Assert.True(followingServiceDisposed.IsSet);
            Assert.Equal(1, originalCalls);
            Assert.Equal(new[] { "preceding service", "detach", "resources", "following service" }, order.ToArray());

            var completed = recorder.ReadSummary(admitted?.SessionId);
            if (recordingEnabled)
            {
                Assert.NotNull(completed);
                var callback = AssertOverlayTiming(completed, FrameTimingSource.DxgiPresent, FrameTimingOutcome.Test, FrameTimingTarget.Unknown);
                var native = Assert.Single(completed.Records, record => record.Span == FrameTimingSpan.DxgiNativePresent);
                Assert.Equal(callback.OperationId, native.OperationId);
                Assert.Equal(FrameTimingOutcome.Completed, native.Outcome);
                Assert.Equal(7, native.NativeStatus);
                Assert.True(callback.StartTick <= native.StartTick && releaseTick <= native.EndTick && native.EndTick <= callback.EndTick);
            }
            else
            {
                Assert.Equal(admitted?.Records.Length, completed?.Records.Length);
            }
        }
        finally
        {
            // Release blocked work before fixture disposal, including when an assertion fails.
            hooksDetached.Set();
            releaseOriginal.Set();
            releaseWindowCallback.Set();
            try
            {
                await Task.WhenAll(worker, unload ?? Task.CompletedTask, windowCallback ?? Task.CompletedTask)
                          .WaitAsync(WorkerTimeout, CancellationToken.None);
            }
            finally
            {
                recorder.SetEnabled(false);
                await dispatcher.LeaveThread();
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task InterfaceDisposalWithoutActiveCallbacksPreservesOwnerThread(bool startOnFrameworkThread, bool unloading)
    {
        using var fixture = new ShutdownFixture();
        var framework = (Framework)fixture.GetField("framework")!;
        using var dispatcher = new FrameworkDispatcher(framework, unloading);
        var disposeCalls = 0;
        fixture.PrepareServiceDisposal(() =>
        {
            Assert.True(framework.IsInFrameworkUpdateThread);
            Interlocked.Increment(ref disposeCalls);
        });

        try
        {
            var disposal = startOnFrameworkThread
                ? framework.RunOnFrameworkThread(fixture.DisposeServiceAsync)
                : Task.Run(fixture.DisposeServiceAsync, CancellationToken.None);
            await disposal.WaitAsync(WorkerTimeout, CancellationToken.None);
            Assert.Equal(1, disposeCalls);
            Assert.Null(fixture.GetField("backend"));
        }
        finally
        {
            await dispatcher.LeaveThread();
        }
    }

    [Fact]
    public async Task ClosingRenderQueuesCancelsUnclaimedWorkAndLetsTheActiveCallbackFinish()
    {
        var testToken = TestContext.Current.CancellationToken;
        using var fixture = new ShutdownFixture();
        using var caller = new CancellationTokenSource();
        var manager = fixture.Manager;
        var before = new ConcurrentQueue<Action>();
        var after = new ConcurrentQueue<Action>();
        fixture.SetField("runBeforeImGuiRender", before);
        fixture.SetField("runAfterImGuiRender", after);
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finish = new ManualResetEventSlim();
        var calls = 0;
        var active = manager.RunBeforeImGuiRender(
            () =>
            {
                claimed.SetResult();
                Assert.True(finish.Wait(WorkerTimeout, testToken));
                return Interlocked.Increment(ref calls);
            },
            caller.Token);
        var canceled = manager.RunAfterImGuiRender(() => Interlocked.Increment(ref calls), caller.Token);
        var pending = manager.RunBeforeImGuiRender(() => Interlocked.Increment(ref calls), testToken);
        var pendingAfter = manager.RunAfterImGuiRender(() => Interlocked.Increment(ref calls), testToken);
        Assert.True(before.TryDequeue(out var execute));
        var worker = Task.Run(execute, testToken);
        try
        {
            await claimed.Task.WaitAsync(WorkerTimeout, testToken);
            caller.Cancel();
            Assert.True(canceled.IsCanceled);
            Assert.False(pending.IsCompleted);
            manager.CloseRenderQueues();
            Assert.True(pending.IsCanceled);
            Assert.True(pendingAfter.IsCanceled);
            Assert.False(active.IsCompleted);
            Assert.True(manager.RunBeforeImGuiRender(() => Interlocked.Increment(ref calls), testToken).IsCanceled);
            Assert.True(manager.RunAfterImGuiRender(() => Interlocked.Increment(ref calls), testToken).IsCanceled);
            foreach (var stale in before.Concat(after))
                stale();
            Assert.Equal(0, calls);
        }
        finally
        {
            finish.Set();
            await worker.WaitAsync(WorkerTimeout, testToken);
        }

        Assert.Equal(1, await active.WaitAsync(WorkerTimeout, testToken));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TextureReleasesRacingTheFinalRetirementDrainRunOnce()
    {
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var fixture = new ShutdownFixture();
        using var service = new SceneService<InterfaceManager>(fixture.Manager);
        var framework = (Framework)fixture.GetField("framework")!;
        using var dispatcher = new FrameworkDispatcher(framework, unloading: true, destroyed: true);
        using var view = new BackendConstructionTests.NativeComObject(3);
        using var lateView = new BackendConstructionTests.NativeComObject(3);
        fixture.PrepareServiceDisposal(() => { });
        using var pending = OwnView(view);
        using var late = OwnView(lateView);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var testToken = TestContext.Current.CancellationToken;
        var resumed = false;
        fixture.Manager.DeferUntilFrameRetired(() =>
        {
            blocked.SetResult();
            resumed = resume.Wait(WorkerTimeout);
        });
        pending.Dispose();
        Assert.Equal(2, view.ReferenceCount);
        var shutdown = Task.Run(fixture.DisposeServiceAsync, testToken);
        try
        {
            await blocked.Task.WaitAsync(WorkerTimeout, testToken);
            late.Dispose();
            Assert.Equal(1, lateView.ReferenceCount);
            Assert.Equal(2, view.ReferenceCount);
        }
        finally
        {
            resume.Set();
            await shutdown.WaitAsync(WorkerTimeout, testToken);
        }

        Assert.True(resumed);
        Assert.Equal(1, view.ReferenceCount);
        Assert.Equal(1, lateView.ReferenceCount);

        static UnknownTextureWrap OwnView(BackendConstructionTests.NativeComObject view)
        {
            var type = typeof(UnknownTextureWrap);
            var wrap = (UnknownTextureWrap)RuntimeHelpers.GetUninitializedObject(type);
            type.GetField("imGuiHandle", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(wrap, view.Acquire());
            return wrap;
        }
    }

    [Fact]
    public async Task InterfaceDisposalAfterFrameworkDestructionDoesNotNeedAnotherTick()
    {
        using var fixture = new ShutdownFixture();
        var framework = (Framework)fixture.GetField("framework")!;
        using var dispatcher = new FrameworkDispatcher(framework, unloading: true, destroyed: true);
        var disposeCalls = 0;
        fixture.PrepareServiceDisposal(() =>
        {
            Assert.False(framework.IsInFrameworkUpdateThread);
            Interlocked.Increment(ref disposeCalls);
        });

        await fixture.DisposeServiceAsync().WaitAsync(WorkerTimeout, CancellationToken.None);
        Assert.Equal(1, disposeCalls);
        Assert.Null(fixture.GetField("backend"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceUnloadWithoutLiveFrameworkStillAwaitsEachService(bool unloadingFramework)
    {
        using var fixture = new ShutdownFixture();
        var framework = (Framework)fixture.GetField("framework")!;
        using var dispatcher = new FrameworkDispatcher(framework, unloadingFramework);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = false;
        var followingStarted = false;
        var callerThread = Environment.CurrentManagedThreadId;
        var unload = ServiceManager.UnloadServices(unloadingFramework ? framework : null,
        [
            async () =>
            {
                Assert.Equal(callerThread, Environment.CurrentManagedThreadId);
                firstStarted = true;
                await release.Task.ConfigureAwait(false);
            },
            () =>
            {
                Assert.False(framework.IsInFrameworkUpdateThread);
                followingStarted = true;
                return Task.CompletedTask;
            },
        ]);

        Assert.True(firstStarted);
        Assert.False(followingStarted);
        Assert.False(unload.IsCompleted);
        release.SetResult();
        await unload.WaitAsync(WorkerTimeout, CancellationToken.None);
        Assert.True(followingStarted);
    }

    private static int PresentWithFrameworkContention(Func<int> present)
    {
        var status = 0;
        ExceptionDispatchInfo? workerFailure = null;
        var worker = new Thread(() =>
        {
            try
            {
                status = present();
            }
            catch (Exception exception)
            {
                workerFailure = ExceptionDispatchInfo.Capture(exception);
            }
        }) { IsBackground = true };

        bool returnedWhileFrameworkHeld;
        using (ThreadSafety.NativeFrameworkRenderSyncRoot.EnterScope())
        {
            worker.Start();
            returnedWhileFrameworkHeld = worker.Join(WorkerTimeout);
        }

        if (!returnedWhileFrameworkHeld)
            Assert.True(worker.Join(WorkerTimeout), "DXGI Present did not finish after framework release.");

        Assert.True(returnedWhileFrameworkHeld, "DXGI Present waited on framework admission.");
        workerFailure?.Throw();
        return status;
    }

    private static FrameTimingRecord AssertOverlayTiming(
        FrameTimingSummary summary, FrameTimingSource source, FrameTimingOutcome outcome, FrameTimingTarget target,
        FrameTimingRole role = FrameTimingRole.Draw)
    {
        var entry = Assert.Single(summary.Records, record => record.Source == source && record.Kind == FrameTimingRecordKind.Cadence);
        Assert.Equal(FrameTimingSpan.OverlayCallback, entry.Span);
        var callback = Assert.Single(summary.Records, record => record.Source == source && record.Kind == FrameTimingRecordKind.Elapsed &&
            record.Span == FrameTimingSpan.OverlayCallback);
        Assert.Equal(entry.OperationId, callback.OperationId);
        Assert.Equal(role, entry.Role);
        Assert.Equal(role, callback.Role);
        Assert.True(entry.StartTick <= callback.StartTick);
        Assert.Equal(outcome, callback.Outcome);
        Assert.Equal(target, callback.Target);
        Assert.Null(callback.NativeStatus);
        if (role != FrameTimingRole.Draw)
        {
            Assert.DoesNotContain(summary.Records, row => row.OperationId == entry.OperationId && row.Span == FrameTimingSpan.MainAdmission);
            return callback;
        }

        var admission = Assert.Single(summary.Records, record => record.OperationId == entry.OperationId && record.Span == FrameTimingSpan.MainAdmission);
        Assert.Equal(FrameTimingRecordKind.Elapsed, admission.Kind);
        Assert.Equal(source, admission.Source);
        Assert.Equal(outcome, admission.Outcome);
        Assert.Equal(target, admission.Target);
        return callback;
    }

    internal interface IFakeHook : IDalamudHook
    {
        int DisableCalls { get; }
    }

    private sealed class FakeHook<T>(T original) : Hook<T>((nint)1), IFakeHook
        where T : Delegate
    {
        private int disableCalls;

        public int DisableCalls => Volatile.Read(ref this.disableCalls);

        public override bool IsEnabled => !this.IsDisposed && this.DisableCalls == 0;

        public override string BackendName => "Shutdown test";

        public override T Original
        {
            get
            {
                this.CheckDisposed();
                return original;
            }
        }

        public override void Disable() => Interlocked.Increment(ref this.disableCalls);

        public override void Enable() => throw new NotSupportedException();
    }

    internal sealed class ShutdownFixture : IDisposable
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly Lazy<nint[]> AssertionLibraries = new(() => LoadAssertionLibraries());

        private readonly InterfaceManager manager;
        private readonly Func<Task> clearHooks;
        private readonly BackendConstructionTests.NativeComObject swapChain = new(18);
        private InterfaceManager.DisplayHooks? displayHooks;

        public ShutdownFixture()
        {
            this.manager = Uninitialized<InterfaceManager>();
            foreach (var field in typeof(InterfaceManager).GetFields(PrivateInstance))
            {
                if (field.FieldType == typeof(Lock) || field.FieldType == typeof(object))
                    field.SetValue(this.manager, Activator.CreateInstance(field.FieldType));
            }

            this.SetField("callbackLifetime", new InterfaceCallbackLifetime());
            this.SetField("framework", Uninitialized<Framework>());
            this.SetField("wndProcHookManager", Uninitialized<WndProcHookManager>());
            this.clearHooks = typeof(InterfaceManager).GetMethod("ClearHooks", PrivateInstance)!
                .CreateDelegate<Func<Task>>(this.manager);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate nint GetNativeCallback(nint apiObject);

        public InterfaceManager Manager => this.manager;

        public Task ClearHooks() => this.clearHooks();

        public ReShadeAddonInterface AttachReceiver(ReShadeAddonLifetimeTests.RegistrationFixture registration)
        {
            Assert.True(registration.Register());
            Assert.True(registration.TryAttach(out var attached));
            var receiver = Assert.IsType<ReShadeAddonInterface>(attached);
            this.SetField("nativeChain", (nint)10);
            this.SetField("selectedRoute", new ReShadeRoute(SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Late, RouteReason.Ready));
            this.BindDetour<Action<ReShadeHandlingMode>>("StartEventObservation")(ReShadeHandlingMode.Default);
            this.SetField("reShadeAddonInterface", receiver);
            this.BindDetour<Action<ReShadeAddonInterface, PresentationRoute>>("AttachReShadeReceiver")(receiver, PresentationRoute.Late);
            return receiver;
        }

        public Task DisposeServiceAsync() => ((IInternalAsyncDisposableService)this.manager).DisposeServiceAsync();

        public Dx11Win32Backend PrepareStepBackend(ReaderWriterLockSlim? drawDataLock = null)
        {
            this.SetField("dalamudAtlas", DispatchProxy.Create<IFontAtlas, PresentationTestFixture.ReadyAtlasProxy>());
            var backend = Uninitialized<Dx11Win32Backend>();
            if (drawDataLock is not null)
                typeof(Dx11Win32Backend).GetField("drawDataLock", PrivateInstance)!.SetValue(backend, drawDataLock);

            // These two tests stop in Step before accessing COM. Supply identity tokens only.
            Func<(nint, nint, nint)> target = () => (1, 2, 3);
            this.SetField("getGameTarget", target);
            this.SetField("getResizingChain", (Func<nint>)(() => 1));
            this.SetField("hasFullFramePresent", (Func<bool>)(() => true));
            typeof(Dx11Win32Backend).GetField("getGameTarget", PrivateInstance)!.SetValue(backend, target);
            typeof(Dx11Win32Backend).GetField("gameTextureId", PrivateInstance)!.SetValue(backend, (nint)3);
            var writer = new DynamicMethod("SetTestChain", typeof(void), [typeof(Dx11Win32Backend)], typeof(ShutdownFixture), true);
            var il = writer.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, typeof(Dx11Win32Backend).GetField("swapChain", PrivateInstance)!);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Conv_I);
            il.Emit(OpCodes.Stind_I);
            il.Emit(OpCodes.Ret);
            writer.CreateDelegate<Action<Dx11Win32Backend>>()(backend);
            this.SetField("backend", backend);
            return backend;
        }

        public void PrepareServiceDisposal(Action onBackendDispose)
        {
            // Assertion-handler disposal uses these native exports; retain the modules across fixtures.
            _ = AssertionLibraries.Value;
            foreach (var name in new[] { "clientState", "assertHandler" })
            {
                var fieldType = typeof(InterfaceManager).GetField(name, PrivateInstance)!.FieldType;
                var value = RuntimeHelpers.GetUninitializedObject(fieldType);
                GC.SuppressFinalize(value);
                this.SetField(name, value);
            }

            this.SetField("frameRetireActions", new List<InterfaceManager.Retirement>());
            this.SetField("pendingRetireQueue", new ConcurrentQueue<InterfaceManager.Retirement>());
            this.SetField("backend", new RecordingBackend(onBackendDispose));
        }

        private static nint[] LoadAssertionLibraries([CallerFilePath] string sourceFile = "")
        {
            var configuration = typeof(InterfaceShutdownTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
            var nativeDirectory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", "bin", configuration));
            return new[] { "cimgui.dll", "cimplot.dll", "cimguizmo.dll" }
                .Select(name => NativeLibrary.Load(Path.Combine(nativeDirectory, name)))
                .ToArray();
        }

        public object? GetField(string field)
        {
            var owner = this.FieldOwner(field);
            return owner.GetType().GetField(field, PrivateInstance)!.GetValue(owner);
        }

        public void InvokeStoppedEventCallbacks()
        {
            ((InterfaceCallbackLifetime)this.GetField("callbackLifetime")!).Stop();

            this.InvokeReShadeAddonPresentation(stopped: true);
            typeof(InterfaceManager).GetMethod("WndProcHookManagerOnPreWndProc", PrivateInstance)!
                .CreateDelegate<Action<WndProcEventArgs>>(this.manager)(null!);
            typeof(InterfaceManager).GetMethod("FrameworkOnUpdate", PrivateInstance)!
                .CreateDelegate<Action<IFramework>>(this.manager)(null!);
        }

        public void InvokeReShadeAddonPresentation(bool stopped = false)
        {
            // Neither a stopped receiver nor an event outside a game call may read a native identity.
            using var api = new BackendConstructionTests.NativeComObject(9);
            var accesses = 0;
            GetNativeCallback observe = _ => ++accesses;
            api.SetCallback(0, observe);
            api.SetCallback(8, observe);
            var vtable = Marshal.ReadIntPtr(api.Address);
            var queue = Unsafe.As<nint, ReShadeAddonInterface.ApiObject>(ref vtable);
            var chain = queue;
            var runtime = Unsafe.As<nint, ReShadeAddonInterface.EffectRuntime>(ref vtable);
            Bind<ReShadeAddonInterface.PresentDelegate>("Present")(ref queue, ref chain, [], [], []);
            Bind<ReShadeAddonInterface.RuntimeDelegate>("ReShadePresent")(ref runtime);
            Bind<ReShadeAddonInterface.RuntimeDelegate>("ReShadeOverlay")(ref runtime);
            if (stopped)
            {
                var commandList = queue;
                Bind<ReShadeAddonInterface.ExecuteCommandListDelegate>("ExecuteCommandList")(ref queue, ref commandList);
                foreach (var name in new[] { "DestroySwapChain", "InitSwapChain" })
                {
                    var callback = Bind<ReShadeAddonInterface.SwapChainDelegate>(name);
                    callback(ref chain, false);
                    callback(ref chain, true);
                }

                foreach (var name in new[] { "DestroyEffectRuntime", "InitEffectRuntime" })
                    Bind<ReShadeAddonInterface.RuntimeDelegate>(name)(ref runtime);
            }

            Assert.Equal(0, accesses);

            T Bind<T>(string name) where T : Delegate =>
                typeof(InterfaceManager).GetMethod("ReShadeAddonInterfaceOn" + name, PrivateInstance)!.CreateDelegate<T>(this.manager);
        }

        public void SelectDisplayRoute(nint chain, nint? displayChain = null) =>
            this.displayHooks = CreateDisplayRoute(this.manager, chain, displayChain);

        internal static InterfaceManager.DisplayHooks CreateDisplayRoute(InterfaceManager manager, nint chain, nint? displayChain = null)
        {
            // Use the real activation check, then allow the live target to be different during
            // a callback. The fixture owns the chains and substitutes only the native hooks.
            var target = typeof(InterfaceManager).GetField("getGameTarget", PrivateInstance)!;
            var liveTarget = target.GetValue(manager);
            var hooks = (InterfaceManager.DisplayHooks)Activator.CreateInstance(
                typeof(InterfaceManager.DisplayHooks), PrivateInstance, null, [manager, chain, displayChain ?? chain], null)!;
            typeof(InterfaceManager).GetField("displayHooks", PrivateInstance)!.SetValue(manager, hooks);
            target.SetValue(manager, (Func<(nint, nint, nint)>)(() => (1, chain, 1)));
            try
            {
                hooks.Activate();
                return hooks;
            }
            finally
            {
                target.SetValue(manager, liveTarget);
            }
        }

        public IFakeHook InstallHook(string hookField, string fallbackField, Action original, Action fallback, int originalStatus = 7)
        {
            var owner = this.FieldOwner(hookField);
            var field = owner.GetType().GetField(hookField, PrivateInstance)!;
            var hookType = field.FieldType;
            var delegateType = hookType.GetGenericArguments()[0];
            var originalDelegate = MakeContinuation(delegateType, original, originalStatus);
            var hook = (IFakeHook)typeof(FakeHook<>).MakeGenericType(delegateType)
                .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)[0]
                .Invoke([originalDelegate]);
            field.SetValue(owner, hook);
            owner.GetType().GetField(fallbackField, PrivateInstance)!.SetValue(owner, MakeContinuation(delegateType, fallback));
            return hook;
        }

        public T BindDetour<T>(string name) where T : Delegate
        {
            object owner = typeof(InterfaceManager).GetMethod(name, PrivateInstance) != null ? this.manager : this.GetDisplayHooks();
            var method = owner.GetType().GetMethod(name, PrivateInstance)!;
            var argumentTypes = method.GetParameters().Select(parameter => parameter.ParameterType.IsPointer
                ? typeof(nint)
                : parameter.ParameterType.IsEnum ? Enum.GetUnderlyingType(parameter.ParameterType) : parameter.ParameterType).ToArray();
            var adapter = new DynamicMethod(name + "TestAdapter", method.ReturnType, [owner.GetType(), .. argumentTypes], typeof(InterfaceShutdownTests), true);
            var il = adapter.GetILGenerator();
            for (var index = 0; index <= argumentTypes.Length; index++)
                il.Emit(OpCodes.Ldarg, (short)index);
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return adapter.CreateDelegate<T>(owner);
        }

        public Action<bool> CreateDetourInvoker(string name)
        {
            switch (name)
            {
                case "DxgiSwapChainPresentDetour":
                    var present = this.BindDetour<Func<nint, uint, uint, int>>(name);
                    return late => Assert.Equal(7, present(this.swapChain.Address, 0, late ? 0u : DXGI.DXGI_PRESENT_TEST));
                case "ReShadeDxgiSwapChainOnPresentDetour":
                    var reShadePresent = this.BindDetour<Action<nint, uint, nint>>(name);
                    return late => reShadePresent(this.swapChain.Address, late ? 0u : DXGI.DXGI_PRESENT_TEST, 0);
                case "AsHookDxgiSwapChainResizeBuffersDetour":
                    var resize = this.BindDetour<Func<nint, uint, uint, uint, int, uint, int>>(name);
                    return _ => Assert.Equal(7, resize(this.swapChain.Address, 0, 0, 0, 0, 0));
                case "KernelDeviceSwapChainPresentDetour":
                    var kernel = this.BindDetour<Action<nint>>(name);
                    return _ => kernel(1);
                case "KernelSwapChainResizeDetour":
                    var gameResize = this.BindDetour<Func<nint, byte>>(name);
                    return _ => Assert.Equal(7, gameResize(0));
                case "SetCursorDetour":
                    var cursor = this.BindDetour<Func<nint, nint>>(name);
                    return _ => Assert.Equal((nint)7, cursor(0));
                default:
                    throw new ArgumentOutOfRangeException(nameof(name));
            }
        }

        public void Dispose() => this.swapChain.Dispose();

        private object FieldOwner(string name) =>
            typeof(InterfaceManager).GetField(name, PrivateInstance) != null ? this.manager : this.GetDisplayHooks();

        private InterfaceManager.DisplayHooks GetDisplayHooks()
        {
            if (this.displayHooks != null)
                return this.displayHooks;

            if (this.GetField("getGameTarget") is not Func<(nint, nint, nint)> getTarget)
            {
                getTarget = () => (1, this.swapChain.Address, 1);
                this.SetField("getGameTarget", getTarget);
                this.SetField("getResizingChain", (Func<nint>)(() => 0));
            }

            this.SelectDisplayRoute(getTarget().Item2);
            return this.displayHooks!;
        }

        private static T Uninitialized<T>() where T : class
        {
            var instance = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
            GC.SuppressFinalize(instance);
            return instance;
        }

        private static Delegate MakeContinuation(Type delegateType, Action action, int returnValue = 7)
        {
            var signature = delegateType.GetMethod("Invoke")!;
            var parameters = signature.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
            var method = new DynamicMethod("ShutdownTestContinuation", signature.ReturnType, [typeof(Action), .. parameters], typeof(InterfaceShutdownTests), true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, typeof(Action).GetMethod(nameof(Action.Invoke))!);
            if (signature.ReturnType != typeof(void))
            {
                il.Emit(OpCodes.Ldc_I4, returnValue);
                if (signature.ReturnType == typeof(nint))
                    il.Emit(OpCodes.Conv_I);
                if (signature.ReturnType == typeof(byte))
                    il.Emit(OpCodes.Conv_U1);
            }

            il.Emit(OpCodes.Ret);
            return method.CreateDelegate(delegateType, action);
        }

        public void SetField(string field, object value) => typeof(InterfaceManager).GetField(field, PrivateInstance)!.SetValue(this.manager, value);
    }

    private sealed class FrameworkDispatcher : IDisposable
    {
        private readonly CancellationTokenSource frameworkDestroy = new();
        private readonly CancellationTokenSource frameworkDestroyed = new();
        private readonly ManualResetEventSlim stop = new();
        private readonly Thread thread;
        private readonly bool runDispatcher;

        public FrameworkDispatcher(Framework framework, bool unloading = false, bool destroyed = false)
        {
            var scheduler = new ThreadBoundTaskScheduler();
            this.thread = new Thread(() =>
            {
                while (!this.stop.IsSet)
                {
                    scheduler.Run();
                    this.stop.Wait(TimeSpan.FromMilliseconds(10));
                }
            }) { IsBackground = true, Name = "Service unload framework regression" };
            scheduler.BoundThread = this.thread;
            if (unloading)
                this.frameworkDestroy.Cancel();
            if (destroyed)
                this.frameworkDestroyed.Cancel();

            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(Framework).GetField("frameworkDestroy", privateInstance)!.SetValue(framework, this.frameworkDestroy);
            typeof(Framework).GetField("frameworkDestroyed", privateInstance)!.SetValue(framework, this.frameworkDestroyed);
            typeof(Framework).GetField("frameworkThreadTaskScheduler", privateInstance)!.SetValue(framework, scheduler);
            typeof(Framework).GetField("<FrameworkThreadTaskFactory>k__BackingField", privateInstance)!.SetValue(framework,
                new TaskFactory(this.frameworkDestroyed.Token, TaskCreationOptions.None, TaskContinuationOptions.None, scheduler));
            this.runDispatcher = !destroyed;
            if (this.runDispatcher)
                this.thread.Start();
        }

        // Unload can resume the test on the dispatcher. Only then hop to the pool before joining it.
        public ConfiguredTaskAwaitable LeaveThread() => Task.CompletedTask.ConfigureAwait(
            Thread.CurrentThread == this.thread ? ConfigureAwaitOptions.ForceYielding : ConfigureAwaitOptions.ContinueOnCapturedContext);

        public void Dispose()
        {
            this.stop.Set();
            if (this.runDispatcher)
                Assert.True(this.thread.Join(WorkerTimeout), "The framework dispatcher did not finish.");
            this.stop.Dispose();
            this.frameworkDestroy.Dispose();
            this.frameworkDestroyed.Dispose();
        }
    }

    private sealed class RecordingBackend(Action onDispose) : IWin32Backend
    {
        public event ImGuiBuildUiDelegate? BuildUi { add { } remove { } }

        public event ImGuiNewInputFrameDelegate? NewInputFrame { add { } remove { } }

        public event ImGuiNewRenderFrameDelegate? NewRenderFrame { add { } remove { } }

        public event Action? PostCopy { add { } remove { } }

        public bool UpdateCursor { get; set; }

        public string? IniPath { get; set; }

        public nint DeviceHandle => throw new NotSupportedException();

        public IImGuiInputHandler InputHandler => throw new NotSupportedException();

        public IImGuiRenderer Renderer => throw new NotSupportedException();

        public bool IsResizeInProgress => throw new NotSupportedException();

        public void Dispose() => onDispose();

        public void Step() => throw new NotSupportedException();

        public FrameTimingOutcome Step(FrameTimingProbe probe) => throw new NotSupportedException();

        public bool TryReadViewportBackBuffer(uint viewportId, Action<nint> reader) => throw new NotSupportedException();

        public IDisposable BeginResize() => throw new NotSupportedException();

        public void OnPreResize() => throw new NotSupportedException();

        public void OnPostResize(int newWidth, int newHeight) => throw new NotSupportedException();

        public void InvalidateFonts() => throw new NotSupportedException();

        public bool IsImGuiCursor(nint cursorHandle) => throw new NotSupportedException();

        public bool IsMainViewportFullScreen() => throw new NotSupportedException();

        public nint? ProcessWndProcW(HWND hWnd, uint msg, WPARAM wParam, LPARAM lParam) => throw new NotSupportedException();
    }

    private sealed class ContinuationException : Exception
    {
    }
}
