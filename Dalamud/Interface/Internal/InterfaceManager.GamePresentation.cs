using System.Collections.Concurrent;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal;

/// <summary>Owns the game Present and resize callbacks.</summary>
internal unsafe partial class InterfaceManager
{
    [ThreadStatic]
    private static int nativePresentDepth;

    private readonly Func<(nint Kernel, nint Chain, nint Texture)> getGameTarget = SwapChainHelper.GetGameTarget;
    private readonly Func<nint> getResizingChain = SwapChainHelper.GetResizingChain;

    // Announce replacement under a short guard BEFORE draining a provisional acquisition.
    // Never hold the announcement guard across construction, a snapshot lock or a native continuation.
    private readonly Lock gameTargetLock = new();
    private readonly Lock gameAcquisitionLock = new();
    private int publicationThread;
    private int publicationGeneration;
    private nint publicationKernel;
    private bool pendingDisplayDraw;
    private bool observedDisplayResult;
    private int gameTargetGeneration;
    private int gameResizeCount;
    private nint acquiringKernel;
    private int gamePresentActive; // Managed thread ID of the outer call, including frames without a publication.
    private bool gameSetupStarted;
    private Func<bool>? hasFullFramePresent;
    private Hook<GameResizeDelegate>? kernelSwapChainResizeHook;
    private GameResizeDelegate? kernelSwapChainResizeFallback;

    // Windows x64. All seven inspected callers pass the chain in RCX and test the byte in AL.
    private delegate byte GameResizeDelegate(nint thisPtr);

    private bool IsGamePresentationVerified => this.hasFullFramePresent?.Invoke() == true;

    // The framework readiness check comes first. A missing target costs one sample per tick, with no cached borrow.
    private ComPtr<IDXGISwapChain> TryStartGameSetup()
    {
        if (this.gameSetupStarted || this.hookCleanupTask != null)
            return default;

        var target = this.getGameTarget();
        if (target.Kernel == 0 || target.Chain == 0 || target.Texture == 0)
            return default;

        // Font setup can outlast this sample. Only retain the chain for detection and window queries.
        var chain = new ComPtr<IDXGISwapChain>((IDXGISwapChain*)target.Chain);
        this.gameSetupStarted = true;
        return chain;
    }

    private void UpdateGameViewportFlags()
    {
        var disabled = this.dalamudConfiguration.IsDisableViewport ||
                       ImGui.GetPlatformIO().Monitors.Size == 1 ||
                       this.backend!.IsMainViewportFullScreen();
        if (disabled)
            ImGui.GetIO().ConfigFlags &= ~ImGuiConfigFlags.ViewportsEnable;
        else
            ImGui.GetIO().ConfigFlags |= ImGuiConfigFlags.ViewportsEnable;
    }

    // Caller owns gameTargetLock and hookCleanupLock. The service publication commits this acquisition.
    private bool CanPublishGameBackend(IDXGISwapChain* chain, ID3D11Texture2D* texture, int generation) =>
        this.hookCleanupTask == null && this.backend == null && this.IsGamePresentationVerified &&
        this.gameResizeCount == 0 && this.gameTargetGeneration == generation &&
        this.getGameTarget() == (this.acquiringKernel, (nint)chain, (nint)texture);

