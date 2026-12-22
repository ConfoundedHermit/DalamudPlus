using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public partial class FrameTimingCaptureTests
{
    public static IEnumerable<object[]> ContributorBoundaries() =>
        Enum.GetValues<DetailPhase>().Where(phase => phase is not (DetailPhase.None or DetailPhase.Publication))
            .Select(phase => new object[] { phase.ToString() });

    [Fact]
    public async Task SlowCallbacksKeepSeparateQuotasAndLoadIdentityBeyondContributorRollover()
    {
        var clock = new CaptureClock();
        var options = ManualOptions with { Details = DetailGroup.Plugins };
        var capture = new FrameTimingActiveCapture(1, options, 2, 4, clock, slowCallbackCapacity: 1);
        var buffer = capture.Details!;
        var root = buffer.Begin(DetailPhase.KernelPresent, link: 701);
        var dispatch = FrameTimingDetail.BeginPlugin(DetailPhase.PluginDraw, new("First", 17));
        var handler = FrameTimingDetail.BeginPlugin(DetailPhase.PluginDrawHandler, new("First", 17), 5);
        var ids = (Root: root.Id, Draw: dispatch.Id, Handler: handler.Id);
        clock.AdvanceTo(1010);
        using (var stage = FrameTimingDetail.BeginStage(CallbackPhase.WindowFirstDraw))
        {
            clock.AdvanceTo(1100);
            stage.End(DetailResult.Failed);
        }

        clock.AdvanceTo(1200);
        handler.End();
        clock.AdvanceTo(1300);
        dispatch.End();
        root.End();
        for (var i = 0; i < 100; i++)
        {
            var regular = buffer.Begin(DetailPhase.PluginUpdateHandler, ordinal: i, plugin: new("First", 18));
            clock.AdvanceTo(1301 + i);
            regular.End();
        }

        // Even the last named owner disappears from the ordinary export.
        for (var i = 0; i < 20; i++)
            buffer.Begin(DetailPhase.Step).End();

        Assert.True(capture.RequestStop(1401, FrameTimingCaptureStopReason.Manual));
        var frozen = await capture.FinalizeAsync();
        Assert.Empty(frozen.Details!.Owners);
        Assert.True(frozen.Details.RetainedFromTick > 1300);
        var slow = frozen.SlowCallbacks!;
        Assert.Equal(100, slow.Discarded);
        Assert.Equal(0, slow.Lost);
        Assert.Equal([CallbackPhase.PluginDraw, CallbackPhase.PluginDrawHandler, CallbackPhase.WindowFirstDraw],
                     slow.Records.Select(r => r.Phase));
        Assert.Equal([ids.Root, ids.Draw, ids.Handler], slow.Records.Select(r => r.ParentId));
        Assert.Equal([300L, 200, 90], slow.Records.Select(r => r.EndTick - r.StartTick));
        Assert.Equal(DetailResult.Failed, slow.Records[2].Result);
        Assert.Equal(5, slow.Records[2].Ordinal);
        Assert.All(slow.Records, r =>
        {
            Assert.Equal(ids.Root, r.RootId);
            Assert.Equal(701, r.OperationId);
            Assert.Equal(new DetailOwner("First", 17), r.Owner);
        });
        Assert.Null(buffer.FreezeSlowCallbacks(1000, 1401));
    }

    [Fact]
    public async Task StandaloneStepKeepsItsSummaryOperationOnlyInLocalCallbackEvidence()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Plugins }, out _));
        var step = recorder.Begin(FrameTimingSpan.Step, out _);
        FrameTimingDetail.BeginPlugin(DetailPhase.PluginDraw, new("Standalone", 20)).End();
        step.End();
        clock.AdvanceTo(1001);
        Assert.True(recorder.StopCapture());
        var frozen = await WaitForFrozenAsync(recorder);
        var root = Assert.Single(frozen.Details!.Records, r => r.Phase == DetailPhase.Step);
        Assert.Equal(0, root.Link);
        var draw = Assert.Single(frozen.SlowCallbacks!.Records);
        Assert.Equal(root.Id, draw.RootId);
        Assert.Equal(Assert.Single(frozen.Summary.Records).OperationId, draw.OperationId);
        Assert.True(draw.OperationId > 0);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(200)]
    public void ManualCutoffPreservesTheRankingBeforeAllReturnsOnTheStopTick(int innerDuration)
    {
        var clock = new CaptureClock();
        var buffer = new DetailBuffer(DetailGroup.Plugins, 1, 2, clock, 2, slowCallbackCapacity: 1);
        var early = buffer.Begin(DetailPhase.PluginDraw);
        var id = early.Id;
        clock.AdvanceTo(1100);
        early.End();
        var outer = buffer.Begin(DetailPhase.PluginDraw);
        clock.AdvanceTo(1400 - innerDuration);
        var inner = buffer.Begin(DetailPhase.PluginDraw);
        clock.AdvanceTo(1400);
        inner.End();
        outer.End();
        var slow = buffer.FreezeSlowCallbacks(1000, 1400)!;
        Assert.Equal(id, Assert.Single(slow.Records).Id);
        Assert.Equal(2, slow.Lost);
        Assert.Equal(0, slow.Discarded);
    }

    [Theory]
    [InlineData((int)FrameTimingCaptureStopReason.Manual)]
    [InlineData((int)FrameTimingCaptureStopReason.Disabled)]
    [InlineData((int)FrameTimingCaptureStopReason.Capacity)]
    public async Task StopSampleCannotLetLaterReturnsEvictEarlierCompletions(int stopReason)
    {
        var reason = (FrameTimingCaptureStopReason)stopReason;
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 1, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Plugins }, out _));
        var buffer = recorder.Details!;
        for (var i = 0; i < SlowCallbackTable.DefaultCapacity; i++)
            buffer.Begin(DetailPhase.PluginDraw, ordinal: i).End();

        var outer = buffer.Begin(DetailPhase.PluginDraw);
        var inner = buffer.Begin(DetailPhase.PluginDraw);
        clock.AdvanceTo(1090);
        void FinishLate()
        {
            clock.AdvanceTo(1100);
            inner.End();
            clock.AdvanceTo(1110);
            outer.End();
        }

        if (reason == FrameTimingCaptureStopReason.Disabled)
        {
            // Disabling first samples the live session bound, then the capture cutoff.
            CaptureClock.AfterNextTimestamp(() => CaptureClock.AfterNextTimestamp(FinishLate));
            Assert.True(recorder.SetEnabled(false));
        }
        else if (reason == FrameTimingCaptureStopReason.Capacity)
        {
            using var point = recorder.BeginCapturePoint();
            CaptureClock.AfterNextTimestamp(FinishLate);
            Assert.True(point.Record(FrameTimingSpan.CaptureMonitorActivity, observedTick: 1080));
        }
        else
        {
            CaptureClock.AfterNextTimestamp(FinishLate);
            Assert.True(recorder.StopCapture());
        }

        var capture = await WaitForFrozenAsync(recorder);
        Assert.Equal(reason, capture.StopReason);
        Assert.Equal(1090, capture.Summary.CutoffTick);
        var slow = capture.SlowCallbacks!;
        Assert.Equal(Enumerable.Range(0, slow.CapacityPerGroup), slow.Records.Select(r => r.Ordinal));
        Assert.Equal(0, slow.Discarded);
        Assert.Equal(2, slow.Lost);
    }

    [Fact]
    public void EarlierReturnPublishedAfterTheLatestTickParticipatesInBothRankings()
    {
        var table = new SlowCallbackTable(2);
        var row = new SlowCallbackRecord(1, 0, 1, 0, 1000, 1010, default, 0, CallbackPhase.PluginDraw, DetailResult.Completed);
        table.Start();
        table.Offer(row);
        table.Start();
        table.Offer(row with { Id = 2, EndTick = 1200 });
        table.Start();
        table.Offer(row with { Id = 3, EndTick = 1100 });
        var before = table.Freeze(1000, 1200);
        Assert.Equal([3L, 1], before.Records.Select(r => r.Id));
        Assert.Equal(1, before.Lost);
        Assert.Equal(0, before.Discarded);
        var all = table.Freeze(1000, 1201);
        Assert.Equal([2L, 3], all.Records.Select(r => r.Id));
        Assert.Equal(0, all.Lost);
        Assert.Equal(1, all.Discarded);
    }

    [Fact]
    public void RepeatedCallbackReplacementsAllocateNoManagedStorageAfterWarmup()
    {
        var clock = new CaptureClock();
        var buffer = new DetailBuffer(DetailGroup.Plugins, 1, 2, clock, 8);
        for (var i = 1; i <= 64; i++)
            Draw(i);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 65; i <= 1088; i++)
            Draw(i);

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        var slow = buffer.FreezeSlowCallbacks(1000, clock.GetTimestamp() + 1)!;
        Assert.Equal(0, slow.Lost);
        Assert.Equal(2 * (1088 - slow.CapacityPerGroup), slow.Discarded);
        Assert.Equal(1088, slow.Records[0].EndTick - slow.Records[0].StartTick);

        void Draw(int elapsed)
        {
            var handler = buffer.Begin(DetailPhase.PluginDrawHandler, plugin: new("Fixture", 5));
            using var stage = FrameTimingDetail.BeginStage(CallbackPhase.WindowFirstDraw);
            clock.AdvanceTo(clock.GetTimestamp() + elapsed);
            stage.End();
            handler.End();
        }
    }

    [Fact]
    public void AbandonAndShutdownDropSlowCallbackStorageWithAnOpeningStillActive()
    {
        var clock = new CaptureClock();
        var options = ManualOptions with { Details = DetailGroup.Plugins };
        var abandoned = new FrameTimingActiveCapture(1, options, 2, 4, clock);
        var before = abandoned.Details!;
        abandoned.Abandon();
        Assert.Null(before.FreezeSlowCallbacks(1000, 1100));

        var recorder = new FrameTimingRecorder(captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(options, out _));
        var buffer = recorder.Details!;
        using (var stage = buffer.BeginStage(CallbackPhase.OpenMain, new("Closing", 23), 0))
        {
            Assert.False(buffer.HasWriters);
            clock.AdvanceTo(1050);
            recorder.Shutdown();
            Assert.True(SpinWait.SpinUntil(() => recorder.CaptureStatus is null, Timeout));
            Assert.Null(buffer.FreezeSlowCallbacks(1000, 1050));
            stage.End();
        }

        Assert.Null(recorder.CaptureError);
        Assert.Null(recorder.FrozenCapture);
    }

    [Fact]
    public void SameTickCallbacksFillEverySlotBeforeRankDiscardsBegin()
    {
        var clock = new CaptureClock();
        var buffer = new DetailBuffer(DetailGroup.Plugins, 1, 2, clock, 4, slowCallbackCapacity: 3);
        for (var i = 0; i < 4; i++)
            buffer.Begin(DetailPhase.PluginUpdateHandler, ordinal: i).End();

        var slow = buffer.FreezeSlowCallbacks(1000, 1001)!;
        Assert.Equal([0, 1, 2], slow.Records.Select(row => row.Ordinal));
        Assert.Equal(1, slow.Discarded);
        Assert.Equal(0, slow.Lost);
    }

    [Fact]
    public void TiedCompletionsPreferTheEarlierStartThenTheEarlierInvocation()
    {
        var clock = new CaptureClock();
        var buffer = new DetailBuffer(DetailGroup.Plugins, 1, 2, clock, 4, slowCallbackCapacity: 1);
        buffer.Begin(DetailPhase.PluginUpdateHandler).End();
        var earlier = buffer.Begin(DetailPhase.PluginDrawHandler);
        var id = earlier.Id;
        var nested = buffer.Begin(DetailPhase.PluginUpdateHandler);
        clock.AdvanceTo(1100);
        nested.End();
        earlier.End();
        var later = buffer.Begin(DetailPhase.PluginDrawHandler);
        clock.AdvanceTo(1200);
        later.End();
        var slow = buffer.FreezeSlowCallbacks(1000, 1201)!;
        var row = Assert.Single(slow.Records);
        Assert.Equal(id, row.Id);
        Assert.Equal(0, row.ParentId);
        Assert.Equal(0, row.OperationId);
        Assert.Equal(0, row.Owner.Generation);
        Assert.Equal(3, slow.Discarded);
        Assert.Equal(0, slow.Lost);
    }

    [Fact]
    public void SlowCallbackSealKeepsPublishedSlotsDuringContentionWithoutWaiting()
    {
        var table = new SlowCallbackTable(1);
        var row = new SlowCallbackRecord(1, 0, 1, 0, 1000, 1020, default, 1, CallbackPhase.PluginDrawHandler, DetailResult.Completed);
        table.Start();
        table.Offer(row);
        table.Start();
        Assert.True(table.Handlers.TryReserve(out var reserved));
        table.Start();
        table.Offer(row with { Id = 2, EndTick = 1030 });
        var frozen = table.Freeze(1000, 1100);
        Assert.Equal(row, Assert.Single(frozen.Records));
        Assert.Equal(2, frozen.Lost);
        Assert.Equal(0, frozen.Discarded);
        table.Handlers.Publish(reserved, row with { Id = 3, EndTick = 1040 });
        Assert.Equal(row, Assert.Single(table.Freeze(1000, 1100).Records));
    }

    [Fact]
    public void SlowCallbackStagesRespectLeadInCutoffAndReplacement()
    {
        var clock = new CaptureClock();
        var buffer = new DetailBuffer(DetailGroup.Plugins, 1, 2, clock, 8);
        buffer.SetBounds(1100, 1500);
        using var root = buffer.Begin(DetailPhase.FrameworkUpdate, link: 17);
        var carry = FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, new("Carry", 1));
        using var opening = FrameTimingDetail.BeginStage(CallbackPhase.OpenMain, new("Carry", 1));
        clock.AdvanceTo(1100);
        opening.End();
        carry.End();
        using var config = FrameTimingDetail.BeginStage(CallbackPhase.Configuration);
        clock.AdvanceTo(1101);
        config.End();
        using var stalled = FrameTimingDetail.BeginStage(CallbackPhase.Scheduler);
        var update = FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, new("Exit", 2));
        clock.AdvanceTo(1200);
        update.End();
        buffer.Seal();
        var slow = buffer.FreezeSlowCallbacks(1100, 1200)!;
        Assert.Equal(CallbackPhase.Configuration, Assert.Single(slow.Records).Phase);
        Assert.Equal(2, slow.Lost);
        var next = new DetailBuffer(DetailGroup.Plugins, 2, 3, clock, 8);
        stalled.End();
        using var nextRoot = next.Begin(DetailPhase.Step);
        FrameTimingDetail.BeginStage(CallbackPhase.Scheduler).End();
        var later = Assert.Single(next.FreezeSlowCallbacks(1200, 1201)!.Records);
        Assert.Equal(nextRoot.Id, later.ParentId);
        Assert.Equal(0, later.OperationId);
        Assert.Single(slow.Records);
    }

    [Fact]
    public void StageClockErrorsAndSaturationCannotSuppressContributorReturns()
    {
        var clock = new CaptureClock();
        var buffer = new DetailBuffer(DetailGroup.Plugins, 1, 2, clock, 1);
        var draw = buffer.Begin(DetailPhase.PluginDraw);
        CaptureClock.BeforeNextTimestamp(() => throw new InvalidOperationException());
        FrameTimingDetail.BeginStage(CallbackPhase.OpenMain).End();
        using var stage = FrameTimingDetail.BeginStage(CallbackPhase.WindowFirstDraw);
        CaptureClock.BeforeNextTimestamp(() => throw new InvalidOperationException());
        stage.End();
        Assert.Equal(0, FrameTimingDetail.BeginPlugin(DetailPhase.PluginDrawHandler, default).Id);
        draw.End();

        var slow = buffer.FreezeSlowCallbacks(1000, 1001)!;
        Assert.Equal(3, slow.Lost);
        Assert.Equal(CallbackPhase.PluginDraw, Assert.Single(slow.Records).Phase);
        var details = buffer.Freeze(1000, 1001);
        Assert.Equal(DetailResult.Completed, Assert.Single(details.Records).Result);
        Assert.Equal(1, details.Dropped);
    }

    [Fact]
    public async Task ContributorDistributionsSeparateDrawingFromCorrelationAndObservation()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 64, captureCapacity: 64, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Core }, out _));

        var present = recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
        Callback(FrameTimingSource.ReShadePresent, FrameTimingRole.Draw, 1010);
        present.End();
        var late = recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
        Callback(FrameTimingSource.ReShadePresent, FrameTimingRole.Correlation, 1011);
        Callback(FrameTimingSource.ReShadeLatePresent, FrameTimingRole.Draw, 1020);
        late.End();
        var game = recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
        Callback(FrameTimingSource.GameOverlay, FrameTimingRole.Draw, 1040);
        Callback(FrameTimingSource.ReShadePresent, FrameTimingRole.Correlation, 1041);
        Callback(FrameTimingSource.ReShadeLatePresent, FrameTimingRole.Observation, 1043);
        FrameTimingDetail.Begin(DetailPhase.FrameworkReacquire, DetailGroup.Synchronization).End();
        game.End();
        clock.AdvanceTo(1050);
        Assert.True(recorder.StopCapture());
        var frozen = await WaitForFrozenAsync(recorder);
        var distributions = frozen.DetailView!.Distributions;
        var callbacks = distributions.Where(series => series.Longest.Phase == DetailPhase.OverlayCallback).ToArray();
        Assert.Equal(5, callbacks.Length);
        Assert.All(callbacks, series => Assert.Equal(series.Longest.Role == FrameTimingRole.Correlation ? 2 : 1, series.Statistics.Count));
        Assert.Equal(10d, Assert.Single(callbacks, series => series.Longest is
            { Source: FrameTimingSource.ReShadePresent, Role: FrameTimingRole.Draw }).Statistics.Max);
        Assert.Equal(1d, Assert.Single(callbacks, series => series.Longest.Role == FrameTimingRole.Correlation).Statistics.Max);
        Assert.Equal(2d, Assert.Single(callbacks, series => series.Longest.Role == FrameTimingRole.Observation).Statistics.Max);
        var children = frozen.Details!.Records.Where(row => row.Phase == DetailPhase.DeviceHold).ToArray();
        Assert.Equal([FrameTimingSource.ReShadePresent, FrameTimingSource.ReShadeLatePresent, FrameTimingSource.GameOverlay],
                     children.Select(row => row.Source));
        Assert.All(children, row => Assert.Equal(FrameTimingRole.Draw, row.Role));
        var resumed = Assert.Single(frozen.Details.Records, row => row.Phase == DetailPhase.FrameworkReacquire);
        Assert.Equal(FrameTimingSource.KernelPresent, resumed.Source);
        Assert.Equal(FrameTimingRole.Unknown, resumed.Role);

        void Callback(FrameTimingSource source, FrameTimingRole role, long end)
        {
            var root = recorder.Begin(source, FrameTimingSpan.OverlayCallback, out _, role);
            if (role == FrameTimingRole.Draw)
            {
                root.RecordPoint(FrameTimingSpan.MainDelivery, FrameTimingTarget.Display);
                var render = root.Begin(FrameTimingSpan.MainRender);
                FrameTimingDetail.BeginDetached(DetailPhase.DeviceHold, DetailGroup.Synchronization).End();
                render.End();
            }

            clock.AdvanceTo(end);
            root.End();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisplayGuardDistributionsSeparateTestsAndRepeatsFromMainDraws(bool repeat)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 64, captureCapacity: 64, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Core }, out _));
        var kernel = recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
        Callback(FrameTimingSpan.MainDelivery, 1010);
        Callback(repeat ? FrameTimingSpan.MainAmbiguousRepeat : FrameTimingSpan.MainRejected, 1040);
        kernel.End();
        clock.AdvanceTo(1050);
        Assert.True(recorder.StopCapture());
        var frozen = await WaitForFrozenAsync(recorder);
        foreach (var phase in new[] { DetailPhase.OverlayCallback, DetailPhase.FrameworkTry, DetailPhase.FrameworkHold })
        {
            var series = frozen.DetailView!.Distributions.Where(row => row.Longest.Phase == phase).ToArray();
            Assert.Equal(2, series.Length);
            Assert.Equal(10, Assert.Single(series, row => row.Longest.Role == FrameTimingRole.Draw).Statistics.Max);
            Assert.Equal(30, Assert.Single(series, row => row.Longest.Role == FrameTimingRole.Excluded).Statistics.Max);
            Assert.All(frozen.Details!.Records.Where(row => row.Phase == phase), row => Assert.Equal(FrameTimingRole.Draw, row.Role));
        }

        // A completed callback can be recycled before the lock rows it enclosed.
        var details = frozen.Details!;
        var missing = details.Records.Last(row => row.Phase == DetailPhase.OverlayCallback);
        var partial = FrameTimingDetailProjection.Create(
            details with { Records = details.Records.Remove(missing), Evicted = 1 }, frozen.Summary, TestContext.Current.CancellationToken);
        foreach (var phase in new[] { DetailPhase.FrameworkTry, DetailPhase.FrameworkHold })
        {
            var series = partial.Distributions.Where(row => row.Longest.Phase == phase).ToArray();
            Assert.Equal(10, Assert.Single(series, row => row.Longest.Role == FrameTimingRole.Draw).Statistics.Max);
            Assert.Equal(30, Assert.Single(series, row => row.Longest.Role == FrameTimingRole.Unknown).Statistics.Max);
        }

        void Callback(FrameTimingSpan decision, long end)
        {
            var overlay = recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw);
            overlay.RecordPoint(decision, decision == FrameTimingSpan.MainRejected ? FrameTimingTarget.Other : FrameTimingTarget.Display);
            var guard = FrameTimingDetail.Begin(DetailPhase.FrameworkTry, DetailGroup.Synchronization);
            var hold = FrameTimingDetail.BeginDetached(DetailPhase.FrameworkHold, DetailGroup.Synchronization);
            clock.AdvanceTo(end);
            guard.End();
            hold.End();
            overlay.End();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplayContributorsUsePriorAdmissionOrStayUnknown(bool admitted)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 16, captureCapacity: 16, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        var root = admitted ? recorder.Begin(FrameTimingSource.GameOverlay, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw) : default;
        clock.AdvanceTo(1010);
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Core }, out _));

        // An unlinked replay cannot borrow its source from an enclosing kernel operation.
        var kernel = admitted ? default : recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
        var entry = RecordEntry(recorder, root, default);
        var detail = FrameTimingDetail.BeginReplay(entry, default);
        var replay = root.Begin(FrameTimingSpan.MainReplay);
        FrameTimingDetail.Begin(DetailPhase.CustomCallback, DetailGroup.Renderer, DetailPass.Direct).End();
        replay.EndReplay(entry, default, clock.GetTimestamp(), FrameTimingOutcome.Completed, detail);
        root.End();
        kernel.End();
        clock.AdvanceTo(1020);
        Assert.True(recorder.StopCapture());
        var frozen = await WaitForFrozenAsync(recorder);
        var rows = frozen.Details!.Records.Where(row => row.Phase != DetailPhase.KernelPresent).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(entry.OperationId, rows[0].Link);
        Assert.Equal(rows[0].Id, rows[1].ParentId);
        Assert.All(rows, row =>
        {
            Assert.Equal(admitted ? FrameTimingSource.GameOverlay : FrameTimingSource.None, row.Source);
            Assert.Equal(admitted ? FrameTimingRole.Draw : FrameTimingRole.Unknown, row.Role);
        });
    }

    [Theory]
    [MemberData(nameof(ContributorBoundaries))]
    public async Task ContributorReturnsFailuresAndStallsSurviveAutomaticRecovery(string name)
    {
        var phase = Enum.Parse<DetailPhase>(name);
        var directory = Directory.CreateTempSubdirectory("contributor-");
        var path = Path.Combine(directory.FullName, "blocked.frametime");
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 16, captureCapacity: 32, captureClock: clock);
        var options = ManualOptions with { Details = DetailGroup.All, Duration = TimeSpan.FromSeconds(60) };
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(options, out var error, automaticExportPath: path), error);

        using var release = new ManualResetEventSlim();
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = Task.Factory.StartNew(() =>
        {
            var root = recorder.Begin(FrameTimingSource.KernelPresent, FrameTimingSpan.KernelPresent, out _);
            var step = root.Begin(FrameTimingSpan.Step);
            try
            {
                using var slow = FrameTimingDetail.Begin(phase, DetailGroup.All, ordinal: 10);
                clock.AdvanceTo(1025);
                slow.End();
                Assert.Throws<InvalidOperationException>((Action)(() =>
                {
                    using var failed = FrameTimingDetail.Begin(phase, DetailGroup.All, ordinal: 11);
                    throw new InvalidOperationException();
                }));

                clock.AdvanceTo(59000);
                using var stalled = FrameTimingDetail.Begin(phase, DetailGroup.All, ordinal: 12);
                ready.SetResult(Environment.CurrentManagedThreadId);
                Assert.True(release.Wait(Timeout));
                stalled.End();
            }
            finally
            {
                step.End();
                root.End();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            var thread = await ready.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            CompleteUpdate(recorder, clock);
            clock.AdvanceTo(61000);
            var capture = await WaitForFrozenAsync(recorder);
            Assert.True(SpinWait.SpinUntil(() => recorder.AutomaticExport is { IsCompleted: true }, Timeout));
            Assert.Null(recorder.AutomaticExport?.Error);
            var before = File.ReadAllBytes(path);
            var saved = FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture;
            Assert.Equal(FrameTimingCaptureStopReason.Deadline, saved.StopReason);
            Assert.Equal(61000, saved.Summary.CutoffTick);
            Assert.Equal<DetailRecord>(capture.Details!.Records, saved.Details!.Records);
            var records = saved.Details.Records;
            Assert.Equal(0, saved.Details.Pending);
            var parent = Assert.Single(records, row => row.Phase == DetailPhase.Step && row.Ordinal == -1);
            var children = records.Where(row => row.ParentId == parent.Id).OrderBy(row => row.Id).ToArray();
            Assert.Equal([10, 11, 12], children.Select(row => row.Ordinal));
            Assert.Equal([DetailResult.Completed, DetailResult.Failed, DetailResult.Unknown], children.Select(row => row.Result));
            Assert.Equal(25, children[0].EndTick - children[0].StartTick);
            Assert.Equal(0, children[2].EndTick);
            Assert.Equal(2000, saved.Summary.CutoffTick - children[2].StartTick);
            Assert.All(children, row =>
            {
                Assert.Equal(thread, row.ThreadId);
                Assert.Equal(phase, row.Phase);
                Assert.Equal(parent.RootId, row.RootId);
                Assert.Equal(FrameTimingSource.KernelPresent, row.Source);
                Assert.Equal(0, row.SnapshotId);
            });
            Assert.Contains(capture.DetailView!.Progress, row => row.ThreadId != thread && row.EndTick == 59001);
            Assert.DoesNotContain(capture.DetailView.Distributions, distribution =>
                distribution.Measurement == DetailMeasurement.Elapsed && distribution.Longest.Id == children[2].Id);
            Assert.False(worker.IsCompleted);
            release.Set();
            await worker.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal<DetailRecord>(records, recorder.FrozenCapture!.Details!.Records);
        }
        finally
        {
            release.Set();
            await worker.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ContributorWrapKeepsOpenCarryInAndCannotDisplaceSummary()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 8, captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Core, LeadIn = TimeSpan.FromSeconds(1) }, out _));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        var stalled = Task.Factory.StartNew(() =>
        {
            var root = BeginUpdate(recorder, out _);
            using var handler = FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, new("Before", 1));
            started.SetResult();
            Assert.True(gate.Wait(Timeout));
            handler.End();
            root.End();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await started.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(2000);
            var active = BeginUpdate(recorder, out _);
            for (var i = 0; i < 100; i++)
            {
                clock.AdvanceTo(2000 + i);
                FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, new("After", 2), i).End();
            }

            active.End();
            clock.AdvanceTo(2100);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            var details = frozen.Details!;
            Assert.True(frozen.Summary.CoverageComplete);
            Assert.Equal(2, frozen.Summary.Records.Count);
            Assert.True(details.Evicted > 0);
            Assert.InRange(details.RetainedFromTick, 2001, 2099);
            Assert.Equal(0, details.Dropped);
            Assert.Equal(0, details.Pending);
            var open = Assert.Single(details.Records, row => row.Phase == DetailPhase.PluginUpdateHandler && row.EndTick == 0);
            Assert.Equal(1000, open.StartTick);
            Assert.Equal("Before", details.Owners[open.Owner - 1].Label);
            Assert.Contains(details.Records, row => row.Id == open.ParentId && row.EndTick == 0);
            Assert.Contains(details.Records, row => row.Ordinal == 99 && row.EndTick == 2099);
        }
        finally
        {
            gate.Set();
            await stalled.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ContributorPendingReturnDoesNotEraseEntryOrInvalidateSummaryCompletion()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 8, captureCapacity: 8, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Core }, out _));
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        var worker = Task.Factory.StartNew(() =>
        {
            var root = BeginUpdate(recorder, out _);
            var handler = FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, new("Example", 10));
            CaptureClock.AfterNextTimestamp(() =>
            {
                sampled.SetResult();
                gate.Wait(Timeout);
            });
            handler.End();
            root.End();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await sampled.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            clock.AdvanceTo(1100);
            Assert.True(recorder.StopCapture());
            var frozen = await WaitForFrozenAsync(recorder);
            Assert.True(frozen.Summary.CompletionReadValidated);
            Assert.Equal(1, frozen.DetailView!.Pending);
            Assert.Empty(frozen.SlowCallbacks!.Records);
            Assert.Equal(1, frozen.SlowCallbacks.Lost);
            Assert.Contains(frozen.DetailView.Progress, row => row.Phase == DetailPhase.PluginUpdateHandler && row.EndTick == 0);
            Assert.False(recorder.TryStartCapture(ManualOptions, out _));
        }
        finally
        {
            gate.Set();
            await worker.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        }

        Assert.True(recorder.TryStartCapture(ManualOptions, out _));
        Assert.True(recorder.StopCapture());
        Assert.Null((await WaitForFrozenAsync(recorder)).Details);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayFillingSummaryCapacityPreservesTheSameContributorReturn(bool failed)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 3, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Core }, out _));
        var root = recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _);
        var snapshot = root.CreateSnapshot(clock.GetTimestamp());
        var entry = RecordEntry(recorder, root, snapshot);
        var detail = FrameTimingDetail.BeginReplay(entry, snapshot);
        var replay = root.Begin(FrameTimingSpan.MainReplay);
        var outcome = failed ? FrameTimingOutcome.Failed : FrameTimingOutcome.Completed;
        clock.AdvanceTo(1100);
        CaptureClock.AfterNextTimestamp(() => clock.AdvanceTo(1101));
        replay.EndReplay(entry, snapshot, 1000, outcome, detail);
        root.End(outcome);

        var frozen = await WaitForFrozenAsync(recorder);
        Assert.Equal(FrameTimingCaptureStopReason.Capacity, frozen.StopReason);
        var point = Assert.Single(frozen.Summary.Records, row => row.Span == FrameTimingSpan.CaptureReplayEntry);
        var elapsed = Assert.Single(frozen.Summary.Records, row => row.Span == FrameTimingSpan.MainReplay);
        var observed = Assert.Single(frozen.Details!.Records, row => row.Phase == DetailPhase.MainReplay);
        Assert.Equal(point.OperationId, observed.Link);
        Assert.Equal(outcome, point.Outcome);
        Assert.Equal(1100, elapsed.EndTick);
        Assert.Equal(elapsed.EndTick, observed.EndTick);
        Assert.Equal((DetailResult)point.Outcome, observed.Result);
        Assert.Equal(0, frozen.Details.Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayReturnInFlightAtCutoffIsUncertainWithOrWithoutAParent(bool paired)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 32, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Core }, out _));
        var root = paired ? recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _) : default;
        var entry = RecordEntry(recorder, root, default);
        var detail = FrameTimingDetail.BeginReplay(entry, default);
        var replay = root.Begin(FrameTimingSpan.MainReplay);
        CaptureClock.AfterNextTimestamp(() =>
        {
            clock.AdvanceTo(1100);
            Assert.True(recorder.StopCapture());
            Assert.True(SpinWait.SpinUntil(() => recorder.FrozenCapture is not null, Timeout));
        });
        replay.EndReplay(entry, default, 1000, FrameTimingOutcome.Completed, detail);
        root.End();

        var frozen = await WaitForFrozenAsync(recorder);
        Assert.Equal(1, frozen.Details!.Pending);
        var observed = Assert.Single(frozen.Details.Records, row => row.Phase == DetailPhase.MainReplay);
        Assert.Equal(0, observed.EndTick);
        Assert.Equal(DetailResult.Unknown, observed.Result);
        Assert.Equal(FrameTimingOutcome.Unknown, Assert.Single(frozen.Summary.Records, row => row.OperationId == observed.Link).Outcome);
    }

    [Fact]
    public void ContributorFreezeSkipsCompletedLeadInBeforeAllocatingAndKeepsCarryIn()
    {
        var clock = new CaptureClock();
        var buffer = new DetailBuffer(DetailGroup.Construction, 1, 1, clock, 4096);
        using var open = buffer.Begin(DetailPhase.Step);
        for (var i = 0; i < 3000; i++)
            buffer.Begin(DetailPhase.UiBuild).End();
        var crossing = buffer.Begin(DetailPhase.UiBuild);
        clock.AdvanceTo(2000);
        crossing.End();
        for (var i = 0; i < 1000; i++)
            buffer.Begin(DetailPhase.UiFinalize).End();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var frozen = buffer.Freeze(2000, 2001);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(1002, frozen.Records.Length);
        Assert.Equal(open.Id, frozen.Records[0].Id);
        Assert.Equal(0, frozen.Records[0].EndTick);
        Assert.Equal(1000, frozen.Records[1].StartTick);
        Assert.Equal(2000, frozen.Records[1].EndTick);
        Assert.True(allocated < 150_000, $"Allocated {allocated} bytes to freeze 1002 retained rows.");
    }

    [Fact]
    public async Task ContributorSnapshotsBindAtPublicationAndPreserveRepeatedAndUnknownReplay()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 64, captureCapacity: 64, captureClock: clock);
        Assert.True(recorder.SetEnabled(true));
        Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Core }, out _));
        var failed = recorder.Begin(FrameTimingSpan.Step, out _);
        failed.Begin(FrameTimingSpan.UiBuild).End(FrameTimingOutcome.Failed);
        failed.End(FrameTimingOutcome.Failed);
        recorder.Begin(FrameTimingSpan.Step, out _).End(FrameTimingOutcome.Suspended);
        var first = Publish();
        Replay(first, FrameTimingOutcome.Completed);
        clock.AdvanceTo(1800);
        Replay(first, FrameTimingOutcome.Failed);
        var second = Publish();
        Replay(second, FrameTimingOutcome.Completed);
        Replay(first with { SessionId = first.SessionId + 1 }, FrameTimingOutcome.Completed);
        clock.AdvanceTo(2000);
        Assert.True(recorder.StopCapture());
        var frozen = await WaitForFrozenAsync(recorder);
        var rows = frozen.Details!.Records;
        var steps = rows.Where(row => row.Phase == DetailPhase.Step).ToArray();
        Assert.Equal([0L, 0L, first.Id, second.Id], steps.Select(row => row.SnapshotId));
        Assert.Equal([steps[2].Id, steps[3].Id], rows.Where(row => row.Phase == DetailPhase.Publication).Select(row => row.ParentId));
        var replays = rows.Where(row => row.Phase == DetailPhase.MainReplay).ToArray();
        Assert.Equal([first.Id, first.Id, second.Id, 0L], replays.Select(row => row.SnapshotId));
        Assert.Equal(DetailResult.Failed, replays[1].Result);
        Assert.Equal(4, replays.Select(row => row.Link).Distinct().Count());
        Assert.All(replays, replay =>
        {
            var entry = Assert.Single(frozen.Summary.Records, row => row.Span == FrameTimingSpan.CaptureReplayEntry && row.OperationId == replay.Link);
            Assert.Equal(entry.SnapshotId ?? 0, replay.SnapshotId);
            Assert.Equal((DetailResult)entry.Outcome, replay.Result);
            Assert.Equal(replay.SnapshotId, Assert.Single(rows, row => row.ParentId == replay.Id).SnapshotId);
        });

        FrameTimingSnapshot Publish()
        {
            var step = recorder.Begin(FrameTimingSpan.Step, out _);
            var snapshot = step.CreateSnapshot(step.Begin(FrameTimingSpan.UiFinalize).End());
            step.RecordPublication(snapshot);
            step.End();
            return snapshot;
        }

        void Replay(FrameTimingSnapshot snapshot, FrameTimingOutcome outcome)
        {
            var root = recorder.Begin(FrameTimingSource.DxgiPresent, FrameTimingSpan.OverlayCallback, out _);
            var entry = RecordEntry(recorder, root, snapshot);
            var observed = FrameTimingDetail.BeginReplay(entry, snapshot);
            var replay = root.Begin(FrameTimingSpan.MainReplay);
            FrameTimingDetail.Begin(DetailPhase.CompositeLayer, DetailGroup.Renderer, DetailPass.CompositeWhole).End();
            replay.EndReplay(entry, snapshot, clock.GetTimestamp(), outcome, observed);
            root.End(outcome);
        }
    }

    [Fact]
    public async Task ContributorOwnerIdsSurviveDifferentCaptureOrdersAndResetWithTheSession()
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 8, captureCapacity: 16, captureClock: clock);
        var first = new DetailOwner("First", 7);
        var second = new DetailOwner("Second", 7 + DetailBuffer.MaxOwners);
        Assert.True(recorder.SetEnabled(true));
        var a = await Collect(first, second);
        var b = await Collect(second, first);
        Assert.Equal<DetailOwner>(a.Owners, b.Owners);
        Assert.Equal([1, 2], a.Records.Where(row => row.Owner > 0).Select(row => row.Owner));
        Assert.Equal([2, 1], b.Records.Where(row => row.Owner > 0).Select(row => row.Owner));
        Assert.True(recorder.SetEnabled(false));
        Assert.True(recorder.SetEnabled(true));
        Assert.Equal([second, first], (await Collect(second, first)).Owners);

        async Task<FrameTimingDetails> Collect(DetailOwner one, DetailOwner two)
        {
            Assert.True(recorder.TryStartCapture(ManualOptions with { Details = DetailGroup.Plugins }, out _));
            var root = BeginUpdate(recorder, out _);
            FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, one).End();
            FrameTimingDetail.BeginPlugin(DetailPhase.PluginUpdateHandler, two).End();
            root.End();
            clock.AdvanceTo(clock.GetTimestamp() + 1);
            Assert.True(recorder.StopCapture());
            return (await WaitForFrozenAsync(recorder)).Details!;
        }
    }

    [Fact]
    public void ContributorSaturationAndOwnerAmbiguityAreExplicit()
    {
        var clock = new CaptureClock();
        var buffer = new DetailBuffer(DetailGroup.All, 123, 456, clock, 3);
        using var first = buffer.Begin(DetailPhase.CustomCallback, plugin: new("Known", 1));
        using var ambiguous = buffer.Begin(DetailPhase.CustomCallback, plugin: new("Other", 1));
        using var unknown = buffer.Begin(DetailPhase.CustomCallback);
        var lost = buffer.Begin(DetailPhase.CustomCallback);
        Assert.Equal(0, lost.Id);
        var details = buffer.Freeze(1000, 1001);
        Assert.Equal(1, details.Dropped);
        Assert.Equal(0, details.Pending);
        Assert.Equal([1, -1, 0], details.Records.Select(row => row.Owner));
        Assert.Equal(new DetailOwner("Known", 1), Assert.Single(details.Owners));
    }

    [Fact]
    public void ContributorOwnerOverflowAndClockErrorsLeaveCallbacksUsable()
    {
        var buffer = new DetailBuffer(DetailGroup.All, 1, 1, new CaptureClock(), DetailBuffer.MaxOwners + 2);
        CaptureClock.BeforeNextTimestamp(() => throw new InvalidOperationException());
        Assert.Equal(0, buffer.Begin(DetailPhase.PluginDraw).Id);
        for (var i = 0; i <= DetailBuffer.MaxOwners; i++)
            buffer.Begin(DetailPhase.PluginDraw, plugin: new("Fixture", i + 1)).End();
        var last = buffer.Begin(DetailPhase.PluginDraw);
        CaptureClock.BeforeNextTimestamp(() => throw new InvalidOperationException());
        last.End();

        var details = buffer.Freeze(1000, 1001);
        Assert.Equal(DetailBuffer.MaxOwners, details.Owners.Length);
        Assert.Equal(1, details.Unmapped);
        Assert.Equal(1, details.Dropped);
        Assert.Equal(1, details.Pending);
        Assert.Equal(-2, details.Records[^2].Owner);
        Assert.Equal(0, details.Records[^1].EndTick);
    }
}
