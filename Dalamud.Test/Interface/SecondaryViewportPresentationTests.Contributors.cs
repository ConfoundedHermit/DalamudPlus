using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Fact]
    public void GameAdmissionContentionCountsWithoutAnOverlayOrPublication()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var timedOut = false;
            var worker = new Thread(() =>
            {
                using var guard = ThreadSafety.EnterFramework();
                entered.Set();
                timedOut = !release.Wait(Limit);
            }) { IsBackground = true };
            worker.Start();
            try
            {
                Assert.True(entered.Wait(Limit));
                CaptureOptionalWork(DetailGroup.Synchronization, route.Present);
                var capture = FrameTimingRecorder.Instance.FrozenCapture!;
                var point = Assert.Single(capture.Summary.Records, row => row.Span == FrameTimingSpan.MainContention);
                Assert.Equal(FrameTimingSource.KernelPresent, point.Source);
                var summary = FrameTimingCaptureComparison.Analyze(capture).Metadata.Presentation;
                Assert.Equal(1, summary.Contentions);
                Assert.Equal((0, 0, 0), (summary.Deliveries, summary.Admissions, summary.Misses));
                Assert.DoesNotContain(capture.Summary.Records, row => row.Kind == FrameTimingRecordKind.Publication);
                Assert.Equal(1, route.NativeCalls);
            }
            finally
            {
                release.Set();
                Assert.True(worker.Join(Limit));
            }

            Assert.False(timedOut);
        });
    }

    [Fact]
    public void FrameTimingQueuesLinkWorkAcrossThreadsAndPreserveFailureAndRetirementOrder()
    {
        var manager = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
        GC.SuppressFinalize(manager);
        var before = new ConcurrentQueue<Action>();
        var after = new ConcurrentQueue<Action>();
        SetField(manager, "runBeforeImGuiRender", before);
        SetField(manager, "runAfterImGuiRender", after);
        SetField(manager, "pendingRetireQueue", new ConcurrentQueue<InterfaceManager.Retirement>());
        SetField(manager, "frameRetireActions", new List<InterfaceManager.Retirement>());
        var retire = typeof(InterfaceManager).GetMethod("PostImGuiCopy", PrivateInstance)!.CreateDelegate<Action>(manager);
        var order = new List<int>();
        var expected = new InvalidOperationException("Controlled failure");
        var records = CaptureOptionalWork(DetailGroup.Queue | DetailGroup.Retirement, () =>
        {
            var action = manager.RunBeforeImGuiRender(() => order.Add(1));
            var result = manager.RunBeforeImGuiRender(() => 42);
            var failure = manager.RunAfterImGuiRender<int>(() => throw expected);
            var continuation = manager.RunAfterImGuiRender(() => order.Add(2));
            Action cleanup = () => throw expected;
            cleanup += () => order.Add(3);
            manager.DeferUntilFrameRetired(cleanup);

            var worker = new Thread(() =>
            {
                PresentationTestFixture.Drain(before);
                PresentationTestFixture.Drain(after);
            }) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(Limit));
            Assert.True(action.IsCompletedSuccessfully);
            Assert.Equal(42, result.GetAwaiter().GetResult());
            Assert.Same(expected, failure.Exception!.InnerException);
            Assert.True(continuation.IsCompletedSuccessfully);
            retire();
            Assert.Equal(new[] { 1, 2 }, order);
            retire();
            Assert.Equal(new[] { 1, 2, 3 }, order);
        });

        var calls = records.Where(r => r.Phase is DetailPhase.ExecuteBefore or DetailPhase.ExecuteAfter).ToArray();
        Assert.Equal(4, calls.Select(call => call.Link).Distinct().Count());
        Assert.Single(calls, r => r.Result == DetailResult.Failed);
        Assert.All(calls, call =>
        {
            var submission = Assert.Single(records, r => r.Id == call.Link);
            Assert.Equal(call.Phase == DetailPhase.ExecuteBefore ? DetailPhase.EnqueueBefore : DetailPhase.EnqueueAfter, submission.Phase);
            Assert.NotEqual(submission.ThreadId, call.ThreadId);
            Assert.True(submission.EndTick <= call.StartTick);
        });
        var request = Assert.Single(records, r => r.Phase == DetailPhase.RetireRequest);
        var promotion = Assert.Single(records, r => r.Phase == DetailPhase.RetirePromotion);
        Assert.Equal(request.Id, promotion.Link);
        var releases = records.Where(r => r.Phase == DetailPhase.RetireAction).OrderBy(r => r.Id);
        Assert.Equal(new[] { DetailResult.Failed, DetailResult.Completed }, releases.Select(r => r.Result));
        Assert.All(releases, r =>
        {
            Assert.Equal(request.Id, r.Link);
            Assert.True(r.StartTick >= promotion.EndTick);
        });
        var view = FrameTimingRecorder.Instance.FrozenCapture!.DetailView!;
        Assert.Equal(0, view.MissingLinks);
        Assert.Contains(view.Distributions, d => d.Measurement == DetailMeasurement.QueueDelay && d.Longest.Phase == DetailPhase.ExecuteBefore);
    }

    [Fact]
    public void FrameTimingQueueDropsPriorCaptureLinkAndFreezesWhileActionIsBlocked()
    {
        using var fixture = new PresentationTestFixture(initialized: true);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var worker = new Thread(() => PresentationTestFixture.Drain(fixture.BeforeRender)) { IsBackground = true };
        var timedOut = false;
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.frametime");
        ImmutableArray<DetailRecord> second;
        // Keep the session alive. A matching session alone cannot validate a previous capture's submission.
        Assert.True(FrameTimingRecorder.Instance.SetEnabled(true));
        try
        {
            var first = CaptureOptionalWork(DetailGroup.Queue, () =>
            {
                _ = fixture.Manager.RunBeforeImGuiRender(() =>
                {
                    entered.Set();
                    timedOut = !release.Wait(Limit);
                });
            });
            Assert.Single(first, r => r.Phase == DetailPhase.EnqueueBefore);
            second = CaptureOptionalWork(DetailGroup.Queue, () =>
            {
                worker.Start();
                Assert.True(entered.Wait(Limit));
                Assert.True(FrameTimingRecorder.Instance.StopCapture());
            }, path);
            var saved = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
            Assert.Equal<DetailRecord>(second, saved.Details!.Records);
            Assert.Equal(0, Assert.Single(saved.Details.Records, r => r.Phase == DetailPhase.ExecuteBefore).EndTick);
            Assert.True(worker.IsAlive);
        }
        finally
        {
            release.Set();
            FrameTimingRecorder.Instance.SetEnabled(false);
            if (worker.IsAlive)
                Assert.True(worker.Join(Limit));
            File.Delete(path);
        }

        Assert.False(timedOut);
        var call = Assert.Single(second, r => r.Phase == DetailPhase.ExecuteBefore);
        Assert.Equal(0, call.Link);
        Assert.Equal(0, call.EndTick);
    }

    [Fact]
    public void FrameTimingAutomaticCapturesShareOneTickAndKeepSeparateOrderedCopies()
    {
        RunOnOwner(() =>
        {
            using var capture = new AutomaticViewportFixture();
            using var source = new OffscreenFixture((Dx11Win32Backend)capture.Probe.Backend);
            source.Texture.Draw(default(ImDrawDataPtr));
            // Put the opaque copy first in the after queue, independent of framework task ordering.
            capture.Tick();
            using var early = capture.Create(before: true, keepTransparency: true);
            using var transparent = capture.Create(keepTransparency: true);
            capture.Frame(before: 1, after: 2);
            Assert.Equal(4, capture.ScheduledTicks);
            var original = capture.Texture.Handle;
            var replacements = new List<bool>();
            var records = CaptureOptionalWork(DetailGroup.Queue | DetailGroup.Readback, () =>
            {
                capture.Tick();
                // Resolve a different source only after the wakeup has dispatched all three requests.
                capture.Probe.Replacement = ReadComPointer(source.Texture, "tex");
                capture.Probe.AfterCopy = () => replacements.Add(!original.Equals(capture.Texture.Handle));
                capture.Frame(before: 1, after: 2);
            });

            Assert.Equal(5, capture.ScheduledTicks);
            Assert.Equal(new[] { false, true, true }, replacements);
            Assert.Equal(
                new[] { DetailPhase.EnqueueBefore, DetailPhase.EnqueueAfter, DetailPhase.EnqueueAfter },
                records.Where(r => r.Phase is DetailPhase.EnqueueBefore or DetailPhase.EnqueueAfter).OrderBy(r => r.Id).Select(r => r.Phase));
            var copies = records.Where(r => r.Phase == DetailPhase.ViewportCopy).ToArray();
            Assert.Equal(3, copies.Length);
            var viewport = ImGui.GetPlatformIO().Viewports[1].ID;
            Assert.All(copies, copy => Assert.Equal(viewport, copy.Target));
            Assert.NotEqual(early.Handle, transparent.Handle);
            Assert.NotEqual(capture.Texture.Handle, transparent.Handle);
            Assert.Equal(0x8000ff00u, source.ReadPixel(20, 20, early));
            Assert.Equal(0xff00ff00u, source.ReadPixel(20, 20, capture.Texture));
            Assert.Equal(0x8000ff00u, source.ReadPixel(20, 20, transparent));
        });
    }

    [Fact]
    public void FrameTimingSecondaryPresentationAndTextureReadbackUseTheLiveViewport()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            fixture.Backend.Step();
            fixture.Backend.Step();
            var viewport = ImGui.GetPlatformIO().Viewports[1];
            var id = viewport.ID;
            using var presentation = new SynchronousPresent(viewport);
            var texture = new ViewportTextureWrap(new() { ViewportId = id, KeepTransparency = true }, null, null, default);
            var copy = typeof(ViewportTextureWrap).GetMethod("UpdateFromBackBuffer", PrivateInstance)!
                .CreateDelegate<Func<nint, IImGuiBackend, bool>>(texture);
            try
            {
                var records = CaptureOptionalWork(DetailGroup.Secondary | DetailGroup.Readback, () =>
                {
                    fixture.Backend.Step();
                    presentation.Failure?.Throw();
                    Assert.Equal(1, presentation.PresentCalls);
                    Assert.True(fixture.Backend.TryReadViewportBackBuffer(id, buffer => Assert.True(copy(buffer, fixture.Backend))));
                    Assert.True(fixture.Backend.TryReadViewportBackBuffer(id, buffer => Assert.False(copy(buffer, fixture.Backend))));

                    var manager = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
                    GC.SuppressFinalize(manager);
                    var renderLock = new Lock();
                    SetField(manager, "renderDalamudLock", renderLock);
                    var textures = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
                    GC.SuppressFinalize(textures);
                    SetField(textures, "disposeCts", new CancellationTokenSource());
                    SetField(textures, "interfaceManager", manager);
                    using var scope = renderLock.EnterScope();
                    var one = textures.GetRawImageAsync(texture, new TextureModificationArgs(), leaveWrapOpen: true).GetAwaiter().GetResult();
                    var all = textures.GetAllRawImagesAsync(texture, leaveWrapOpen: true).GetAwaiter().GetResult();
                    Assert.Equal(texture.Width, one.Specification.Width);
                    Assert.Equal(texture.Height, one.Specification.Height);
                    Assert.Equal(one.Specification, Assert.Single(all.Images).Specification);
                });
                var submission = Assert.Single(records, r => r.Phase == DetailPhase.SecondaryViewport);
                Assert.Equal(id, submission.Target);
                Assert.Equal(DetailPass.Secondary, submission.Pass);
                var present = Assert.Single(records, r => r.Phase == DetailPhase.SecondaryPresent);
                Assert.Equal(submission.Id, present.ParentId);
                Assert.Equal(presentation.PresentThread, present.ThreadId);
                Assert.True(Assert.Single(records, r => r.Phase == DetailPhase.UiFinalize).EndTick <= submission.StartTick);
                var view = FrameTimingRecorder.Instance.FrozenCapture!.DetailView!;
                Assert.Contains(view.Distributions, d => d.Measurement == DetailMeasurement.SecondaryAge && d.Longest.Phase == DetailPhase.SecondaryPresent);
                var copies = records.Where(r => r.Phase == DetailPhase.ViewportCopy).OrderBy(r => r.Id);
                Assert.Equal(new[] { 1, 0 }, copies.Select(r => r.Value));
                Assert.All(copies, r => Assert.Equal(id, r.Target));
                var reads = records.Where(r => r.Phase == DetailPhase.ReadbackTexture).ToArray();
                Assert.Equal(2, reads.Length);
                Assert.All(reads, read =>
                {
                    Assert.Equal(1, read.Count);
                    var parts = records.Where(r => r.ParentId == read.Id).OrderBy(r => r.Id);
                    Assert.Equal(new[] { DetailPhase.ReadbackMap, DetailPhase.ReadbackCopy, DetailPhase.ReadbackUnmap }, parts.Select(r => r.Phase));
                    Assert.All(parts, r => Assert.Equal(DetailResult.Completed, r.Result));
                });
            }
            finally
            {
                ((IDeferredDisposable)texture).RealDispose();
                GC.SuppressFinalize(texture);
            }
        });
    }

    [Fact]
    public void GpuTimingIdentifiesDirectReplaysAndLiveViewportCopiesAcrossResize()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            backend.Step();
            backend.Step();
            using var pipeline = fixture.BindPipelineState();
            var id = ImGui.GetPlatformIO().Viewports[1].ID;
            var texture = new ViewportTextureWrap(new() { ViewportId = id, KeepTransparency = true }, null, null, default);
            var copy = typeof(ViewportTextureWrap).GetMethod("UpdateFromBackBuffer", PrivateInstance)!
                .CreateDelegate<Func<nint, IImGuiBackend, bool>>(texture);
            var calls = 0;
            DrawCallback draw = (_, _) => calls++;
            var address = Marshal.GetFunctionPointerForDelegate(draw);
            backend.BuildUi += () => AddCallback(NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport())), address, 1);

            try
            {
                // Exercise a full sampling rotation on each side of a resize. The copy reads a live
                // secondary target, even when it follows the second replay of one main snapshot.
                const int steps = 112;
                var details = CaptureOptionalWork(FrameTimingGpu.RequiredGroups, () =>
                {
                    for (var i = 0; i < steps; i++)
                    {
                        if (i == steps / 2)
                        {
                            using var resize = backend.BeginResize();
                            backend.OnPreResize();
                            backend.OnPostResize(160, 100);
                        }

                        backend.Step();
                        backend.Render();
                        backend.Render();
                        Assert.True(backend.TryReadViewportBackBuffer(id, buffer => copy(buffer, backend)));
                    }
                }, gpuTiming: true);

                Assert.Equal(steps * 2, calls);
                pipeline.AssertRestored();
                var gpu = Assert.IsType<FrameTimingGpu>(FrameTimingRecorder.Instance.FrozenCapture!.Gpu);
                Assert.NotEmpty(gpu.Records);
                Assert.Equal(steps, details.Count(row => row.Phase == DetailPhase.ViewportCopy && row.Target == id));
                if (!gpu.Records.Any(row => row.Status == FrameTimingGpuStatus.Unsupported))
                {
                    Assert.Equal(2, gpu.Records.Select(row => row.Generation).Distinct().Count());
                    Assert.Contains(gpu.Records, row => row is { Phase: DetailPhase.MainReplay, Pass: DetailPass.Direct, SnapshotId: > 0 });
                    Assert.Contains(gpu.Records, row => row is { Phase: DetailPhase.CustomCallback, Pass: DetailPass.Direct, SnapshotId: > 0 });
                    Assert.Contains(gpu.Records, row => row is { Phase: DetailPhase.ViewportCopy, SnapshotId: 0, StepId: 0 });
                }

                backend.Render();
                Assert.Equal((steps * 2) + 1, calls);
                pipeline.AssertRestored();
                Assert.Same(gpu, FrameTimingRecorder.Instance.FrozenCapture!.Gpu);
            }
            finally
            {
                GC.KeepAlive(draw);
                ((IDeferredDisposable)texture).RealDispose();
                GC.SuppressFinalize(texture);
            }
        });
    }

    private static ImmutableArray<DetailRecord> CaptureOptionalWork(
        DetailGroup groups, Action work, string? automaticExportPath = null, bool gpuTiming = false)
    {
        var recorder = FrameTimingRecorder.Instance;
        var alreadyEnabled = recorder.IsEnabled;
        Assert.True(recorder.SetEnabled(true));
        try
        {
            var options = new FrameTimingCaptureOptions(
                TimeSpan.Zero, automaticExportPath is null ? null : TimeSpan.FromSeconds(30),
                new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("", "", false))
            {
                Details = groups,
                GpuTiming = gpuTiming,
            };
            Assert.True(recorder.TryStartCapture(options, out var error, automaticExportPath: automaticExportPath), error);
            work();
            if (automaticExportPath is null)
                Assert.True(recorder.StopCapture());
            Assert.True(SpinWait.SpinUntil(() => recorder.CaptureStatus is null && !recorder.IsExportingCapture, Limit));
            return Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture).Details!.Records;
        }
        finally
        {
            if (!alreadyEnabled || recorder.CaptureStatus is not null)
                recorder.SetEnabled(false);
            Assert.True(SpinWait.SpinUntil(() => recorder.CaptureStatus is null && !recorder.IsExportingCapture, Limit));
        }
    }
}