    private Dx11Win32Backend? AcquireGameBackend(nint kernel, int generation)
    {
        using var acquisition = this.gameAcquisitionLock.EnterScope();
        if (this.isInitializingBackend || this.backendInitializationFailed || !this.IsGameFrameCurrent(generation))
            return null;

        if (this.backend is Dx11Win32Backend { IsRenderingTerminated: true } terminal)
            return this.getResizingChain() == kernel ? terminal : null;

        var target = this.getGameTarget();
        if (target.Kernel != kernel || target.Chain == 0 || target.Texture == 0)
            return null;

        if (!this.CanUseGameBuffer(target, generation))
            return null;

        var chain = (IDXGISwapChain*)target.Chain;
        var texture = (ID3D11Texture2D*)target.Texture;
        if (this.backend is Dx11Win32Backend backend)
        {
            if (backend.MatchesGameTarget(chain, texture))
                return backend;

            // A replacement may install an entirely different chain without resizing the old one.
            this.eventAdmission?.Invalidate();
            backend.SetMultithreadProtectionRequest(this.RequestProtectionForChain(target.Chain));
            using var replacement = backend.BeginResize();
            backend.OnPreResize();
            if (this.IsGameFrameCurrent(generation) && this.getGameTarget() == target &&
                (backend.TryUpdateGameTarget(chain, texture) || backend.IsRenderingTerminated))
                return backend;

            return null;
        }

        ThreadSafety.AssertMainThread();
        this.isInitializingBackend = true;
        this.acquiringKernel = kernel;
        try
        {
            return this.InitBackend(chain, texture, generation);
        }
        finally
        {
            this.acquiringKernel = 0;
            this.isInitializingBackend = false;
        }
    }

    private bool IsGameFrameCurrent(int generation) =>
        Volatile.Read(ref this.gameResizeCount) == 0 && Volatile.Read(ref this.gameTargetGeneration) == generation &&
        Volatile.Read(ref this.hookCleanupTask) == null && this.IsGamePresentationVerified;

    private void KernelDeviceSwapChainPresentDetour(nint thisPtr)
    {
        using var callback = this.callbackLifetime.Enter();
        var original = callback.IsTracked ? this.kernelDeviceSwapchainPresentHook!.Original : this.kernelDeviceSwapchainPresentFallback!;
        var timing = FrameTimingRecorder.Instance.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
        var outcome = FrameTimingOutcome.Failed;
        var generation = Volatile.Read(ref this.gameTargetGeneration);
        var outer = false;
        var returned = false;
        try
        {
            var frame = FrameTimingOutcome.Failed;
            try
            {
                if (!callback.CanUseBackend)
                {
                    frame = FrameTimingOutcome.Shutdown;
                }
                else if (thisPtr == 0 || !this.IsGamePresentationVerified || Volatile.Read(ref this.gamePresentActive) != 0)
                {
                    frame = FrameTimingOutcome.Skipped;
                }
                else
                {
                    // Identify the kernel call without reading a potentially unavailable back buffer.
                    if (Volatile.Read(ref this.gameResizeCount) != 0 || this.getResizingChain() != thisPtr)
                    {
                        frame = FrameTimingOutcome.OtherTarget;
                    }
                    else
                    {
                        outer = Interlocked.CompareExchange(ref this.gamePresentActive, Environment.CurrentManagedThreadId, 0) == 0;
                        frame = outer ? this.DrawGameFrame(thisPtr, generation, timing) : FrameTimingOutcome.Skipped;
                    }
                }
            }
            catch (OperationCanceledException) when (!this.IsGameFrameCurrent(generation))
            {
                frame = FrameTimingOutcome.Suspended;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to draw the game frame");
            }

            // All guards acquired by this frame have left scope. Keep the recursion guard through native return.
            if (outer)
                this.observedDisplayResult = false;

            nativePresentDepth++;
            try
            {
                CallTimedOriginalKernelDeviceSwapChainPresent(original, thisPtr, timing);
                returned = true;
            }
            finally
            {
                nativePresentDepth--;
            }

            outcome = frame;
        }
        finally
        {
            if (outer)
                this.FinishGamePresentation(generation, returned, timing);

            timing.End(outcome);
        }
    }

