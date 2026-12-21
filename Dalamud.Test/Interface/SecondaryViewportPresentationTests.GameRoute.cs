using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Interface.ImGuiBackend.Delegates;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Interface.ManagedFontAtlas;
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
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyOuterKernelPresentBuildsAndDrawsBeforeNativeHandoff(bool protection)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(protection: protection);
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            var dispatch = typeof(TextureManager).GetMethods(PrivateInstance)
                .Single(method => method.Name == "RunDuringPresent" && !method.IsGenericMethod)
                .CreateDelegate<Func<Action, CancellationToken, Task>>(textures.Textures);
            var sequence = new List<string>();
            DrawCallback draw = (_, _) => sequence.Add("draw");
            var callback = Marshal.GetFunctionPointerForDelegate(draw);
            var builds = 0;
            Task? work = null;
            target.Backend.BuildUi += () =>
            {
                sequence.Add("build");
                if (++builds == 1)
                {
                    work = dispatch(() => sequence.Add("texture"), default);
                    sequence.Add(work.IsCompleted ? "inline" : "queued");
                    route.Present();
                    route.PresentForeign();
                }

                AddCallback(NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), callback, builds);
            };
            route.BeforeNative += () =>
            {
                sequence.Add("native");
                if (route.NativeCalls == 4)
                    route.Present();
            };
            var before = route.Manager.RunBeforeImGuiRender(() => sequence.Add("before"));
            var after = route.Manager.RunAfterImGuiRender(() => sequence.Add("after"));

            using (ThreadSafety.EnterFramework())
            using (ThreadSafety.EnterFramework())
            {
                route.PresentForeign();
                Assert.False(before.IsCompleted || after.IsCompleted);
                Assert.Equal(0, route.Manager.CumulativePresentCalls);
                route.Present();
                Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            }

            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            Assert.NotNull(work);
            work.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.True(before.IsCompletedSuccessfully && after.IsCompletedSuccessfully);
            Assert.Equal<string>(["native", "build", "queued", "native", "native", "before", "texture", "draw", "after", "native", "native"], sequence);
            Assert.Equal(1, route.Manager.CumulativePresentCalls);
            Assert.Equal(5, route.NativeCalls);
            Assert.Equal(0, (int)typeof(Dx11Renderer).GetField("callbackLayerCount", PrivateInstance)!.GetValue(target.Backend.Renderer)!);
            GC.KeepAlive(draw);
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void GameViewportCopiesBracketOnlyTheCurrentDraw(bool keepTransparency, bool resizeAfterCopy)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var pipeline = target.BindPipelineState(1, 2);
            var red = target.Backend.Renderer.CreateTexture2D([255, 0, 0, 255], RawImageSpecification.Rgba32(1, 1), false, false, false);
            var background = new Vector4(0, 0, 1, 0.25f);
            var notifications = 0;
            var nativePixels = new List<uint>();
            try
            {
                target.ClearGameTarget(background);
                target.Backend.BuildUi += () =>
                {
                    var viewport = ImGui.GetMainViewport();
                    ImGui.GetForegroundDrawList(viewport).AddImage(red.Handle, viewport.Pos, viewport.Pos + new Vector2(16));
                };
                route.Manager.ResizeBuffers += () => notifications++;
                route.NativeResize += () =>
                {
                    Assert.True(target.Backend.IsResizeInProgress);
                    Assert.Equal(1, notifications);
                    var resize = ComMethod<ResizeChain>(target.SwapChain, 13);
                    var result = resize(target.SwapChain, 0, 160, 100, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0);
                    target.AcquireTexture();
                    Assert.Equal(0, result);
                    target.ClearGameTarget(background);
                };
                route.BeforeNative += () =>
                {
                    pipeline.AssertRestored();
                    Assert.NotEqual(nint.Zero, target.Texture);
                    nativePixels.Add(target.ReadGamePixel());
                    // This hidden HWND verifies the pixels handed to DXGI. Final display requires a live game.
                    var status = ComMethod<PresentChain>(target.SwapChain, 8)(target.SwapChain, 0, 0);
                    Assert.True(status is 0 or DXGI.DXGI_STATUS_OCCLUDED, $"Present returned 0x{status:X8}");
                };
                var before = route.Manager.RunBeforeImGuiRender(() =>
                {
                    var pixel = CopyPixel();
                    if (resizeAfterCopy)
                    {
                        // The game releases its reference before entering the replacement routine.
                        target.ReleaseTexture();
                        Assert.Equal(1, route.Resize());
                    }

                    return pixel;
                });
                var after = route.Manager.RunAfterImGuiRender(CopyPixel);
                route.Present();
                Assert.True(before.IsCompletedSuccessfully, before.Exception?.ToString());
                Assert.Equal(keepTransparency ? 0x40ff0000u : 0xffff0000u, before.GetAwaiter().GetResult());
                if (resizeAfterCopy)
                {
                    Assert.False(after.IsCompleted);
                    Assert.Equal(0x40ff0000u, Assert.Single(nativePixels));
                    Assert.Equal(1, route.ResizeCalls);
                    route.Present();
                }

                Assert.True(after.IsCompletedSuccessfully, after.Exception?.ToString());
                Assert.Equal(0xff0000ffu, after.GetAwaiter().GetResult());
                Assert.Equal(0xff0000ffu, nativePixels[^1]);
                Assert.Equal(resizeAfterCopy ? 1 : 0, notifications);
                Assert.Equal(resizeAfterCopy ? 2 : 1, route.NativeCalls);
            }
            finally
            {
                ((IDeferredDisposable)red).RealDispose();
            }

            uint CopyPixel()
            {
                Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                Assert.True(route.Manager.IsCurrentThreadInPresent);
                Assert.False(target.Backend.IsSnapshotLockHeld);
                pipeline.AssertRestored();
                var copy = textures.Copy(target.Backend, ImGui.GetMainViewport().ID, keepTransparency);
                pipeline.AssertRestored();
                var pixel = textures.ReadPixel(copy, 4, 4);
                pipeline.AssertRestored();
                return pixel;
            }
        });
    }

    [Fact]
    public void DirectGameFrameCanBeSavedAndReopenedWithoutADisplayCallback()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var recorder = FrameTimingRecorder.Instance;
            var alreadyEnabled = recorder.IsEnabled;
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".frametime");
            var draws = 0;
            DrawCallback draw = (_, _) => draws++;
            target.Backend.BuildUi += () => AddCallback(
                NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(draw), 1);
            Assert.True(recorder.SetEnabled(true));
            try
            {
                var options = new FrameTimingCaptureOptions(
                    TimeSpan.Zero, null, new(60, route.Manager.FrameTimingOverlaySource, false, false, "test", null, null), new("", "", false))
                {
                    Details = DetailGroup.Renderer | DetailGroup.Queue | DetailGroup.Synchronization,
                };
                Assert.True(recorder.TryStartCapture(options, out var error), error);
                var before = route.Manager.RunBeforeImGuiRender(() => draws);
                var after = route.Manager.RunAfterImGuiRender(() => draws);
                route.Present();
                Assert.True(recorder.StopCapture());
                Assert.True(SpinWait.SpinUntil(() => recorder.CaptureStatus is null, Limit));
                Assert.True(before.IsCompletedSuccessfully && after.IsCompletedSuccessfully);
                Assert.Equal(0, before.GetAwaiter().GetResult());
                Assert.Equal(1, after.GetAwaiter().GetResult());

                var capture = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
                FrameTimingCaptureFile.Write(path, capture);
                var saved = FrameTimingCaptureFile.Read(path, cancellationToken).Capture;
                var records = saved.Summary.Records;
                var publication = Assert.Single(records, entry => entry.Kind == FrameTimingRecordKind.Publication);
                var replay = Assert.Single(records, entry => entry.Span == FrameTimingSpan.MainReplay);
                var native = Assert.Single(records, entry => entry.Span == FrameTimingSpan.KernelNativePresent);
                var entry = Assert.Single(records, row => row is { Span: FrameTimingSpan.OverlayCallback, Kind: FrameTimingRecordKind.Cadence });
                var delivery = Assert.Single(records, row => row.Span == FrameTimingSpan.MainDelivery);
                var admitted = Assert.Single(records, row => row.Span == FrameTimingSpan.MainReadyAttempt);
                var renderer = Assert.Single(records, row => row.Span == FrameTimingSpan.CaptureReplayEntry);
                Assert.Equal(FrameTimingSource.GameOverlay, entry.Source);
                Assert.Equal(FrameTimingRole.Draw, entry.Role);
                Assert.Equal(entry.OperationId, delivery.OperationId);
                Assert.Equal(entry.OperationId, admitted.OperationId);
                Assert.Equal(entry.OperationId, replay.OperationId);
                Assert.Equal(entry.OperationId, renderer.ReplayParentId);
                Assert.Equal(entry.Source, renderer.Source);
                Assert.Equal(entry.Source, replay.Source);
                Assert.Equal(FrameTimingSource.KernelPresent, native.Source);
                Assert.Null(native.NativeStatus);
                Assert.Equal(FrameTimingSource.KernelPresent, publication.Source);
                Assert.NotNull(publication.SnapshotId);
                Assert.Equal(publication.SnapshotId, replay.SnapshotId);
                Assert.True(publication.EndTick <= replay.StartTick && replay.EndTick <= native.StartTick);
                var command = Assert.Single(saved.Details!.Records, row => row.Phase == DetailPhase.CustomCallback);
                Assert.Equal(DetailPass.Direct, command.Pass);
                Assert.Equal(FrameTimingSource.GameOverlay, command.Source);
                Assert.Equal(FrameTimingRole.Draw, command.Role);
            }
            finally
            {
                if (!alreadyEnabled || recorder.CaptureStatus is not null)
                    recorder.SetEnabled(false);
                File.Delete(path);
                GC.KeepAlive(draw);
            }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UnverifiedPresent1LeavesBothCopiesAndMovingOverlayForTheNextFullFrame(bool partial, bool scroll) =>
        CheckPresentationRegion(partial, scroll, activeEvent: null);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void ReShadeDeliveryCannotAuthorizeAnUnverifiedPresent1(bool partial, bool scroll, bool activeEvent) =>
        CheckPresentationRegion(partial, scroll, activeEvent);

    private static void CheckPresentationRegion(bool partial, bool scroll, bool? activeEvent)
    {
        RunOnOwner(() =>
        {
            using var desktop = DesktopPresentation.TryBegin();
            using var target = new GameTargetFixture(flipSequential: true);
            using var route = new GameRouteFixture(target);
            using var events = activeEvent.HasValue ? new GameReShadeFixture(target, route) : null;
            desktop?.Show(target.Window);
            const uint blue = 0xffff0000u;
            const uint red = 0xff0000ffu;
            var background = new Vector4(0, 0, 1, 1);
            var image = target.Backend.Renderer.CreateTexture2D([255, 0, 0, 255], RawImageSpecification.Rgba32(1, 1), false, false, false);
            var position = Vector2.Zero;
            var ordinaryPresent = true;
            var builds = 0;
            var native = new List<(uint Previous, uint Current)>();
            try
            {
                SetField(route.Manager, "hasFullFramePresent", (Func<bool>)(() => ordinaryPresent));
                target.Backend.BuildUi += () =>
                {
                    builds++;
                    var viewport = ImGui.GetMainViewport();
                    var origin = viewport.Pos + position;
                    ImGui.GetForegroundDrawList(viewport).AddImage(image.Handle, origin, origin + new Vector2(16));
                };
                route.BeforeNative += () =>
                {
                    // Keep the observing route unqualified until the skipped call. Even a complete
                    // event sequence inside that call cannot authorize a draw or qualify the next frame.
                    events?.Dispatch([], runtimeAvailable: activeEvent == true || route.NativeCalls >= 3);
                    // Only the continuation knows whether the native call includes a scroll.
                    native.Add(Sample());
                    var status = ordinaryPresent
                                     ? ComMethod<PresentChain>(target.SwapChain, 8)(target.SwapChain, 0, 0)
                                     : PresentRegion(target.SwapChain, partial, scroll);
                    Assert.True(status == 0 || (desktop == null && status == DXGI.DXGI_STATUS_OCCLUDED), $"Presentation returned 0x{status:X8}");
                };

                // Prime both flip buffers with the old overlay position.
                for (var i = 0; i < 2; i++)
                {
                    target.ClearGameTarget(background);
                    route.Present();
                    Assert.Equal((red, blue), native[i]);
                    desktop?.CheckPositions(previous: true, current: false);
                }

                position = new(32, 0);
                Assert.Equal(activeEvent, events?.Admission.IsActive);
                ordinaryPresent = false;
                var before = route.Manager.RunBeforeImGuiRender(Sample);
                var after = route.Manager.RunAfterImGuiRender(Sample);
                if (partial)
                {
                    // Repaint exactly the previous overlay bounds. Its new location is outside this update.
                    var box = new D3D11_BOX { right = 16, bottom = 16, back = 1 };
                    ComMethod<UpdateRegion>(target.Context, 48)(target.Context, target.Texture, 0, box, Enumerable.Repeat(blue, 16 * 16).ToArray(), 64, 0);
                }
                else
                {
                    target.ClearGameTarget(background);
                }

                Assert.Equal((blue, blue), Sample());
                route.Present();
                Assert.Equal((blue, blue), native[2]);
                desktop?.CheckPositions(previous: false, current: false);
                Assert.Equal(2, builds);
                Assert.False(before.IsCompleted || after.IsCompleted);
                Assert.Equal(activeEvent, events?.Admission.IsActive);
                Assert.Equal(0, events?.Admission.Strikes ?? 0);

                ordinaryPresent = true;
                target.ClearGameTarget(background);
                route.Present();
                Assert.True(before.IsCompletedSuccessfully && after.IsCompletedSuccessfully);
                Assert.Equal((blue, blue), before.GetAwaiter().GetResult());
                Assert.Equal((blue, red), after.GetAwaiter().GetResult());
                Assert.Equal((blue, red), native[3]);
                desktop?.CheckPositions(previous: false, current: true);
                Assert.Equal(3, builds);
                Assert.Equal(4, route.NativeCalls);
                if (events != null)
                {
                    Assert.True(events.Admission.IsActive);
                    Assert.Equal(1, events.Admission.Deliveries);
                    Assert.Equal(0, events.Admission.Strikes);
                }
            }
            finally
            {
                ((IDeferredDisposable)image).RealDispose();
            }

            (uint Previous, uint Current) Sample() =>
                (ReadRgbaPixel(target.Device, target.Context, target.Texture, 4, 4),
                 ReadRgbaPixel(target.Device, target.Context, target.Texture, 36, 4));
        });
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UpdateRegion(nint context, nint texture, uint index, in D3D11_BOX box, [In] uint[] pixels, uint pitch, uint depthPitch);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Present1Chain(nint chain, uint interval, uint flags, in Present1Parameters parameters);

    private static int PresentRegion(nint chain, bool partial, bool scroll)
    {
        var iid = typeof(IDXGISwapChain1).GUID;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(chain, in iid, out var chain1));
        try
        {
            // Native RECTs for the update and scroll destination, followed by the scroll offset POINT.
            // With scrolling, an empty dirty list can preserve pixels outside the scroll. Explicitly
            // include every repainted pixel, including the old overlay bounds on a full repaint.
            var regions = GCHandle.Alloc(
                new int[] { 0, 0, partial ? 16 : 160, partial ? 16 : 100, 64, 0, 80, 16, 16, 0 }, GCHandleType.Pinned);
            try
            {
                var start = regions.AddrOfPinnedObject();
                var parameters = new Present1Parameters
                {
                    DirtyRectsCount = partial || scroll ? 1u : 0u,
                    DirtyRects = partial || scroll ? start : 0,
                    ScrollRect = scroll ? start + (4 * sizeof(int)) : 0,
                    ScrollOffset = scroll ? start + (8 * sizeof(int)) : 0,
                };
                return ComMethod<Present1Chain>(chain1, 22)(chain1, 0, 0, parameters);
            }
            finally
            {
                regions.Free();
            }
        }
        finally
        {
            Marshal.Release(chain1);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Present1Parameters
    {
        public uint DirtyRectsCount;
        public nint DirtyRects;
        public nint ScrollRect;
        public nint ScrollOffset;
    }

    [Fact]
    public void GameViewportPolicyQueriesOnlyTheCurrentChainWhenNeeded()
    {
        RunOnOwner(() =>
        {
            using var windowed = new BackendConstructionTests.NativeComObject(18);
            using var fullscreen = new BackendConstructionTests.NativeComObject(18);
            using var target = new GameTargetFixture(createBackend: false);
            var queries = new List<nint>();
            var status = 0;
            target.UseViewportChain(windowed, GetFullscreenState);
            target.CreateBackend(protection: false);
            using var route = new GameRouteFixture(target);
            var otherFlags = ImGui.GetIO().ConfigFlags & ~ImGuiConfigFlags.ViewportsEnable;

            // The first policy check precedes Win32's initial monitor update.
            route.Configuration.IsDisableViewport = false;
            CheckFrame(0, true, windowed.Address);
            route.Configuration.IsDisableViewport = true;
            CheckFrame(2, false);

            route.Configuration.IsDisableViewport = false;
            CheckFrame(1, false);
            CheckFrame(2, true, windowed.Address);
            CheckFrame(1, false);
            CheckFrame(2, true, windowed.Address);

            status = E.E_FAIL;
            CheckFrame(2, false, windowed.Address);
            status = 0;
            CheckFrame(2, true, windowed.Address);

            target.UseViewportChain(fullscreen, GetFullscreenState);
            CheckFrame(2, false, fullscreen.Address);
            Assert.Equal(1, windowed.ReferenceCount);

            int GetFullscreenState(nint chain, out int value, nint output)
            {
                queries.Add(chain);
                value = chain == fullscreen.Address ? 1 : 0;
                return status;
            }

            void CheckFrame(int monitorCount, bool enabled, params nint[] expectedQueries)
            {
                ref var monitors = ref ImGui.GetPlatformIO().Monitors;
                monitors.Resize(monitorCount);
                var size = new Vector2(1920, 1080);
                for (var i = 0; i < monitorCount; i++)
                {
                    var pos = new Vector2(i * size.X, 0);
                    monitors[i] = new ImGuiPlatformMonitor(pos, size, pos, size, 1f);
                }

                queries.Clear();
                var previous = route.Manager.CumulativePresentCalls;
                route.Present();
                Assert.Equal(previous + 1, route.Manager.CumulativePresentCalls);
                Assert.Equal(expectedQueries, queries);
                Assert.Equal(enabled ? otherFlags | ImGuiConfigFlags.ViewportsEnable : otherFlags, ImGui.GetIO().ConfigFlags);
            }
        });
    }

    [Fact]
    public void GamePresentDrainsGuardedWorkWhileWaitingForFontsAndAfterConfirmedLoss()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var builds = 0;
            target.Backend.BuildUi += () => builds++;
            var atlas = DispatchProxy.Create<IFontAtlas, GameAtlas>();
            SetField(route.Manager, "dalamudAtlas", atlas);
            CheckQueues();
            Assert.Equal(0, builds);

            ((GameAtlas)atlas).Ready = true;
            route.Present();
            Assert.Equal(1, builds);
            Assert.False(ImGui.GetIO().ConfigFlags.HasFlag(ImGuiConfigFlags.ViewportsEnable));

            target.Backend.ReportDeviceFailure(DXGI.DXGI_ERROR_DEVICE_REMOVED);
            // The kernel still owns its chain. The back buffer may have disappeared with the device.
            target.ActiveTexture = 0;
            SetField(route.Manager, "getGameTarget", (Func<(nint, nint, nint)>)(() => default));
            route.PresentForeign();
            Assert.Equal(1, builds);
            CheckQueues();
            Assert.Equal(1, builds);
            Assert.Equal(4, route.NativeCalls);

            void CheckQueues()
            {
                var before = route.Manager.RunBeforeImGuiRender(CheckGuards);
                var after = route.Manager.RunAfterImGuiRender(CheckGuards);
                route.Present();
                Assert.True(before.IsCompletedSuccessfully, before.Exception?.ToString());
                Assert.True(after.IsCompletedSuccessfully, after.Exception?.ToString());
            }

            void CheckGuards()
            {
                Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                Assert.True(route.Manager.IsCurrentThreadInPresent);
                Assert.False(target.Backend.IsSnapshotLockHeld);
                if (target.Backend.IsDeviceLost)
                    AssertViewportCaptureStops(route.Manager);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachOptionalPhaseFreezesBeforePublicActionsEvenWhileWaitingForFonts(bool ready)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var atlas = DispatchProxy.Create<IFontAtlas, GameAtlas>();
            ((GameAtlas)atlas).Ready = ready;
            SetField(route.Manager, "dalamudAtlas", atlas);
            var sequence = new List<string>();
            DrawCallback draw = (_, _) => sequence.Add("draw");
            target.Backend.BuildUi += () => AddCallback(
                NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(draw), 1);
            const OptionalRenderQueue.Phase before = OptionalRenderQueue.Phase.Before;
            const OptionalRenderQueue.Phase after = OptionalRenderQueue.Phase.After;
            var initial = Record(before, "before");
            var early = route.Manager.RunBeforeImGuiRender(() =>
            {
                sequence.Add("public 1");
                _ = route.Manager.RunBeforeImGuiRender(() => sequence.Add("public 3"));
                _ = Record(after, "after");
                return Record(before, "next before");
            });
            _ = route.Manager.RunBeforeImGuiRender(() => sequence.Add("public 2"));
            var late = route.Manager.RunAfterImGuiRender(() =>
            {
                sequence.Add("public after");
                return Record(after, "next after");
            });
            route.Present();
            Assert.True(initial.IsCompletedSuccessfully, initial.Exception?.ToString());
            Assert.True(early.IsCompletedSuccessfully, early.Exception?.ToString());
            Assert.True(late.IsCompletedSuccessfully, late.Exception?.ToString());
            var nextBefore = early.GetAwaiter().GetResult();
            var nextAfter = late.GetAwaiter().GetResult();
            Assert.False(nextBefore.IsCompleted || nextAfter.IsCompleted);
            Assert.Equal<string>(
                ready ? ["public 1", "public 2", "public 3", "before", "draw", "public after", "after"]
                      : ["public 1", "public 2", "public 3", "before", "public after", "after"], sequence);

            sequence.Clear();
            route.Present();
            Assert.True(nextBefore.IsCompletedSuccessfully && nextAfter.IsCompletedSuccessfully);
            Assert.Equal<string>(ready ? ["next before", "draw", "next after"] : ["next before", "next after"], sequence);
            GC.KeepAlive(draw);

            Task<int> Record(OptionalRenderQueue.Phase phase, string name) => EnqueueOptional(route.Manager, phase, () =>
            {
                Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                Assert.True(route.Manager.IsCurrentThreadInPresent);
                Assert.False(target.Backend.IsSnapshotLockHeld);
                sequence.Add(name);
                return true;
            });
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResizeInsideOptionalWorkLeavesTheNextJobForAFreshPublication(bool after)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var phase = after ? OptionalRenderQueue.Phase.After : OptionalRenderQueue.Phase.Before;
            var resize = EnqueueOptional(route.Manager, phase, () => route.Resize() == 1);
            var next = EnqueueOptional(route.Manager, phase, () => true);
            route.Present();
            Assert.True(resize.IsCompletedSuccessfully, resize.Exception?.ToString());
            Assert.False(next.IsCompleted);
            route.Present();
            Assert.True(next.IsCompletedSuccessfully, next.Exception?.ToString());
            Assert.Equal(1, route.ResizeCalls);
        });
    }

    [Fact]
    public void MissedAndRepeatedEventsCannotDrainOptionalWork()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            route.BeforeNative += events.Dispatch;
            route.Present();
            Assert.True(events.Admission.IsActive);

            var attempts = 0;
            var task = EnqueueOptional(route.Manager, OptionalRenderQueue.Phase.Before, () => ++attempts == 3);
            route.BeforeNative -= events.Dispatch;
            route.Present();
            Assert.Equal(ReShadeEventAdmission.Failure.Missing, events.Admission.LastStrike);
            Assert.Equal(0, attempts);
            route.BeforeNative += events.Dispatch;
            route.Present();
            Assert.True(events.Admission.IsActive);
            Assert.Equal(1, attempts);
            route.BeforeNative += events.Dispatch;
            route.Present();
            Assert.Equal(ReShadeEventAdmission.Failure.AmbiguousRepeat, events.Admission.LastStrike);
            Assert.Equal(2, attempts);
            Assert.False(task.IsCompleted);
            route.BeforeNative -= events.Dispatch;
            route.Present();
            Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResizeInsideEitherGameQueueKeepsRemainingWorkForFreshPublication(bool after)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var builds = 0;
            var copies = 0;
            target.Backend.BuildUi += () => builds++;
            var first = after
                            ? route.Manager.RunAfterImGuiRender(route.Resize)
                            : route.Manager.RunBeforeImGuiRender(route.Resize);
            var copy = after
                           ? route.Manager.RunAfterImGuiRender(Read)
                           : route.Manager.RunBeforeImGuiRender(Read);
            route.Present();
            Assert.True(first.IsCompletedSuccessfully, first.Exception?.ToString());
            Assert.False(copy.IsCompleted);
            route.Present();
            Assert.True(copy.IsCompletedSuccessfully, copy.Exception?.ToString());
            Assert.Equal(2, copy.GetAwaiter().GetResult());
            Assert.Equal(1, copies);
            Assert.Equal(1, route.ResizeCalls);
            Assert.Equal(2, route.NativeCalls);

            int Read()
            {
                Assert.True(target.Backend.TryReadViewportBackBuffer(ImGui.GetMainViewport().ID, _ => copies++));
                return builds;
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GamePresentForwardsAfterStepOrRenderFailureAndDrawsOnlyTheNextPublication(bool failStep)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var pipeline = target.BindPipelineState(1, 2);
            var draws = new List<int>();
            var builds = 0;
            var failures = 0;
            var dataOffset = (int)Marshal.OffsetOf<ImDrawCmd>("UserCallbackData");
            DrawCallback draw = (_, command) => draws.Add((int)Marshal.ReadIntPtr(command, dataOffset));
            target.Backend.BuildUi += () => AddCallback(
                NativeAddress(ImGui.GetBackgroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(draw), ++builds);
            route.BeforeNative += () => pipeline.AssertRestored();
            route.Present();
            Assert.Equal(1, Assert.Single(draws));
            if (failStep)
                target.Backend.NewRenderFrame += Fail;
            else
                SetField(target.Backend, "getGameTarget", (Func<(nint, nint, nint)>)ReadTarget);

            route.Present();
            Assert.Equal(2, route.NativeCalls);
            Assert.Equal(1, failures);
            Assert.Equal(1, Assert.Single(draws));
            target.Backend.NewRenderFrame -= Fail;
            SetField(target.Backend, "getGameTarget", (Func<(nint, nint, nint)>)target.GetGameTarget);
            route.Present();
            Assert.Equal<int>([1, failStep ? 2 : 3], draws);
            Assert.Equal(3, route.NativeCalls);
            GC.KeepAlive(draw);

            void Fail()
            {
                failures++;
                throw new InvalidOperationException("Transient frame failure");
            }

            (nint, nint, nint) ReadTarget()
            {
                if (target.Backend.IsSnapshotLockHeld)
                    Fail();
                return target.GetGameTarget();
            }
        });
    }

    [Fact]
    public void SharedTextureLookupsSurviveResizeAndReuseTheReleaseActionAfterRevival()
    {
        RunOnOwner(() =>
        {
            var token = TestContext.Current.CancellationToken;
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var scene = new SceneService<InterfaceManager>(route.Manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            using var textures = UseTextureLoader(loader);
            var shared = new LoadedSharedTexture();
            Action? release = null;
            for (var generation = 1; generation <= 2; generation++)
            {
                var rented = shared.PublicUseInstance.RentAsync(token).WaitAsync(Limit, token).GetAwaiter().GetResult();
                var loaded = Assert.IsType<LoadedTextureWrap>(shared.UnderlyingWrap!.GetAwaiter().GetResult());
                var view = shared.PublicUseInstance.GetWrapOrDefault();
                Assert.NotNull(view);
                Assert.Equal(generation, view.Width);
                Assert.Same(view, shared.PublicUseInstance.GetWrapOrDefault());
                var batch = route.PendingRetirements.ToArray();
                Assert.Equal(2, batch.Length);
                release ??= batch[0].Callback;
                Assert.All(batch, entry => Assert.Same(release, entry.Callback));
                route.Present();

                Assert.Same(view, shared.PublicUseInstance.GetWrapOrDefault());
                Assert.Same(release, Assert.Single(route.PendingRetirements).Callback);
                Assert.Equal(5, shared.RefCountForDebug);
                using (target.Backend.BeginResize())
                {
                    rented.Dispose();
                    Assert.Equal(3, shared.ReleaseSelfReference(true));
                    route.Present();
                }

                // The skipped Step must leave both batches alive until their snapshots are replaced.
                Assert.Equal(3, shared.RefCountForDebug);
                route.Present();
                Assert.Equal(1, shared.RefCountForDebug);
                Assert.False(loaded.Released.Task.IsCompleted);
                route.Present();
                Assert.Equal(0, shared.RefCountForDebug);
                Assert.Equal(generation * 3, shared.Retirements);
                Assert.Null(shared.UnderlyingWrap);
                loaded.Released.Task.WaitAsync(Limit, token).GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void GamePresentPreservesBothRetirementBatchesThroughResizeAndAdvancesOncePerPublication()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var retired = new List<int>();
            var draws = 0;
            DrawCallback draw = (_, _) => draws++;
            var interrupt = false;
            target.Backend.BuildUi += () =>
            {
                AddCallback(NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(draw), 1);
                if (interrupt)
                    route.Resize();
            };

            route.Manager.DeferUntilFrameRetired(() => retired.Add(1));
            route.Present();
            Assert.Equal(1, draws);
            route.Manager.DeferUntilFrameRetired(() => retired.Add(2));
            using (target.Backend.BeginResize())
                route.Present();
            interrupt = true;
            route.Present();
            interrupt = false;
            Assert.Equal(1, route.ResizeCalls);
            Assert.Equal(1, draws);
            Assert.Empty(retired);

            // This Step succeeds. Only the main draw is invalidated by the pre-render resize.
            var resize = route.Manager.RunBeforeImGuiRender(() => route.Resize());
            route.Present();
            Assert.True(resize.IsCompletedSuccessfully, resize.Exception?.ToString());
            Assert.Equal(2, route.ResizeCalls);
            Assert.Equal(1, draws);
            Assert.Equal(1, Assert.Single(retired));
            route.Present();
            route.Present();
            Assert.Equal<int>([1, 2], retired);
            Assert.Equal(3, draws);
            Assert.Equal(6, route.NativeCalls);
            GC.KeepAlive(draw);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GameResizeReentryUnderSnapshotExclusionForwardsAndRequiresFreshStep(bool writer)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            var draws = 0;
            DrawCallback draw = (_, _) => draws++;
            target.Backend.BuildUi += () => AddCallback(
                NativeAddress(ImGui.GetBackgroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(draw), 1);
            var entered = false;
            byte result = 0;
            void Reenter()
            {
                entered = target.Backend.IsSnapshotLockHeld;
                result = route.Resize();
            }

            target.ClearGameTarget(Vector4.Zero);
            var references = CountReferences(target.Texture);
            Task? read = null;
            if (writer)
                target.Backend.PostCopy += Reenter;
            else
                read = route.Manager.RunBeforeImGuiRender(() =>
                {
                    Assert.True(target.Backend.TryReadViewportBackBuffer(ImGui.GetMainViewport().ID, ptr =>
                    {
                        Assert.Equal(target.Texture, ptr);
                        var active = CountReferences(ptr);
                        Assert.True(active > references);
                        Reenter();
                        Assert.Equal(active, CountReferences(ptr));
                    }));
                });

            route.Present();
            target.Backend.PostCopy -= Reenter;
            if (read is not null)
                Assert.True(read.IsCompletedSuccessfully, read.Exception?.ToString());
            Assert.Equal(references, CountReferences(target.Texture));
            Assert.True(entered);
            Assert.Equal(1, result);
            Assert.Equal(1, route.ResizeCalls);
            Assert.Equal(0, draws);
            route.Present();
            Assert.Equal(1, draws);
            Assert.Equal(2, route.NativeCalls);
            Assert.False(target.Backend.IsResizeInProgress);
            GC.KeepAlive(draw);

            static int CountReferences(nint pointer)
            {
                Marshal.AddRef(pointer);
                return Marshal.Release(pointer);
            }
        });
    }

    private static Task<int> EnqueueOptional(
        InterfaceManager manager, OptionalRenderQueue.Phase phase, Func<bool> execute, Action? release = null)
    {
        Assert.True(manager.OptionalRenderQueue.TryEnqueue<int>(phase, new(1, 1), () => new OptionalJob(execute, release), out var task));
        return task;
    }

    private sealed class OptionalJob(Func<bool> execute, Action? release = null) : OptionalRenderQueue.IJob<int>
    {
        public bool TryExecute(out int result)
        {
            result = 1;
            return execute();
        }

        public void Dispose() => release?.Invoke();
    }

    public class GameAtlas : DispatchProxy
    {
        public bool Ready { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_HasBuiltAtlas" => this.Ready,
            "get_BuildTask" => Task.CompletedTask,
            _ => throw new NotSupportedException(targetMethod?.Name),
        };
    }

    /// <summary>Invokes both real game detours with a WARP backend and controlled native continuations.</summary>
    private sealed class GameRouteFixture : IDisposable
    {
        private readonly InterfaceShutdownTests.ShutdownFixture hooks = new();
        private readonly GameTargetFixture target;
        private readonly Action<nint> present;
        private readonly Func<nint, byte> resize;

        public GameRouteFixture(GameTargetFixture target)
        {
            this.target = target;
            SetField(this.Manager, "dalamudConfiguration", this.Configuration);
            SetField(this.Manager, "dalamudAtlas", DispatchProxy.Create<IFontAtlas, PresentationTestFixture.ReadyAtlasProxy>());
            SetField(this.Manager, "backend", target.Backend);
            SetField(this.Manager, "getGameTarget", (Func<(nint, nint, nint)>)target.GetGameTarget);
            SetField(this.Manager, "getResizingChain", (Func<nint>)(() => target.Kernel));
            SetField(this.Manager, "hasFullFramePresent", (Func<bool>)(() => true));
            SetField(this.Manager, "runBeforeImGuiRender", new ConcurrentQueue<Action>());
            SetField(this.Manager, "runAfterImGuiRender", new ConcurrentQueue<Action>());
            SetField(this.Manager, "pendingRetireQueue", this.PendingRetirements);
            SetField(this.Manager, "frameRetireActions", new List<InterfaceManager.Retirement>());
            target.Backend.NewRenderFrame += this.hooks.BindDetour<ImGuiNewRenderFrameDelegate>("UpdateGameViewportFlags");
            target.Backend.PostCopy += this.hooks.BindDetour<Action>("PostImGuiCopy");
            target.Backend.RenderingTerminated += this.hooks.BindDetour<Action>("OnRenderingTerminated");
            target.Backend.RendererDeviceLost += this.hooks.BindDetour<Action<int>>("OnRendererDeviceLost");
            target.Backend.TargetIncompatible += this.hooks.BindDetour<Action>("OnTargetIncompatible");
            target.Backend.FrameInterrupted += this.hooks.BindDetour<Action>("OnFrameInterrupted");
            this.hooks.InstallHook(
                "kernelDeviceSwapchainPresentHook", "kernelDeviceSwapchainPresentFallback",
                this.NativePresent, () => Assert.Fail("Unexpected kernel Present fallback."));
            this.hooks.InstallHook(
                "kernelSwapChainResizeHook", "kernelSwapChainResizeFallback",
                () =>
                {
                    this.ResizeCalls++;
                    this.NativeResize?.Invoke();
                }, () => Assert.Fail("Unexpected kernel resize fallback."), 1);
            this.present = this.hooks.BindDetour<Action<nint>>("KernelDeviceSwapChainPresentDetour");
            this.resize = this.hooks.BindDetour<Func<nint, byte>>("KernelSwapChainResizeDetour");
        }

        public event Action? BeforeNative;

        public event Action? NativeResize;

        public InterfaceManager Manager => this.hooks.Manager;

        public ConcurrentQueue<InterfaceManager.Retirement> PendingRetirements { get; } = new();

        public DalamudConfiguration Configuration { get; } = new() { IsDisableViewport = true };

        public int NativeCalls { get; private set; }

        public int ResizeCalls { get; private set; }

        public void Present() => this.present(this.target.Kernel);

        public void PresentForeign() => this.present(this.target.Kernel + 1);

        public byte Resize() => this.resize(this.target.Kernel);

        public Func<nint, uint, uint, int> InstallDisplayPresent(int status = 0, nint? displayChain = null, Action? original = null)
        {
            this.hooks.SelectDisplayRoute(this.target.SwapChain, displayChain);
            this.hooks.SetField("routeChain", this.target.SwapChain);
            this.hooks.SetField("selectedRoute", new ReShadeRoute(SwapChainOrder.ReShadeAboveSystem, PresentationRoute.Dxgi, RouteReason.Ready));
            this.SetDisplayPresentResult(status, original ?? (() => { }));
            return this.hooks.BindDetour<Func<nint, uint, uint, int>>("DxgiSwapChainPresentDetour");
        }

        public void SetDisplayPresentResult(int status, Action original) =>
            this.hooks.InstallHook(
                "dxgiSwapChainPresentHook", "dxgiSwapChainPresentFallback", original,
                () => Assert.Fail("Unexpected display Present fallback."), status);

        public Func<nint, int> InstallDisplayResize(Action original, int status)
        {
            this.hooks.InstallHook(
                "dxgiSwapChainResizeBuffersHook", "dxgiSwapChainResizeBuffersFallback", original,
                () => Assert.Fail("Unexpected display resize fallback."), status);
            var resize = this.hooks.BindDetour<Func<nint, uint, uint, uint, int, uint, int>>("AsHookDxgiSwapChainResizeBuffersDetour");
            return chain => resize(chain, 0, 0, 0, 0, 0);
        }

        public void Dispose()
        {
            this.hooks.ClearHooks().WaitAsync(Limit).GetAwaiter().GetResult();
            this.hooks.Dispose();
        }

        private void NativePresent()
        {
            this.NativeCalls++;
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
            Assert.False(this.Manager.IsCurrentThreadInPresent);
            Assert.False(this.target.Backend.IsSnapshotLockHeld);
            this.BeforeNative?.Invoke();
        }
    }
}
