using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData((int)ReShadeHandlingMode.Default, (int)PresentationRoute.Late, (int)FrameTimingSource.ReShadeLatePresent)]
    [InlineData((int)ReShadeHandlingMode.ReShadeAddonPresent, (int)PresentationRoute.Present, (int)FrameTimingSource.ReShadePresent)]
    [InlineData((int)ReShadeHandlingMode.ReShadeAddonReShadeOverlay, (int)PresentationRoute.Overlay, (int)FrameTimingSource.ReShadeOverlay)]
    public void EventTimingSeparatesCorrelationObservationRepeatsAndMisses(int setting, int choice, int source)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route, (ReShadeHandlingMode)setting, (PresentationRoute)choice)
            {
                RepeatProbe = true,
            };
            route.BeforeNative += () =>
            {
                events.Foreign = route.NativeCalls == 4;
                events.Dispatch();
                if (route.NativeCalls == 2)
                    events.Dispatch();
            };

            var details = CaptureOptionalWork(DetailGroup.All, () =>
            {
                route.Present(); // Qualify.
                route.Present(); // First delivery draws, repeat causes one strike.
                route.Present(); // Requalify.
                route.Present(); // Foreign-only delivery leaves a miss at native return.
            });

            Assert.Equal(2, events.Admission.Strikes);
            var records = FrameTimingRecorder.Instance.FrozenCapture!.Summary.Records;
            var callbacks = records.Where(row => row.Span == FrameTimingSpan.OverlayCallback && row.Kind == FrameTimingRecordKind.Cadence).ToArray();
            var selected = (FrameTimingSource)source;
            var correlations = selected == FrameTimingSource.ReShadePresent ? 0 : 5;
            Assert.Equal(7 + correlations, callbacks.Length);
            Assert.Equal(correlations, callbacks.Count(row => row.Role == FrameTimingRole.Correlation && row.Source == FrameTimingSource.ReShadePresent));
            Assert.Equal(2, callbacks.Count(row => row.Role == FrameTimingRole.Observation && row.Source == selected));
            Assert.Equal(3, callbacks.Count(row => row.Role == FrameTimingRole.Draw && row.Source == selected));
            Assert.Equal(2, callbacks.Count(row => row.Role == FrameTimingRole.Draw && row.Source == FrameTimingSource.GameOverlay));
            Assert.Equal(callbacks.Length, details.Count(row => row.Phase == DetailPhase.OverlayCallback));
            Assert.Equal(2, records.Count(row => row.Span == FrameTimingSpan.MainDelivery && row.Role == FrameTimingRole.Observation));
            var matched = Assert.Single(records, row => row.Span == FrameTimingSpan.MainDelivery && row.Source == selected && row.Role == FrameTimingRole.Draw);
            var admitted = Assert.Single(records, row => row.Span == FrameTimingSpan.MainReadyAttempt && row.Source == selected);
            var replay = Assert.Single(records, row => row.Span == FrameTimingSpan.CaptureReplayEntry && row.Source == selected);
            Assert.Equal(matched.OperationId, admitted.OperationId);
            Assert.Equal(matched.OperationId, replay.ReplayParentId);
            Assert.Equal(selected, Assert.Single(records, row => row.Span == FrameTimingSpan.MainAmbiguousRepeat).Source);
            Assert.Equal(FrameTimingTarget.Other, Assert.Single(records, row => row.Span == FrameTimingSpan.MainRejected).Target);
            Assert.Equal(FrameTimingSource.KernelPresent, Assert.Single(records, row => row.Span == FrameTimingSpan.MainMiss).Source);
            Assert.All(records, row => Assert.Null(row.NativeStatus));
        });
    }

    [Fact]
    public void InFlightGamePresentCannotBackfillAMissInAFrozenCapture()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            route.BeforeNative += events.Dispatch;
            route.Present();
            Assert.True(events.Admission.IsActive);

            events.Foreign = true;
            var capture = InspectWhileBlocked(stall =>
            {
                route.BeforeNative += stall;
                route.Present();
            });

            Assert.Equal(ReShadeEventAdmission.Failure.Missing, events.Admission.LastStrike);
            Assert.Contains(capture.Recovery.Operations, row => row.Source == FrameTimingSource.KernelPresent);
            Assert.Contains(capture.Summary.Records, row => row.Span == FrameTimingSpan.MainRejected);
            Assert.DoesNotContain(capture.Summary.Records, row => row.Span is FrameTimingSpan.MainMiss or FrameTimingSpan.MainDelivery);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BlockedOverlayRetainsAdmissionAndRendererSourceAtCutoff(bool lateEvent)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            route.BeforeNative += events.Dispatch;
            if (lateEvent)
                route.Present();

            var saved = InspectWhileBlocked(stall =>
            {
                DrawCallback callback = (_, _) => stall();
                target.Backend.BuildUi += () => AddCallback(
                    NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(callback), 1);
                route.Present();
                GC.KeepAlive(callback);
            });

            var source = lateEvent ? FrameTimingSource.ReShadeLatePresent : FrameTimingSource.GameOverlay;
            var delivery = Assert.Single(saved.Summary.Records, row => row.Span == FrameTimingSpan.MainDelivery);
            var attempt = Assert.Single(saved.Summary.Records, row => row.Span == FrameTimingSpan.MainReadyAttempt);
            var operation = Assert.Single(saved.Recovery.Operations, row => row.Span == FrameTimingSpan.CaptureReplayEntry);
            Assert.Equal(source, operation.Source);
            Assert.Equal(delivery.OperationId, operation.ParentOperationId);
            Assert.Equal(delivery.OperationId, attempt.OperationId);
            Assert.Equal(FrameTimingRole.Draw, delivery.Role);
            Assert.Equal(source, Assert.Single(saved.Details!.Records, row => row.Phase == DetailPhase.CustomCallback).Source);
        });
    }

    [Theory]
    [InlineData((int)ReShadeHandlingMode.Default, (int)PresentationRoute.Late)]
    [InlineData((int)ReShadeHandlingMode.ReShadeAddonPresent, (int)PresentationRoute.Present)]
    [InlineData((int)ReShadeHandlingMode.ReShadeAddonReShadeOverlay, (int)PresentationRoute.Overlay)]
    public void ReShadeEventsRequireFullCoverageAndOnlyTheSelectedRuntimeEvent(int setting, int selected)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var choice = (PresentationRoute)selected;
            using var events = new GameReShadeFixture(target, route, (ReShadeHandlingMode)setting, choice);
            var restricted = true;
            var runtimeAvailable = false;
            var position = Vector2.Zero;
            var red = target.Backend.Renderer.CreateTexture2D([255, 0, 0, 255], RawImageSpecification.Rgba32(1, 1), false, false, false);
            try
            {
                target.Backend.BuildUi += () =>
                {
                    var viewport = ImGui.GetMainViewport();
                    var origin = viewport.Pos + position;
                    ImGui.GetForegroundDrawList(viewport).AddImage(red.Handle, origin, origin + new Vector2(16));
                };
                route.BeforeNative += () =>
                {
                    if (route.NativeCalls == 4)
                        Assert.Equal(0u, Sample(4));
                    events.Dispatch(restricted ? [new RECT(0, 0, 16, 16)] : [], runtimeAvailable);
                    if (route.NativeCalls == 4)
                        Assert.Equal(0xff0000ffu, Sample(4));
                };
                route.Present();
                Assert.Equal(RouteReason.InsufficientCoverage, route.Manager.RouteStatus?.Reason);
                restricted = false;
                route.Present();
                Assert.Equal(choice == PresentationRoute.Present ? RouteReason.Ready : RouteReason.NoRuntime, route.Manager.RouteStatus?.Reason);
                runtimeAvailable = true;
                route.Present();
                Assert.Equal(choice, route.Manager.RouteStatus?.Route);
                target.ClearGameTarget(Vector4.Zero);
                route.Present();
                Assert.Equal(1, events.Admission.Deliveries);

                // Event 74 covers the old position only. Neither it nor the later listener may draw.
                position = new(32, 0);
                restricted = true;
                target.ClearGameTarget(Vector4.Zero);
                var before = route.Manager.RunBeforeImGuiRender(() => Sample(36));
                var after = route.Manager.RunAfterImGuiRender(() => Sample(36));
                route.Present();
                Assert.Equal(0u, Sample(4));
                Assert.Equal(0u, Sample(36));
                Assert.False(before.IsCompleted || after.IsCompleted);
                Assert.Equal(RouteReason.InsufficientCoverage, route.Manager.RouteStatus?.Reason);
                Assert.Equal(0, events.Admission.Deliveries);

                restricted = false;
                route.Present();
                Assert.True(before.IsCompletedSuccessfully && after.IsCompletedSuccessfully);
                Assert.Equal(0u, before.GetAwaiter().GetResult());
                Assert.Equal(0xff0000ffu, after.GetAwaiter().GetResult());
                Assert.Equal(choice, route.Manager.RouteStatus?.Route);
                Assert.Equal(0, events.Admission.Strikes);
            }
            finally
            {
                ((IDeferredDisposable)red).RealDispose();
            }

            uint Sample(int x) => ReadRgbaPixel(target.Device, target.Context, target.Texture, x, 4);
        });
    }

    [Fact]
    public void OnlyConfirmedGameBufferReplacementResetsDisabledEvents()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            var admission = events.Admission;
            var notifications = 0;
            var secondaryChanges = new List<(bool Active, int Strikes)>();
            route.Manager.ResizeBuffers += () => notifications++;
            target.Backend.PostCopy += () =>
            {
                // Secondary lifecycle callbacks can arrive on the main queue under the Step writer.
                if (route.NativeCalls is not (1 or 4))
                    return;
                Assert.True(target.Backend.IsSnapshotLockHeld);
                events.Destroy(secondary: true, resize: false);
                events.Initialize(secondary: true, resize: false);
                secondaryChanges.Add((admission.IsActive, admission.Strikes));
            };
            route.BeforeNative += () =>
            {
                if (route.NativeCalls is not (2 or 4))
                    events.Dispatch();
            };

            for (var i = 0; i < 4; i++)
                route.Present();

            Assert.Equal(RouteReason.Disabled, route.Manager.RouteStatus?.Reason);
            CaptureOptionalWork(DetailGroup.Synchronization, route.Present);
            Assert.Equal<(bool, int)>([(true, 0), (false, 2)], secondaryChanges);
            Assert.Equal(RouteReason.Disabled, route.Manager.RouteStatus?.Reason);

            // A color-space reset can produce a complete resize pair on the same target.
            events.Destroy(secondary: false, resize: true);
            events.Initialize(secondary: false, resize: true);
            route.Present();
            Assert.Equal(0, notifications);
            Assert.Equal(2, admission.Strikes);
            Assert.Equal(RouteReason.Disabled, route.Manager.RouteStatus?.Reason);
            var resize = ComMethod<ResizeChain>(target.SwapChain, 13);
            route.NativeResize += () =>
            {
                // The kernel reports recovery in both cases. ReShade can emit the same
                // resize lifecycle pair even on an invalid call with an outstanding reference.
                events.Destroy(secondary: false, resize: true);
                var result = resize(target.SwapChain, 0, 160, 100, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0);
                if (route.ResizeCalls == 1)
                    Assert.Equal(DXGI.DXGI_ERROR_INVALID_CALL, result);
                else
                {
                    Assert.Equal(0, result);
                    target.AcquireTexture();
                }

                events.Initialize(secondary: false, resize: true);
            };

            Assert.Equal(1, route.Resize());
            Assert.Equal(1, notifications);
            route.Present();
            Assert.Equal(2, admission.Strikes);
            Assert.Equal(RouteReason.Disabled, route.Manager.RouteStatus?.Reason);
            target.ReleaseTexture();
            Assert.Equal(1, route.Resize());
            Assert.Equal(2, notifications);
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
            using var events = new GameReShadeFixture(target, route, (ReShadeHandlingMode)setting, choice, order);
            var admission = events.Admission;
            var manager = route.Manager;

            var frame = 0;
            var draws = new List<(int Frame, PresentationRoute Source)>();
            var guarded = true;
            DrawCallback draw = (_, _) =>
            {
                guarded &= ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread &&
                           manager.IsCurrentThreadInPresent && target.Backend.IsSnapshotLockHeld;
                draws.Add((frame, events.Source));
            };
            var callback = Marshal.GetFunctionPointerForDelegate(draw);
            target.Backend.BuildUi += () =>
            {
                events.Source = PresentationRoute.Game;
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
                        events.DispatchUnderContention();
                        events.Dispatch(); // Even after guard release, a second attempt is forbidden.
                    }
                }
                else
                {
                    events.Dispatch();
                    if (frame == 5)
                        events.Dispatch();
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
            if (contended && choice == PresentationRoute.Late)
            {
                CaptureOptionalWork(DetailGroup.Synchronization, route.Present);
                var records = FrameTimingRecorder.Instance.FrozenCapture!.Summary.Records;
                var delivery = Assert.Single(records, row => row.Span == FrameTimingSpan.MainDelivery);
                var contention = Assert.Single(records, row => row.Span == FrameTimingSpan.MainContention);
                var repeat = Assert.Single(records, row => row.Span == FrameTimingSpan.MainAmbiguousRepeat);
                Assert.Equal(delivery.OperationId, contention.OperationId);
                Assert.NotEqual(delivery.OperationId, repeat.OperationId);
                Assert.DoesNotContain(records, row => row.Span is FrameTimingSpan.MainMiss or FrameTimingSpan.MainReadyAttempt);
            }
            else
            {
                route.Present(); // Missing or contended.
            }

            events.Dispatch(); // A late callback cannot recover the expired publication.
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
        });
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public void LateEventCopiesSeeProcessedPixelsAndWaitThroughMissingOrContendedDelivery(bool capture, bool loseDevice, bool contended)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            SetField(target.Backend, "forceGameThreadCallbackCapture", capture);
            var red = target.Backend.Renderer.CreateTexture2D([255, 0, 0, 255], RawImageSpecification.Rgba32(1, 1), false, false, false);
            var calls = 0;
            var copies = 0;
            DrawCallback draw = (_, _) => calls++;
            try
            {
                target.Backend.BuildUi += () =>
                {
                    var viewport = ImGui.GetMainViewport();
                    var list = ImGui.GetForegroundDrawList(viewport);
                    list.AddImage(red.Handle, viewport.Pos, viewport.Pos + new Vector2(16));
                    AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(draw), 1);
                };
                route.BeforeNative += () =>
                {
                    if (route.NativeCalls == 3)
                    {
                        if (contended)
                            events.DispatchUnderContention();
                        return;
                    }

                    // Simulate an effect changing the scene before event 75.
                    if (route.NativeCalls == 2)
                        target.ClearGameTarget(new Vector4(0, 0, 1, 1));
                    events.Dispatch();
                };
                route.Present();
                Assert.True(events.Admission.IsActive);
                var before = route.Manager.RunBeforeImGuiRender(Copy);
                var after = route.Manager.RunAfterImGuiRender(Copy);
                route.Present();
                Assert.True(before.IsCompletedSuccessfully, before.Exception?.ToString());
                Assert.True(after.IsCompletedSuccessfully, after.Exception?.ToString());
                Assert.Equal((0xffff0000u, 0xffff0000u), before.GetAwaiter().GetResult());
                Assert.Equal((0xff0000ffu, 0xffff0000u), after.GetAwaiter().GetResult());
                Assert.Equal(2, calls);
                before = route.Manager.RunBeforeImGuiRender(Copy);
                after = route.Manager.RunAfterImGuiRender(Copy);
                using (ThreadSafety.EnterFramework())
                {
                    using (ThreadSafety.EnterFramework())
                    {
                        route.Present();
                        Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                    }

                    Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                }

                Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                Assert.Equal(contended ? 1 : 0, events.Admission.Deliveries);
                Assert.Equal(contended ? ReShadeEventAdmission.Failure.Contended : ReShadeEventAdmission.Failure.Missing, events.Admission.LastStrike);
                Assert.False(before.IsCompleted || after.IsCompleted);
                Assert.Equal(2, copies);
                Assert.Equal(capture ? 3 : 2, calls);
                if (loseDevice)
                    target.Backend.ReportDeviceFailure(DXGI.DXGI_ERROR_DEVICE_REMOVED);
                else
                    target.ClearGameTarget(new Vector4(0, 1, 0, 1));

                route.Present();
                Assert.Equal(4, copies);
                if (loseDevice)
                {
                    Assert.True(before.IsFaulted && after.IsFaulted);
                    Assert.Contains("lost", before.Exception!.InnerException!.Message);
                    Assert.Contains("lost", after.Exception!.InnerException!.Message);
                    Assert.Equal(2, calls);
                }
                else
                {
                    Assert.True(before.IsCompletedSuccessfully, before.Exception?.ToString());
                    Assert.True(after.IsCompletedSuccessfully, after.Exception?.ToString());
                    Assert.Equal((0xff00ff00u, 0xff00ff00u), before.GetAwaiter().GetResult());
                    Assert.Equal((0xff0000ffu, 0xff00ff00u), after.GetAwaiter().GetResult());
                    Assert.Equal(capture ? 4 : 3, calls);
                }
            }
            finally
            {
                ((IDeferredDisposable)red).RealDispose();
                GC.KeepAlive(draw);
            }

            (uint Overlay, uint Scene) Copy()
            {
                ++copies;
                Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                Assert.True(route.Manager.IsCurrentThreadInPresent);
                Assert.False(target.Backend.IsSnapshotLockHeld);
                if (TextureManager.GetRenderDeviceError(target.Backend) is { } error)
                    throw error;
                var texture = textures.Copy(target.Backend, ImGui.GetMainViewport().ID, keepTransparency: false);
                return (textures.ReadPixel(texture, 4, 4), textures.ReadPixel(texture, 32, 4));
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedEventDrawAbortsOnlyItsPublicationAndReturnsToNativeCode(bool managedError)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            var failed = 0;
            var returned = 0;
            route.BeforeNative += () =>
            {
                if (route.NativeCalls == 2)
                    SetField(target.Backend, "getGameTarget", (Func<(nint, nint, nint)>)FailAcquisition);
                events.Dispatch();
                Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                Assert.False(route.Manager.IsCurrentThreadInPresent);
                Assert.False(target.Backend.IsSnapshotLockHeld);
                if (route.NativeCalls == 2)
                {
                    SetField(target.Backend, "getGameTarget", (Func<(nint, nint, nint)>)target.GetGameTarget);
                    events.Dispatch();
                }

                returned++;
            };
            route.Present();
            Assert.True(events.Admission.IsActive);
            var after = route.Manager.RunAfterImGuiRender(() => route.NativeCalls);
            route.Present();
            Assert.Equal(1, failed);
            Assert.False(after.IsCompleted);
            Assert.False(events.Admission.IsActive);
            Assert.False(target.Backend.IsDeviceLost);
            Assert.Equal(0, events.Admission.Strikes);
            route.Present();
            Assert.True(after.IsCompletedSuccessfully, after.Exception?.ToString());
            Assert.Equal(2, after.GetAwaiter().GetResult());
            Assert.True(events.Admission.IsActive);
            Assert.Equal(3, route.NativeCalls);
            Assert.Equal(3, returned);

            (nint, nint, nint) FailAcquisition()
            {
                ++failed;
                if (managedError)
                    throw new InvalidOperationException("Event draw failure");
                throw new COMException("Transient wrapper failure", DXGI.DXGI_ERROR_DEVICE_RESET);
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EventAssessmentPreservesNativeResultAndReleasesTheOuterCall(bool nativeThrows)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            var original = new InvalidOperationException("Native Present failed");
            var validations = 0;
            route.BeforeNative += () =>
            {
                events.Dispatch();
                if (route.NativeCalls != 2)
                    return;
                SetField(route.Manager, "getGameTarget", (Func<(nint, nint, nint)>)FailValidation);
                if (nativeThrows)
                    throw original;
            };
            route.Present();
            Assert.True(events.Admission.IsActive);
            using (ThreadSafety.EnterFramework())
            using (ThreadSafety.EnterFramework())
            {
                if (nativeThrows)
                    Assert.Same(original, Assert.Throws<InvalidOperationException>(route.Present));
                else
                    route.Present();
                Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            }

            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            Assert.False(events.Admission.CanObserve);
            Assert.Equal(nativeThrows ? 0 : 1, validations);
            Assert.Equal(0, events.Admission.Strikes);
            SetField(route.Manager, "getGameTarget", (Func<(nint, nint, nint)>)target.GetGameTarget);
            route.Present();
            Assert.True(events.Admission.IsActive);
            Assert.Equal(3, route.Manager.CumulativePresentCalls);
            Assert.Equal(3, route.NativeCalls);

            (nint, nint, nint) FailValidation()
            {
                ++validations;
                throw new InvalidOperationException("The target could not be verified after native Present");
            }
        });
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint ReShadeObjectMethod(nint self);

    private sealed class GameReShadeFixture : IDisposable
    {
        // The two chain/runtime pairs share one queue and command list.
        private readonly nint[] objects = GC.AllocateArray<nint>(6, pinned: true);
        private readonly BackendConstructionTests.NativeComObject chainApi = new(3);
        private readonly BackendConstructionTests.NativeComObject runtimeApi = new(9);
        private readonly PresentationRoute choice;
        private readonly ReShadeAddonInterface.ExecuteCommandListDelegate execute;
        private readonly ReShadeAddonInterface.PresentDelegate present;
        private readonly ReShadeAddonInterface.RuntimeDelegate? runtime;
        private readonly ReShadeAddonInterface.RuntimeDelegate destroyRuntime;
        private readonly ReShadeAddonInterface.RuntimeDelegate initRuntime;
        private readonly ReShadeAddonInterface.SwapChainDelegate destroyChain;
        private readonly ReShadeAddonInterface.SwapChainDelegate initChain;

        public GameReShadeFixture(
            GameTargetFixture target, GameRouteFixture route, ReShadeHandlingMode setting = ReShadeHandlingMode.Default,
            PresentationRoute choice = PresentationRoute.Late, SwapChainOrder order = SwapChainOrder.ReShadeAboveNvPresent)
        {
            const nint native = 0x1234; // Opaque inner identity, never a DXGI interface.
            this.Admission = new(setting);
            this.choice = choice;
            SetField(route.Manager, "eventAdmission", this.Admission);
            SetField(route.Manager, "routeChain", target.ActiveChain);
            SetField(route.Manager, "nativeChain", native);
            SetField(route.Manager, "selectedRoute", new ReShadeRoute(order, choice, RouteReason.Ready));
            this.execute = Bind<ReShadeAddonInterface.ExecuteCommandListDelegate>("ExecuteCommandList");
            this.present = Bind<ReShadeAddonInterface.PresentDelegate>("Present");
            this.runtime = choice == PresentationRoute.Present ? null :
                Bind<ReShadeAddonInterface.RuntimeDelegate>(choice == PresentationRoute.Late ? "ReShadePresent" : "ReShadeOverlay");
            this.destroyRuntime = Bind<ReShadeAddonInterface.RuntimeDelegate>("DestroyEffectRuntime");
            this.initRuntime = Bind<ReShadeAddonInterface.RuntimeDelegate>("InitEffectRuntime");
            this.destroyChain = Bind<ReShadeAddonInterface.SwapChainDelegate>("DestroySwapChain");
            this.initChain = Bind<ReShadeAddonInterface.SwapChainDelegate>("InitSwapChain");
            var mainChain = Marshal.UnsafeAddrOfPinnedArrayElement(this.objects, 2);
            var mainRuntime = Marshal.UnsafeAddrOfPinnedArrayElement(this.objects, 3);
            this.chainApi.SetCallback(0, new ReShadeObjectMethod(self => self == mainChain ? native : native + 1));
            this.runtimeApi.SetCallback(0, new ReShadeObjectMethod(self => self == mainRuntime ? native : native + 1));
            this.runtimeApi.SetCallback(8, new ReShadeObjectMethod(_ => Marshal.UnsafeAddrOfPinnedArrayElement(this.objects, 0)));
            this.objects[2] = this.objects[4] = Marshal.ReadIntPtr(this.chainApi.Address);
            this.objects[3] = this.objects[5] = Marshal.ReadIntPtr(this.runtimeApi.Address);

            T Bind<T>(string name) where T : Delegate =>
                typeof(InterfaceManager).GetMethod("ReShadeAddonInterfaceOn" + name, PrivateInstance)!.CreateDelegate<T>(route.Manager);
        }

        public ReShadeEventAdmission Admission { get; }

        public PresentationRoute Source { get; set; }

        public bool Foreign { get; set; }

        public bool RepeatProbe { get; set; }

        public void Destroy(bool secondary, bool resize)
        {
            this.destroyRuntime(ref MemoryMarshal.Cast<nint, ReShadeAddonInterface.EffectRuntime>(this.objects.AsSpan())[secondary ? 5 : 3]);
            this.destroyChain(ref MemoryMarshal.Cast<nint, ReShadeAddonInterface.ApiObject>(this.objects.AsSpan())[secondary ? 4 : 2], resize);
        }

        public void Initialize(bool secondary, bool resize)
        {
            this.initChain(ref MemoryMarshal.Cast<nint, ReShadeAddonInterface.ApiObject>(this.objects.AsSpan())[secondary ? 4 : 2], resize);
            this.initRuntime(ref MemoryMarshal.Cast<nint, ReShadeAddonInterface.EffectRuntime>(this.objects.AsSpan())[secondary ? 5 : 3]);
        }

        public void DispatchUnderContention()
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
                this.Dispatch();
            }
            finally
            {
                release.Set();
                Assert.True(owner.Join(Limit));
            }

            Assert.False(timedOut, "Event callback waited on framework admission.");
        }

        public void Dispatch() => this.Dispatch([], true);

        public void Dispatch(ReadOnlySpan<RECT> dirtyRects, bool runtimeAvailable)
        {
            var api = MemoryMarshal.Cast<nint, ReShadeAddonInterface.ApiObject>(this.objects.AsSpan());
            this.execute(ref api[0], ref api[1]);
            if (this.RepeatProbe)
                this.execute(ref api[0], ref api[1]);
            this.Source = PresentationRoute.Present;
            this.present(ref api[0], ref api[this.Foreign ? 4 : 2], [], [], dirtyRects);
            this.Source = this.choice;
            if (runtimeAvailable)
                this.runtime?.Invoke(ref MemoryMarshal.Cast<nint, ReShadeAddonInterface.EffectRuntime>(this.objects.AsSpan())[this.Foreign ? 5 : 3]);
        }

        public void Dispose()
        {
            this.runtimeApi.Dispose();
            this.chainApi.Dispose();
        }
    }
}
