using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RendererDetailsPreserveCommandOrderAndCountActualExecutions(bool capture, bool segmented)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            SetField(fixture.Backend, "forceGameThreadCallbackCapture", capture);
            // Ensure the secondary window has a drawable native renderer before registration.
            fixture.Backend.Step();
            fixture.Backend.Step();
            Assert.Equal(2, ImGui.GetPlatformIO().Viewports.Size);
            using var pipeline = fixture.BindPipelineState();

            var calls = new List<int>();
            DrawCallback first = (_, _) => calls.Add(1);
            DrawCallback second = (_, _) => calls.Add(2);
            DrawCallback secondary = (_, _) => calls.Add(3);
            var blur = GC.AllocateArray<BlurCallbackData>(1, pinned: true);
            fixture.Backend.BuildUi += () =>
            {
                var list = NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport()));
                AddCallback(list, Marshal.GetFunctionPointerForDelegate(first), 1);
                AddCallback(list, (nint)ImDrawCallbackEnum.ResetRenderState, 0);
                if (segmented)
                    AddCallback(list, (nint)CustomImDrawCallbackEnum.Blur, Marshal.UnsafeAddrOfPinnedArrayElement(blur, 0));
                AddCallback(list, Marshal.GetFunctionPointerForDelegate(second), 2);
                var viewport = ImGui.GetPlatformIO().Viewports[1];
                AddCallback(NativeAddress(ImGui.GetForegroundDrawList(viewport)), Marshal.GetFunctionPointerForDelegate(secondary), 3);
            };

            var rows = CaptureOptionalWork(DetailGroup.All, () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    calls.Clear();
                    fixture.Backend.Step();
                    fixture.Backend.Render();
                    fixture.Backend.Render();
                    Assert.Equal(capture ? new[] { 1, 2, 3 } : new[] { 3, 1, 2, 1, 2 }, calls);
                    pipeline.AssertRestored();
                }
            }).OrderBy(row => row.Id).ToArray();

            var callbacks = rows.Where(row => row.Phase == DetailPhase.CustomCallback).ToArray();
            Assert.Equal(capture ? 6 : 10, callbacks.Length);
            Assert.Equal(2, callbacks.Count(row => row.Pass == DetailPass.Secondary));
            var viewportId = ImGui.GetPlatformIO().Viewports[1].ID;
            Assert.All(callbacks, row =>
            {
                Assert.Equal(row.Pass == DetailPass.Secondary ? viewportId : 0u, row.Target);
                Assert.Equal(Environment.CurrentManagedThreadId, row.ThreadId);
                Assert.Equal(row.ThreadId, row.EndThreadId);
                Assert.Equal(0, row.Owner);
                Assert.Equal(1, row.Count);
                Assert.Equal(DetailResult.Completed, row.Result);
                Assert.True(row.Ordinal >= 0);
            });

            var main = callbacks.Where(row => row.Pass != DetailPass.Secondary).ToArray();
            var pass = !capture ? DetailPass.Direct : segmented ? DetailPass.CaptureSegmented : DetailPass.CaptureWhole;
            Assert.All(main, row => Assert.Equal(pass, row.Pass));
            Assert.Equal(segmented ? 3 : 2, main[1].Ordinal - main[0].Ordinal);
            Assert.Equal(capture ? 0 : -1, main[0].Layer);
            Assert.Equal(!capture ? -1 : segmented ? 1 : 0, main[1].Layer);
            Assert.Equal(segmented ? 4 : 0, rows.Count(row => row.Phase == DetailPhase.Blur));
            Assert.Equal(2, rows.Count(row => row is { Phase: DetailPhase.UploadGeometry, Pass: DetailPass.Secondary }));
            var composite = rows.Where(row => row.Phase == DetailPhase.CompositeLayer).ToArray();
            Assert.Equal(!capture ? 0 : segmented ? 8 : 4, composite.Length);
            Assert.All(composite, row =>
            {
                Assert.Equal(segmented ? DetailPass.CompositeSegmented : DetailPass.CompositeWhole, row.Pass);
                Assert.Equal(1, row.Count);
            });

            if (capture)
            {
                Assert.Contains(rows, row => row is { Phase: DetailPhase.LayerResource, Result: DetailResult.Created });
                Assert.Contains(rows, row => row is { Phase: DetailPhase.LayerResource, Result: DetailResult.Reused });
                Assert.All(main, callback => Assert.Contains(rows, row =>
                    row.Id == callback.ParentId && row.Phase == DetailPhase.LayerDraw && row.Layer == callback.Layer));
                Assert.All(rows.Where(row => row.Phase == DetailPhase.ScanCallbacks), row =>
                {
                    Assert.Equal(segmented ? 2 : 1, row.Value);
                    Assert.True(row.Count > main[1].Ordinal);
                });
            }
            else
            {
                Assert.Equal(2, rows.Count(row => row is { Phase: DetailPhase.CaptureCallbacks, Result: DetailResult.Skipped }));
            }

            // A secondary upload invalidates geometry. Only the first segmented replay re-uploads.
            var uploads = rows.Where(row => row.Phase == DetailPhase.UploadGeometry).ToArray();
            Assert.Equal(segmented ? 2 : 0, uploads.Count(row => row.Pass == DetailPass.CompositeSegmented));
            Assert.Equal(segmented ? 2 : 0, rows.Count(row => row.Phase == DetailPhase.ReuseGeometry));
            Assert.All(uploads, upload =>
            {
                var children = rows.Where(row => row.ParentId == upload.Id).ToArray();
                Assert.Contains(children, row => row.Phase == DetailPhase.MapVertices);
                Assert.Contains(children, row => row.Phase == DetailPhase.MapIndices);
                Assert.Contains(children, row => row.Phase == DetailPhase.CopyGeometry);
                Assert.Contains(children, row => row.Phase == DetailPhase.MapProjection);
                Assert.Equal(new[] { 0, 1, 2 }, children.Where(row => row.Phase == DetailPhase.UnmapGeometry).Select(row => row.Ordinal));
            });
            GC.KeepAlive(first);
            GC.KeepAlive(second);
            GC.KeepAlive(secondary);
            GC.KeepAlive(blur);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticExportPreservesBlockedNativeCallbackBeforeReturning(bool capture)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            SetField(fixture.Backend, "forceGameThreadCallbackCapture", capture);
            var saved = InspectWhileBlocked(stall =>
            {
                DrawCallback callback = (_, _) => stall();
                fixture.Backend.BuildUi += () => AddCallback(
                    NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(callback), 1);
                fixture.Backend.Step();
                if (!capture)
                    fixture.Backend.Render();
                GC.KeepAlive(callback);
            });

            var rows = saved.Details!.Records;
            var child = Assert.Single(rows, row => row.Phase == DetailPhase.CustomCallback);
            Assert.Equal(0, child.EndTick);
            Assert.Equal(Environment.CurrentManagedThreadId, child.ThreadId);
            Assert.Equal(capture ? DetailPass.CaptureWhole : DetailPass.Direct, child.Pass);
            var parent = Assert.Single(rows, row => row.Id == child.ParentId);
            Assert.Equal(0, parent.EndTick);
            Assert.Equal(parent.RootId, child.RootId);
            if (capture)
            {
                Assert.Equal(DetailPhase.LayerDraw, parent.Phase);
                Assert.Contains(rows, row => row is { Phase: DetailPhase.CaptureCallbacks, EndTick: 0 });
                Assert.DoesNotContain(saved.Summary.Records, row => row.Kind == FrameTimingRecordKind.Publication);
            }
            else
            {
                Assert.Equal(DetailPhase.MainReplay, parent.Phase);
                var replay = Assert.Single(saved.Summary.Records, row => row.Span == FrameTimingSpan.CaptureReplayEntry);
                Assert.NotNull(replay.SnapshotId);
                Assert.Equal(replay.SnapshotId, parent.SnapshotId);
                Assert.Equal(replay.OperationId, parent.Link);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticExportDistinguishesUiBuildFromBlockedLayerPreparation(bool preparing)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            var calls = 0;
            DrawCallback callback = (_, _) => calls++;
            if (preparing)
            {
                SetField(backend, "forceGameThreadCallbackCapture", true);
                // Restrict this fixture to the main viewport and prime the real shader before arming.
                SetField<object?>(backend, "BuildUi", null);
                backend.BuildUi += () => AddCallback(
                    NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(callback), 1);
                backend.Step();
                Assert.Equal(1, calls);
                backend.NewInputFrame += () => ImGui.GetIO().DisplaySize.X += 1;
            }

            var saved = InspectWhileBlocked(stall =>
            {
                if (preparing)
                {
                    StepWithBlockedLayerAllocation(fixture, stall);
                    Assert.Equal(1, calls);
                    backend.Render();
                    Assert.Equal(2, calls);
                }
                else
                {
                    backend.BuildUi += () => stall();
                    backend.Step();
                }
            });

            var rows = saved.Details!.Records;
            var step = Assert.Single(rows, row => row.Phase == DetailPhase.Step);
            Assert.Equal(0, step.EndTick);
            Assert.Equal(0, step.SnapshotId);
            Assert.DoesNotContain(saved.Summary.Records, row => row.Kind == FrameTimingRecordKind.Publication);
            var chain = preparing
                            ? new[] { DetailPhase.SnapshotWriteHold, DetailPhase.CaptureCallbacks, DetailPhase.PrepareLayers, DetailPhase.LayerResource }
                            : new[] { DetailPhase.UiBuild };
            var parent = step;
            foreach (var phase in chain)
            {
                var child = Assert.Single(rows, row => row.Phase == phase);
                Assert.Equal(0, child.EndTick);
                Assert.Equal(parent.Id, child.ParentId);
                Assert.Equal(step.RootId, child.RootId);
                Assert.Equal(Environment.CurrentManagedThreadId, child.ThreadId);
                parent = child;
            }

            Assert.Equal(preparing, rows.Any(row => row.Phase == DetailPhase.SnapshotCopy && row.EndTick > 0));
            GC.KeepAlive(callback);
        });
    }

    [Fact]
    public void LayerLimitLeavesAllRangesForDirectReplayAndNeverConsumesAPayloadInTheScan()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            SetField(fixture.Backend, "forceGameThreadCallbackCapture", true);
            var calls = 0;
            DrawCallback callback = (_, _) => calls++;
            var blur = GC.AllocateArray<BlurCallbackData>(1, pinned: true);
            var rows = CaptureOptionalWork(DetailGroup.Renderer, () =>
            {
                fixture.Backend.Step();
                fixture.Backend.BuildUi += () =>
                {
                    var list = NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport()));
                    for (var i = 0; i < 5; i++)
                    {
                        if (i > 0)
                            AddCallback(list, (nint)CustomImDrawCallbackEnum.Blur, Marshal.UnsafeAddrOfPinnedArrayElement(blur, 0));
                        AddCallback(list, Marshal.GetFunctionPointerForDelegate(callback), 1);
                    }
                };
                fixture.Backend.Step();
                Assert.Equal(0, calls);
                fixture.Backend.Render();
                Assert.Equal(5, calls);
            });

            Assert.Contains(rows, row => row is { Phase: DetailPhase.CaptureCallbacks, Result: DetailResult.NoCallbacks });
            Assert.Contains(rows, row => row is { Phase: DetailPhase.ScanCallbacks, Result: DetailResult.LayerLimit, Value: 5 });
            Assert.DoesNotContain(rows, row => row.Phase is DetailPhase.PrepareLayers or DetailPhase.Blur);
            Assert.Equal(5, rows.Count(row => row is { Phase: DetailPhase.CustomCallback, Pass: DetailPass.Direct }));
            GC.KeepAlive(callback);
            GC.KeepAlive(blur);
        });
    }

    [Fact]
    public void FallbackAndDeferredCaptureLeaveTheCallbackForDirectReplay()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            SetField(fixture.Backend, "forceGameThreadCallbackCapture", true);
            var calls = 0;
            DrawCallback callback = (_, _) => calls++;
            fixture.Backend.BuildUi += () => AddCallback(
                NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), Marshal.GetFunctionPointerForDelegate(callback), 1);
            // Positive display width produces a zero-width layer and a real D3D allocation failure.
            fixture.Backend.NewInputFrame += () => ImGui.GetIO().DisplaySize.X = 0.5f;
            var rows = CaptureOptionalWork(DetailGroup.Renderer, () =>
            {
                fixture.Backend.Step();
                Assert.Equal(0, calls);
                fixture.Backend.Render();
                Assert.Equal(1, calls);
                SetField(fixture.Backend.Renderer, "retryCaptureAt", long.MaxValue);
                fixture.Backend.Step();
                fixture.Backend.Render();
                Assert.Equal(2, calls);
            });
            Assert.Contains(rows, row => row is { Phase: DetailPhase.CaptureCallbacks, Result: DetailResult.ResourceFallback });
            Assert.Contains(rows, row => row is { Phase: DetailPhase.CaptureCallbacks, Result: DetailResult.Deferred });
            Assert.Contains(rows, row => row is { Phase: DetailPhase.PrepareLayers, Result: DetailResult.Failed });
            Assert.DoesNotContain(rows, row => row.Phase is DetailPhase.LayerDraw or DetailPhase.CompositeLayer);
            Assert.Equal(2, rows.Count(row => row is { Phase: DetailPhase.CustomCallback, Pass: DetailPass.Direct }));
            GC.KeepAlive(callback);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaptureUploadFailureDiscardsOldPixelsAndLeavesTheCallbackForDirectDrawing(bool failIndices)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var pipeline = fixture.BindPipelineState();
            var backend = fixture.Backend;
            SetField(backend, "forceGameThreadCallbackCapture", true);
            SetField<object?>(backend, "BuildUi", null); // Keep secondary uploads out of this frame.
            var calls = 0;
            DrawCallback draw = (_, _) => fixture.ClearBoundTarget(
                ++calls == 1 ? new Vector4(1, 0, 0, 1) : new Vector4(0, 1, 0, 1));
            backend.BuildUi += () =>
            {
                var viewport = ImGui.GetMainViewport();
                var list = ImGui.GetForegroundDrawList(viewport);
                list.AddRectFilled(viewport.Pos, viewport.Pos + new Vector2(16), uint.MaxValue);
                AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(draw), 1);
            };
            backend.Step();
            Assert.Equal(0xff0000ffu, fixture.RenderPixel(Vector4.Zero));

            // Reuse the prepared layer but force the next geometry buffer allocation to fail.
            var renderer = backend.Renderer;
            SetField(renderer, failIndices ? "indexBufferSize" : "vertexBufferSize", 0);
            var device = ReadComPointer(renderer, "device");
            var write = PointerWriter(renderer.GetType(), "device");
            using var failing = new BackendConstructionTests.NativeComObject(4);
            failing.SetCallback(3, new CreateOffscreenBuffer((nint _, nint _, nint _, out nint buffer) =>
            {
                buffer = 0;
                return unchecked((int)0x8007000E); // E_OUTOFMEMORY
            }));
            void Install() => write(renderer, failing.Address);

            var rows = CaptureOptionalWork(DetailGroup.Renderer, () =>
            {
                backend.BuildUi += Install;
                try
                {
                    backend.Step();
                }
                finally
                {
                    backend.BuildUi -= Install;
                    write(renderer, device);
                }

                pipeline.AssertRestored();
                Assert.Equal(1, calls);
                Assert.Equal(0xff00ff00u, fixture.RenderPixel(Vector4.Zero));
                Assert.Equal(2, calls);
                pipeline.AssertRestored();
            });
            Assert.Contains(rows, r => r is { Phase: DetailPhase.CaptureCallbacks, Result: DetailResult.GeometryFallback });
            Assert.Equal(DetailPass.Direct, Assert.Single(rows, r => r.Phase == DetailPhase.CustomCallback).Pass);
            Assert.DoesNotContain(rows, r => r.Phase is DetailPhase.LayerDraw or DetailPhase.CompositeLayer);
            GC.KeepAlive(draw);
        });
    }

    private static FrameTimingFrozenCapture InspectWhileBlocked(Action<Action> invoke)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var timedOut = false;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".frametime");
        var recorder = FrameTimingRecorder.Instance;
        var token = TestContext.Current.CancellationToken;
        FrameTimingFrozenCapture? saved = null;
        try
        {
            var frozen = CaptureOptionalWork(DetailGroup.All, () =>
            {
                var observer = Task.Run(() =>
                {
                    try
                    {
                        Assert.True(entered.Wait(Limit, token));
                        Assert.True(recorder.StopCapture());
                        Assert.True(SpinWait.SpinUntil(() => recorder.AutomaticExport?.IsCompleted == true, Limit));
                        Assert.Null(recorder.AutomaticExport!.Error);
                        saved = FrameTimingCaptureFile.Read(path, token).Capture;
                    }
                    finally
                    {
                        release.Set();
                    }
                }, token);

                try
                {
                    invoke(() =>
                    {
                        entered.Set();
                        timedOut = !release.Wait(Limit);
                    });
                }
                finally
                {
                    observer.GetAwaiter().GetResult();
                }

                Assert.False(timedOut);
            }, path);
            Assert.NotNull(saved);
            Assert.Equal<DetailRecord>(frozen, saved.Details!.Records);
            Assert.Equal<DetailRecord>(frozen, FrameTimingCaptureFile.Read(path, token).Capture.Details!.Records);
            return saved;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void StepWithBlockedLayerAllocation(BackendFixture fixture, Action stall)
    {
        // The fixture already has all device objects except the resized layer. Substitute a
        // one-method test device only after NewFrame and restore the real reference before replay.
        var renderer = fixture.Backend.Renderer;
        var original = ReadComPointer(renderer, "device");
        var write = PointerWriter(renderer.GetType(), "device");
        PipelineState.CreateTextureCallback create = (nint _, ref D3D11_TEXTURE2D_DESC _, nint _, out nint texture) =>
        {
            texture = 0;
            stall();
            return unchecked((int)0x8007000E); // E_OUTOFMEMORY requests direct replay without consuming the callback.
        };
        var device = GC.AllocateArray<nint>(7, pinned: true);
        device[0] = Marshal.UnsafeAddrOfPinnedArrayElement(device, 1);
        device[1 + 5] = Marshal.GetFunctionPointerForDelegate(create); // ID3D11Device::CreateTexture2D
        void Install() => write(renderer, Marshal.UnsafeAddrOfPinnedArrayElement(device, 0));

        fixture.Backend.BuildUi += Install;
        try
        {
            fixture.Backend.Step();
        }
        finally
        {
            fixture.Backend.BuildUi -= Install;
            write(renderer, original);
            GC.KeepAlive(device);
            GC.KeepAlive(create);
        }
    }
}
