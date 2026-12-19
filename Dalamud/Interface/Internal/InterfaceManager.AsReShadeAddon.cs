using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Internal;

/// <summary>Correlates synchronous ReShade callbacks with the selected game publication.</summary>
internal unsafe partial class InterfaceManager
{
    private void AttachReShadeReceiver(ReShadeAddonInterface receiver, PresentationRoute selected)
    {
        receiver.InitSwapChain += this.ReShadeAddonInterfaceOnInitSwapChain;
        receiver.DestroySwapChain += this.ReShadeAddonInterfaceOnDestroySwapChain;
        receiver.InitEffectRuntime += this.ReShadeAddonInterfaceOnInitEffectRuntime;
        receiver.DestroyEffectRuntime += this.ReShadeAddonInterfaceOnDestroyEffectRuntime;
        receiver.ExecuteCommandList += this.ReShadeAddonInterfaceOnExecuteCommandList;
        receiver.Present += this.ReShadeAddonInterfaceOnPresent;
        if (selected == PresentationRoute.Late)
            receiver.ReShadePresent += this.ReShadeAddonInterfaceOnReShadePresent;
        if (selected == PresentationRoute.Overlay)
            receiver.ReShadeOverlay += this.ReShadeAddonInterfaceOnReShadeOverlay;
    }

    // A color space reset and a failed resize can both deliver this pair. Only the game
    // replacement boundary owns resize scopes, plugin notifications and buffer validation.
    private void ReShadeAddonInterfaceOnDestroySwapChain(ref ReShadeAddonInterface.ApiObject swapChain, bool resize)
        => this.ObserveReShadeLifecycle(ref swapChain);

    private void ReShadeAddonInterfaceOnInitSwapChain(ref ReShadeAddonInterface.ApiObject swapChain, bool resize)
        => this.ObserveReShadeLifecycle(ref swapChain);

    private void ObserveReShadeLifecycle(ref ReShadeAddonInterface.ApiObject swapChain)
    {
        using var callback = this.callbackLifetime.Enter();
        if (callback.CanUseBackend && this.eventAdmission?.SwapChainLifecycle(swapChain.GetNative()) == true)
            this.ReportEventRoute();
    }

    private void ReShadeAddonInterfaceOnInitEffectRuntime(ref ReShadeAddonInterface.EffectRuntime runtime)
    {
        using var callback = this.callbackLifetime.Enter();
        if (callback.CanUseBackend && this.eventAdmission is { } admission && runtime.GetNative() == this.nativeChain &&
            admission.RuntimeInitialized((nint)runtime.AsPointer(), runtime.GetCommandQueue(), this.nativeChain))
            this.ReportEventRoute();
    }

    private void ReShadeAddonInterfaceOnDestroyEffectRuntime(ref ReShadeAddonInterface.EffectRuntime runtime)
    {
        using var callback = this.callbackLifetime.Enter();
        if (callback.CanUseBackend && this.eventAdmission?.RuntimeDestroyed((nint)runtime.AsPointer()) == true)
            this.ReportEventRoute();
    }

    private void ReShadeAddonInterfaceOnExecuteCommandList(
        ref ReShadeAddonInterface.ApiObject queue, ref ReShadeAddonInterface.ApiObject commandList)
    {
        if (nativePresentDepth == 1 && this.eventAdmission is { CanObserve: true } admission)
            admission.ExecuteCommandList((nint)queue.AsPointer());
    }

    private void ReShadeAddonInterfaceOnPresent(
        ref ReShadeAddonInterface.ApiObject queue,
        ref ReShadeAddonInterface.ApiObject swapChain,
        ReadOnlySpan<RECT> sourceRect,
        ReadOnlySpan<RECT> destRect,
        ReadOnlySpan<RECT> dirtyRects)
    {
        // The validated kernel body calls ordinary full-frame Present. An unexpected region
        // cannot establish coverage or rule out scrolling, so do not draw on that output.
        this.ObserveReShadeEvent(PresentationRoute.Present, swapChain.AsPointer(), (nint)queue.AsPointer(), null,
                                 sourceRect.IsEmpty && destRect.IsEmpty && dirtyRects.IsEmpty);
    }

    private void ReShadeAddonInterfaceOnReShadePresent(ref ReShadeAddonInterface.EffectRuntime runtime)
        => this.ObserveReShadeEvent(PresentationRoute.Late, null, 0, runtime.AsPointer(), true);

    private void ReShadeAddonInterfaceOnReShadeOverlay(ref ReShadeAddonInterface.EffectRuntime runtime)
        => this.ObserveReShadeEvent(PresentationRoute.Overlay, null, 0, runtime.AsPointer(), true);

