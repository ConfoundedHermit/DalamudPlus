using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingRouteHistoryTests
{
    private static readonly ReShadeRoute Game = new(SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Game, RouteReason.Observing);
    private static readonly ReShadeRoute Late = Game with { Route = PresentationRoute.Late, Reason = RouteReason.Ready };

    [Fact]
    public async Task LeadInChangesEstablishTheMeasuredRouteWithoutChangingArmingSettings()
    {
        var clock = new Clock();
        var recorder = new FrameTimingRecorder(capacity: 16, captureCapacity: 16, captureClock: clock);
        recorder.SetRoute(Game);
        Assert.True(recorder.SetEnabled(true));
        var options = new FrameTimingCaptureOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
            new(60, Game.Source, false, false, "test", null, null), new("", "", false));
        Assert.True(recorder.TryStartCapture(options, out var error), error);
        clock.Now = 1500;
        recorder.SetRoute(Late);
        RecordDelivery(recorder, Late);
        clock.Now = 2000;
        RecordDelivery(recorder, Late);
        clock.Now = 2100;
        RecordDelivery(recorder, Late);
        clock.Now = 4000;
        recorder.SetRoute(Game);
        RecordDelivery(recorder, Game);
        recorder.StopCapture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (recorder.CaptureStatus != null)
            await Task.Delay(5, timeout.Token);
        var frozen = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
        Assert.Equal(Game, frozen.Options.Settings.Route);
        Assert.Equal(Game.Source, frozen.Options.Settings.EffectivePresentationSource);
        Assert.Equal(new FrameTimingRouteChange(2000, Late), Assert.Single(frozen.Summary.Routes!.Changes));
        var range = FrameTimingRange.Create(frozen.Summary, 2000, 4000, 60, null, TestContext.Current.CancellationToken);
        Assert.False(range.Presentation.Mixed);
        Assert.Equal(Late.Source, range.Presentation.Source);
        Assert.Equal(2, range.Presentation.Deliveries);
        Assert.Equal(2, range.Presentation.Admissions);
        Assert.Equal(Late, range.Presentation.End);
    }

    [Fact]
    public async Task TransitionSampledBeforeStopRemainsEligibleUntilFreeze()
    {
        var clock = new Clock();
        var options = new FrameTimingCaptureOptions(TimeSpan.Zero, null,
            new(60, Game.Source, false, false, "test", null, null), new("", "", false));
        var capture = new FrameTimingActiveCapture(1, options, 1, 16, clock);
        var gate = new Lock();
        capture.StartRoutes(gate, Game);
        capture.Arm();
        using (gate.EnterScope())
        {
            // Stop wins publication after the clock sample but before the transition append.
            Assert.True(capture.RequestStop(1020, FrameTimingCaptureStopReason.Manual));
            capture.RecordRoute(1010, Late);
            capture.RecordRoute(1020, Game);
        }

        var frozen = await capture.FinalizeAsync();
        Assert.Equal<FrameTimingRouteChange>([new(1000, Game), new(1010, Late)], frozen.Summary.Routes!.Changes);
    }

    [Fact]
    public void LiveCacheFollowsTransitionsWithoutNewCallbacksAndKeepsTheStoppedRouteAfterEviction()
    {
        var clock = new Clock();
        var recorder = new FrameTimingRecorder(capacity: 8, captureClock: clock);
        recorder.SetRoute(Game);
        Assert.True(recorder.SetEnabled(true));
        clock.Now++;
        var initial = recorder.ReadSummary()!;
        Assert.Equal(Game, Assert.Single(initial.Routes!.Changes).State);
        recorder.SetRoute(Late);
        clock.Now++;
        var switched = recorder.ReadSummary(previousSummary: initial)!;
        Assert.Same(initial.Records, switched.Records);
        Assert.Equal(Late, switched.Routes!.Changes.Last().State);
        Assert.NotSame(initial.Cadence[0], switched.Cadence[0]);
        for (var i = 0; i < 4; i++)
        {
            clock.Now++;
            RecordDelivery(recorder, Late);
        }

        clock.Now++;
        Assert.True(recorder.SetEnabled(false));
        var stopped = recorder.ReadSummary()!;
        Assert.True(stopped.EvictedRecords > 0);
        Assert.Equal(new FrameTimingRouteChange(stopped.RetainedFromTick, Late), Assert.Single(stopped.Routes!.Changes));
        recorder.SetRoute(Game);
        clock.Now++;
        var cached = recorder.ReadSummary(previousSummary: stopped)!;
        Assert.Same(stopped.Routes, cached.Routes);
        Assert.Same(stopped.Cadence[0], cached.Cadence[0]);
        var range = FrameTimingRange.Create(cached, cached.RetainedFromTick, cached.CutoffTick, 60, null, TestContext.Current.CancellationToken);
        Assert.Equal(Late.Source, range.Presentation.Source);
        Assert.Equal(2, range.Presentation.Deliveries);
        Assert.Equal(1, range.Cadence.Single(row => row.Source == Late.Source).Samples.Statistics.Count);
    }

    [Fact]
    public void LosingRouteHistoryDoesNotRelabelEarlierRecordsOrHideTheKnownSuffix()
    {
        var clock = new Clock();
        var recorder = new FrameTimingRecorder(capacity: 8, captureClock: clock);
        recorder.SetRoute(Late);
        Assert.True(recorder.SetEnabled(true));
        RecordDelivery(recorder, Late);
        clock.Now++;
        var initial = recorder.ReadSummary()!;

        // More route changes than CPU records. Only the route ring loses its starting state.
        for (var i = 0; i < 4; i++)
        {
            recorder.SetRoute(Game);
            clock.Now++;
            recorder.SetRoute(Late);
            clock.Now++;
        }

        var disabled = Game with { Reason = RouteReason.Disabled, Strikes = 2 };
        recorder.SetRoute(disabled);
        var fallbackStart = clock.Now;
        RecordDelivery(recorder, disabled);
        clock.Now++;
        Assert.True(recorder.SetEnabled(false));
        var stopped = recorder.ReadSummary(previousSummary: initial)!;
        recorder.SetRoute(Game);
        clock.Now++;
        var cached = recorder.ReadSummary(previousSummary: stopped)!;
        Assert.Equal(0, cached.EvictedRecords);
        Assert.Same(stopped.Routes, cached.Routes);
        var all = FrameTimingRange.Create(cached, cached.RetainedFromTick, cached.CutoffTick, 60, null, TestContext.Current.CancellationToken);
        Assert.True(all.Presentation.Uncertain);
        Assert.Null(all.Presentation.Start);
        Assert.Equal(disabled, all.Presentation.End);
        var suffix = FrameTimingRange.Create(cached, fallbackStart, cached.CutoffTick, 60, null, TestContext.Current.CancellationToken);
        Assert.False(suffix.Presentation.Uncertain);
        Assert.Equal(Game.Source, suffix.Presentation.Source);
        Assert.Equal((RouteReason.Disabled, 1), Assert.Single(suffix.Presentation.Fallbacks));
    }

    private static void RecordDelivery(FrameTimingRecorder recorder, ReShadeRoute route)
    {
        var draw = recorder.Begin(route.Source, FrameTimingSpan.OverlayCallback, out _, FrameTimingRole.Draw);
        draw.RecordPoint(FrameTimingSpan.MainDelivery, FrameTimingTarget.Display);
        draw.RecordPoint(FrameTimingSpan.MainReadyAttempt, FrameTimingTarget.Display);
        draw.End(target: FrameTimingTarget.Display);
    }

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; } = 1000;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => this.Now;
    }
}