    private void FinishGamePresentation(int generation, bool returned, FrameTimingProbe timing)
    {
        this.publicationThread = 0;
        var admission = this.eventAdmission;
        try
        {
            if (returned && this.pendingDisplayDraw && !this.displayDelivered && this.IsGameFrameCurrent(generation))
            {
                timing.RecordPoint(FrameTimingSpan.MainMiss, FrameTimingTarget.Display);
                this.displayUnavailable = true;
                this.ReportFrameRoute(true, false);
            }

            if (admission == null)
                return;

            if (returned && admission.CanObserve && (!this.IsGameFrameCurrent(generation) ||
                this.backend is not Dx11Win32Backend { IsRenderingTerminated: false } live ||
                !this.MatchesCurrentTarget(live, this.publicationKernel)))
                admission.Invalidate();

            // Resolve the miss only after native return. A capture that already stopped
            // keeps this call open, even when the next call uses the game route.
            var (strike, causes) = admission.EndFrame(returned);
            if ((causes & ReShadeEventAdmission.Failure.Missing) != 0)
                timing.RecordPoint(FrameTimingSpan.MainMiss, FrameTimingTarget.Display);
            if (strike != 0)
                Log.Information("ReShade delivery strike {Strike}, causes {Causes}", strike, causes);

            this.ReportEventRoute();
        }
        catch (Exception ex)
        {
            // An overlay failure must neither replace the native result nor strand the next game call.
            admission?.Invalidate();
            Log.Error(ex, "Failed to assess game presentation");
        }
        finally
        {
            this.pendingDisplayDraw = false;
            this.displayDelivered = false;
            Volatile.Write(ref this.gamePresentActive, 0);
        }
    }

    private FrameTimingOutcome DrawGameFrame(nint kernel, int generation, FrameTimingProbe timing)
    {
        using var frameworkGuard = ThreadSafety.EnterFramework(tryOnly: true);
        if (!frameworkGuard.Acquired)
        {
            timing.RecordPoint(FrameTimingSpan.MainContention, FrameTimingTarget.Display);
            return FrameTimingOutcome.Contended;
        }

        Dx11Win32Backend? active;
        using (var admission = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.KernelStepAdmission)))
        using (new FrameTimingRenderLock(this.renderDalamudLock, ref this.renderDepth))
        {
            // Kernel Present returns void. Only a matching DXGI continuation can supply its result.
            if (!this.observedDisplayResult && this.backend is Dx11Win32Backend retained)
                retained.ObserveBeforeStep(timing.Gpu);

            active = this.AcquireGameBackend(kernel, generation);
            if (active == null || !this.IsGameFrameCurrent(generation))
            {
                admission.End(FrameTimingOutcome.BackendUnavailable);
                return FrameTimingOutcome.BackendUnavailable;
            }

            var readiness = this.CheckAtlas(active);
            admission.End(readiness.Outcome);
            if (readiness.Backend == null)
            {
                // Startup texture work can itself be needed to finish the first frame.
                this.ProcessGameQueue(this.runBeforeImGuiRender, active, kernel, generation);
                this.ProcessGameQueue(this.runAfterImGuiRender, active, kernel, generation);
                return readiness.Outcome;
            }
        }

        var target = active.IsRenderingTerminated ? default : this.getGameTarget();
        var currentRoute = target.Chain != 0 && target.Chain == this.routeChain;
        var admissionState = currentRoute ? this.eventAdmission : null;
        if (!currentRoute)
        {
            this.eventAdmission?.Invalidate();
        }
        else if (admissionState != null)
        {
            if (active.ObserveGameTextureReplacement())
                admissionState.Invalidate(replaced: true);

            if (this.selectedRoute?.Route == PresentationRoute.Overlay && !active.SupportsReShadeOverlay)
            {
                admissionState.Invalidate();
                admissionState = null;
            }
        }

        var drawAtEvent = admissionState?.BeginFrame(this.nativeChain, generation) == true;
        var drawAtDisplay = currentRoute && !this.displayUnavailable && this.displayHooks is { IsReady: true };
        if (!active.IsRenderingTerminated)
            this.ReportFrameRoute(currentRoute, drawAtDisplay);

#if DEBUG
        // Measure on the game side for every route, even when DXGI supplied the previous result.
        if (nativePresentDepth == 0)
            active.ObserveProtectionBeforeStep();