    private void ObserveReShadeEvent(
        PresentationRoute source, ReShadeAddonInterface.ApiObject* chain, nint queue,
        ReShadeAddonInterface.EffectRuntime* runtime, bool fullCoverage)
    {
        using var callback = this.callbackLifetime.Enter();
        if (!callback.CanUseBackend)
            return;

        // A listener's job is fixed at entry. In particular, event 74 can identify the chain
        // for a later event without ever being a draw attempt on this route.
        var role = source == PresentationRoute.Present && this.selectedRoute?.Route != source
                       ? FrameTimingRole.Correlation
                       : this.RouteStatus?.Route == source ? FrameTimingRole.Draw : FrameTimingRole.Observation;
        var timing = FrameTimingRecorder.Instance.Begin(
            source switch
            {
                PresentationRoute.Present => FrameTimingSource.ReShadePresent,
                PresentationRoute.Late => FrameTimingSource.ReShadeLatePresent,
                _ => FrameTimingSource.ReShadeOverlay,
            },
            FrameTimingSpan.OverlayCallback, out _, role);
        var check = role == FrameTimingRole.Draw ? timing.Begin(FrameTimingSpan.MainAdmission) : default;
        var classified = role == FrameTimingRole.Correlation;
        var outcome = FrameTimingOutcome.OtherTarget;
        var target = FrameTimingTarget.Other;
        try
        {
            if (nativePresentDepth != 1 || this.publicationThread != Environment.CurrentManagedThreadId ||
                this.eventAdmission is not { CanObserve: true } admission ||
                (source != PresentationRoute.Present && this.selectedRoute?.Route != source))
                return;

            if (this.backend is not Dx11Win32Backend active || !this.IsGameFrameCurrent(this.publicationGeneration) ||
                !this.MatchesCurrentTarget(active, this.publicationKernel))
            {
                admission.Invalidate();
                return;
            }

            var native = chain != null ? chain->GetNative() : runtime->GetNative();
            if (native == this.nativeChain)
            {
                target = FrameTimingTarget.Display;
                outcome = FrameTimingOutcome.Skipped;
            }

            // Reserve once, even on contention, before trying to reacquire the framework guard.
            if (runtime != null && native == this.nativeChain)
                queue = runtime->GetCommandQueue();

            // Only this synchronous owner can add a delivery. Take the sample after the
            // native queries in case a proxy reentered the dispatcher during a query.
            var deliveries = admission.Deliveries;
            var duplicates = admission.Duplicates;
            var draw = chain != null
                           ? admission.Present(queue, (nint)chain, native, fullCoverage)
                           : native == this.nativeChain && admission.RuntimeEvent((nint)runtime, queue, native);
            if (admission.Deliveries != deliveries)
            {
                timing.RecordPoint(
                    admission.Duplicates != duplicates ? FrameTimingSpan.MainDuplicate :
                    deliveries != duplicates ? FrameTimingSpan.MainAmbiguousRepeat : FrameTimingSpan.MainDelivery,
                    FrameTimingTarget.Display);
                classified = true;
            }

            if (!draw)
                return;

            using var frameworkGuard = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.MainFrameworkGuard));
            using var framework = ThreadSafety.EnterFramework(tryOnly: true);
            frameworkGuard.End(framework.Acquired ? FrameTimingOutcome.Completed : FrameTimingOutcome.Contended);
            if (!framework.Acquired)
            {
                admission.Contended();
                timing.RecordPoint(FrameTimingSpan.MainContention, target);
                outcome = FrameTimingOutcome.Contended;
                return;
            }

            using var renderGuard = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.MainRenderGuard));
            using var renderLock = new FrameTimingRenderLock(this.renderDalamudLock, ref this.renderDepth);
            renderGuard.End();
            if (!admission.CanObserve || !this.IsGameFrameCurrent(this.publicationGeneration) ||
                !this.HasCurrentSnapshot(active, this.publicationKernel))
            {
                admission.Invalidate();
                outcome = FrameTimingOutcome.Suspended;
                return;
            }

            check.End(FrameTimingOutcome.Completed, target);
            check = default;
            outcome = this.DrawPublishedFrame(active, this.publicationKernel, this.publicationGeneration, timing, admission);
            // Render can report a failed operation even when the retained device remains healthy.
            // Abort the publication just as on a thrown error, before another event can add a strike.
            if (outcome != FrameTimingOutcome.Completed && admission.CanObserve)
                admission.Invalidate();
        }
        catch (Exception ex)
        {
            outcome = FrameTimingOutcome.Failed;
            this.eventAdmission?.Invalidate();
            Log.Error(ex, "Failed to draw at ReShade {Event}", source);
        }
        finally
        {
            if (!classified)
                timing.RecordPoint(FrameTimingSpan.MainRejected, target);
            check.End(outcome, target);
            timing.End(outcome, target);
        }
    }
}