#endif

        // Texture dispatch uses render-lock ownership as permission to execute inline. Never hold it in BuildUi.
        var step = active.Step(timing);
        var terminal = active.IsRenderingTerminated;
        if (!terminal && (step != FrameTimingOutcome.Completed || !active.HasGameSnapshot))
            return step == FrameTimingOutcome.Completed ? FrameTimingOutcome.MissingSnapshot : step;

        // Only the route selected before Step gets a draw operation. Step and the native
        // continuation stay on the kernel probe even when the game draws here.
        var overlay = terminal || drawAtEvent || drawAtDisplay
                          ? default
                          : FrameTimingRecorder.Instance.Begin(
                              FrameTimingSource.GameOverlay, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw);
        const FrameTimingTarget display = FrameTimingTarget.Display;
        var outcome = FrameTimingOutcome.Failed;
        try
        {
            overlay.RecordPoint(FrameTimingSpan.MainDelivery, display);
            using var check = new FrameTimingSpanScope(overlay.Begin(FrameTimingSpan.MainAdmission), display);
            using var guard = new FrameTimingSpanScope(overlay.Begin(FrameTimingSpan.MainRenderGuard));
            using var renderLock = new FrameTimingRenderLock(this.renderDalamudLock, ref this.renderDepth);
            guard.End();
            if (!this.IsGameFrameCurrent(generation) || (!terminal && !this.HasCurrentSnapshot(active, kernel)))
            {
                outcome = FrameTimingOutcome.Suspended;
                check.End(outcome);
                return outcome;
            }

            check.End();
            if (!terminal)
            {
                this.CumulativePresentCalls++;
                this.publicationKernel = kernel;
                this.publicationGeneration = generation;
                if (drawAtEvent || drawAtDisplay)
                {
                    this.pendingDisplayDraw = drawAtDisplay;
                    this.publicationThread = Environment.CurrentManagedThreadId;
                    admissionState?.Publish();
                    return FrameTimingOutcome.Completed;
                }
            }

            outcome = this.DrawPublishedFrame(active, kernel, generation, overlay);
            if (outcome == FrameTimingOutcome.Completed && admissionState != null &&
                this.IsGameFrameCurrent(generation) && this.MatchesCurrentTarget(active, kernel))
            {
                this.publicationThread = Environment.CurrentManagedThreadId;
                admissionState.Publish();
            }

            return outcome;
        }
        finally
        {
            overlay.End(outcome, display);
        }
    }

    private FrameTimingOutcome DrawPublishedFrame(
        Dx11Win32Backend active, nint kernel, int generation, FrameTimingProbe timing, ReShadeEventAdmission? admission = null)
    {
        const FrameTimingTarget target = FrameTimingTarget.Display;
        timing.RecordPoint(FrameTimingSpan.MainReadyAttempt, target);
        using (var before = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.MainPreQueue), target))
        {
            this.ProcessGameQueue(this.runBeforeImGuiRender, active, kernel, generation);
            before.End();
        }

        if (!this.IsGameFrameCurrent(generation))
            return FrameTimingOutcome.Suspended;

        var outcome = FrameTimingOutcome.Suspended;
        if (!active.IsRenderingTerminated)
        {
            if (!this.HasCurrentSnapshot(active, kernel))
                return FrameTimingOutcome.Suspended;

            outcome = active.RenderGameFrame(timing, admission, generation);
            if (!this.IsGameFrameCurrent(generation) ||
                (outcome != FrameTimingOutcome.Completed && !active.IsRenderingTerminated))
                return outcome;
        }

        using (var after = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.MainPostQueue), target))
        {
            this.ProcessGameQueue(this.runAfterImGuiRender, active, kernel, generation);
            after.End();
        }

        return outcome;
    }

    private void ProcessGameQueue(ConcurrentQueue<Action> queue, Dx11Win32Backend active, nint kernel, int generation)
    {
        var phase = queue == this.runBeforeImGuiRender ? OptionalRenderQueue.Phase.Before : OptionalRenderQueue.Phase.After;
        var batch = Volatile.Read(ref this.optionalRenderQueue) is { } optional ? optional.BeginPhase(phase) : default;

        // A read or conversion can reenter resize. Leave the rest of the queue for the next valid frame.
        while (!queue.IsEmpty && this.IsGameFrameCurrent(generation) &&
               (active.IsRenderingTerminated || this.MatchesCurrentTarget(active, kernel)) &&
               queue.TryDequeue(out var action))
            action.InvokeSafely();

        while (batch.HasBudget && this.IsGameFrameCurrent(generation) &&
               !active.IsRenderingTerminated && this.MatchesCurrentTarget(active, kernel))
        {
            if (!batch.TryRunNext())
                break;
        }
    }

    private bool HasCurrentSnapshot(Dx11Win32Backend active, nint kernel) =>
        active.HasGameSnapshot && this.MatchesCurrentTarget(active, kernel);

    private bool MatchesCurrentTarget(Dx11Win32Backend active, nint kernel)
    {
        var target = this.getGameTarget();
        return !active.IsResizeInProgress && target.Kernel == kernel &&
               active.MatchesGameTarget((IDXGISwapChain*)target.Chain, (ID3D11Texture2D*)target.Texture);
    }

    private byte KernelSwapChainResizeDetour(nint thisPtr)
    {
        using var callback = this.callbackLifetime.Enter();
        var original = callback.IsTracked ? this.kernelSwapChainResizeHook!.Original : this.kernelSwapChainResizeFallback!;
        if (!callback.CanUseBackend || thisPtr == 0 || this.getResizingChain() != thisPtr)
            return original(thisPtr);

        int generation;
        this.eventAdmission?.Invalidate();
        using (this.gameTargetLock.EnterScope())
        {
            Interlocked.Increment(ref this.gameResizeCount);
            generation = Interlocked.Increment(ref this.gameTargetGeneration);
        }

        Dx11Win32Backend? active = null;
        IDisposable? resize = null;
        try
        {
            try
            {
                active = this.backend as Dx11Win32Backend;
                if (active?.IsSnapshotLockHeld == true)
                {
                    // Unexpected third-party reentry. Keep the current reader's references alive and recover
                    // on the next outer game call. Waiting on our own reader or writer would deadlock.
                    active.InvalidateGameTarget();
                }
                else
                {
                    // A constructor which raced the announcement must finish rolling back before replacement.
                    // The guard is recursive for same-thread reentry and never spans the native call.
                    using (this.gameAcquisitionLock.EnterScope())
                        active = this.backend as Dx11Win32Backend;

                    resize = active?.BeginResize();
                    active?.SetMultithreadProtectionRequest(this.RequestProtectionForChain(this.getGameTarget().Chain));
                    this.ResizeBuffers?.InvokeSafely();
                    active?.OnPreResize();
                }
            }
            catch (Exception ex)
            {
                active?.InvalidateGameTarget();
                Log.Error(ex, "Failed to prepare for game swap-chain replacement");
            }

            var result = original(thisPtr);
            // A zero return tells the caller to destroy even apparently valid resources. On success the
            // game may have recovered the previous buffer after a failed ResizeBuffers. Query the real texture.
            if (result != 0 && resize != null && active != null)
            {
                try
                {
                    using var acquisition = this.gameAcquisitionLock.EnterScope();
                    if (Volatile.Read(ref this.gameResizeCount) == 1 && Volatile.Read(ref this.gameTargetGeneration) == generation &&
                        Volatile.Read(ref this.hookCleanupTask) == null)
                    {
                        var target = this.getGameTarget();
                        if (target.Kernel == thisPtr && this.CanUseGameBuffer(target, generation))
                        {
                            active.SetMultithreadProtectionRequest(this.RequestProtectionForChain(target.Chain));
                            active.TryUpdateGameTarget((IDXGISwapChain*)target.Chain, (ID3D11Texture2D*)target.Texture);
                        }
                    }
                }
                catch (Exception ex)
                {
                    active.InvalidateGameTarget();
                    Log.Error(ex, "Failed to reacquire the game target");
                }
            }

            return result;
        }
        finally
        {
            try
            {
                resize?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to close the game resize scope");
            }

            Interlocked.Decrement(ref this.gameResizeCount);
        }
    }
}
