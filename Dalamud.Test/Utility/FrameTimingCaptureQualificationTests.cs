using System;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public class FrameTimingCaptureQualificationTests
{
    private const long Armed = 100;
    private const long Start = 200;
    private const long Cutoff = 300;

    [Fact]
    public void StalledReplayOfPreCloseSnapshotIsAffectedWithoutLaterPublication()
    {
        var evidence = Analyze(
            [Point(FrameTimingSpan.CaptureControlsVisible, 110), Point(FrameTimingSpan.CaptureControlsHidden, 120)],
            [Replay(210, 1, 119)]);

        Assert.Equal(FrameTimingCaptureQualificationStatus.Affected, evidence.Status);
        Assert.Equal(120, evidence.ObservedCloseTick);
        Assert.Null(evidence.PublicationTick);
        Assert.Equal(1, evidence.ReplayEntries);
    }

    [Fact]
    public void ReplayingTheSnapshotThatClosedTheControlsStillCountsAsAffected()
    {
        var evidence = Analyze(
            [Point(FrameTimingSpan.CaptureControlsHidden, 120)],
            [Replay(210, 1, 125) with { HasCaptureControls = true }]);

        Assert.Equal(FrameTimingCaptureQualificationStatus.Affected, evidence.Status);
    }

    [Fact]
    public void VerifiedHiddenPublicationBeforeStartQualifiesFreshRendererEntries()
    {
        var evidence = Analyze(
            [Point(FrameTimingSpan.CaptureControlsHidden, 120), HiddenPublication(190, 2, 130)],
            [Replay(200, 2, 180), Replay(240, 4, 230), Replay(Cutoff, 1, 110)]);

        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, evidence.Status);
        Assert.Equal(120, evidence.ObservedCloseTick);
        Assert.Equal(2, evidence.VerifiedSnapshotId);
        Assert.Equal(190, evidence.PublicationTick);
        Assert.Equal(2, evidence.ReplayEntries);
    }

    [Fact]
    public void HiddenPublicationThatContainsCaptureControlsCannotQualifyReplay()
    {
        var evidence = Analyze(
            [HiddenPublication(190, 2, 130) with { HasCaptureControls = true }],
            [Replay(210, 2, 180)]);

        Assert.Equal(FrameTimingCaptureQualificationStatus.Unknown, evidence.Status);
        Assert.Null(evidence.VerifiedSnapshotId);
        Assert.Null(evidence.PublicationTick);
        Assert.Equal(1, evidence.ReplayEntries);
    }

    [Theory]
    [InlineData(24, 40, 159, false)]
    [InlineData(24, 40, 160, true)]
    [InlineData(24, 24, 161, false)]
    [InlineData(24, 0, 161, true)]
    [InlineData(0, 24, 161, true)]
    public void HiddenBuildMustFollowVisibleEvidenceInTickAndGeneration(
        int visibleGeneration, int hiddenGeneration, int hiddenBuildTick, bool qualifies)
    {
        var evidence = Analyze(
            [Point(FrameTimingSpan.CaptureControlsVisible, 160) with { ControlsGeneration = visibleGeneration },
             HiddenPublication(190, 2, hiddenBuildTick) with { ControlsGeneration = hiddenGeneration }],
            [Replay(210, 2, 180)]);

        Assert.Equal(qualifies ? FrameTimingCaptureQualificationStatus.Qualified : FrameTimingCaptureQualificationStatus.Affected, evidence.Status);
        Assert.Equal(qualifies ? 2L : null, evidence.VerifiedSnapshotId);
    }

    [Fact]
    public void LegacyVisiblePointDoesNotMaskAConflictingKnownGeneration()
    {
        var evidence = Analyze(
            [Point(FrameTimingSpan.CaptureControlsVisible, 150) with { ControlsGeneration = 24 },
             Point(FrameTimingSpan.CaptureControlsVisible, 160),
             HiddenPublication(190, 2, 161) with { ControlsGeneration = 24 }],
            [Replay(210, 2, 180)]);

        Assert.Equal(FrameTimingCaptureQualificationStatus.Affected, evidence.Status);
        Assert.Null(evidence.VerifiedSnapshotId);
    }

    [Theory]
    [InlineData(nameof(FrameTimingSpan.CaptureHiddenPublication), 181, false)]
    [InlineData(nameof(FrameTimingSpan.CaptureReplayEntry), 181, false)]
    [InlineData(nameof(FrameTimingSpan.MainReplay), 181, false)]
    [InlineData(nameof(FrameTimingSpan.CaptureReplayEntry), 180, true)]
    [InlineData(null, 181, true)]
    public void HiddenPublicationCannotQualifyWhenControlsObservationFollowsFinalization(string? ageSource, int hiddenBuildTick, bool qualifies)
    {
        var hidden = HiddenPublication(190, 2, hiddenBuildTick) with
        {
            SnapshotAgeTicks = ageSource == nameof(FrameTimingSpan.CaptureHiddenPublication) ? 10 : null,
        };
        var replay = Replay(210, 2, 180) with
        {
            SnapshotAgeTicks = ageSource == nameof(FrameTimingSpan.CaptureReplayEntry) ? 30 : null,
        };
        ImmutableArray<FrameTimingRecord> records = [replay];
        if (ageSource == nameof(FrameTimingSpan.MainReplay))
        {
            records = records.Add(new(2, 211, 214, 1, FrameTimingSource.None, FrameTimingSpan.MainReplay,
                                      FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed, SnapshotId: 2, SnapshotAgeTicks: 31));
        }

        var evidence = Analyze([Point(FrameTimingSpan.CaptureControlsHidden, 130), hidden], records);

        Assert.Equal(qualifies ? FrameTimingCaptureQualificationStatus.Qualified : FrameTimingCaptureQualificationStatus.Unknown, evidence.Status);
        Assert.Equal(qualifies ? 2L : null, evidence.VerifiedSnapshotId);
        Assert.Equal(1, evidence.ReplayEntries);
    }

    [Fact]
    public void ReplayOfOlderSnapshotIdIsAffectedEvenWithUnknownUiAge()
    {
        var evidence = Analyze(
            [HiddenPublication(190, 2, 130)],
            [Point(FrameTimingSpan.CaptureReplayEntry, 210) with { SnapshotId = 1 }]);

        Assert.Equal(FrameTimingCaptureQualificationStatus.Affected, evidence.Status);
    }

    [Theory]
    [InlineData(0, true, true, 2)]
    [InlineData(Start, true, true, 2)]
    [InlineData(190, false, true, 2)]
    [InlineData(190, true, false, 2)]
    [InlineData(190, true, true, -1)]
    [InlineData(190, true, true, 0)]
    public void MissingPublicationReplayOrCoverageIsUnknown(long publication, bool leadInComplete, bool recordComplete, long snapshot)
    {
        var before = publication is > 0 and < Start ? ImmutableArray.Create(HiddenPublication(publication, 2, 130)) : [];
        var timed = ImmutableArray.CreateBuilder<FrameTimingRecord>();
        if (publication >= Start)
            timed.Add(HiddenPublication(publication, 2, 130));

        if (snapshot >= 0)
            timed.Add(Replay(210, snapshot, 180));

        var evidence = Analyze(before, timed.ToImmutable(), leadInComplete, recordComplete);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Unknown, evidence.Status);
    }

    [Fact]
    public void ReopenInvalidatesEarlierLeadInPublicationAndIsAffectedDuringRange()
    {
        var before = ImmutableArray.Create(
            HiddenPublication(150, 2, 120),
            Point(FrameTimingSpan.CaptureControlsVisible, 160),
            Point(FrameTimingSpan.CaptureControlsHidden, 180));

        Assert.Equal(FrameTimingCaptureQualificationStatus.Unknown, Analyze(before, [Replay(210, 3, 190)]).Status);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Affected, Analyze(
            before, [Point(FrameTimingSpan.CaptureControlsVisible, 210)], recordComplete: false).Status);
    }

    [Fact]
    public void ObservedMonitorWorkIsAffectedEvenWithFreshReplayAndCoverageLoss()
    {
        var evidence = Analyze(
            [HiddenPublication(190, 2, 130)],
            [Replay(210, 2, 180), Point(FrameTimingSpan.CaptureMonitorActivity, 220)],
            recordComplete: false);

        Assert.Equal(FrameTimingCaptureQualificationStatus.Affected, evidence.Status);
    }

    [Fact]
    public void LeadInAnalysisStillActiveAtStartAffectsCaptureWithoutFurtherSteps()
    {
        var leadIn = ImmutableArray.Create(Point(FrameTimingSpan.CaptureLiveAnalysisActive, 110), HiddenPublication(190, 2, 130));
        var replays = ImmutableArray.Create(Replay(210, 2, 180));

        Assert.Equal(FrameTimingCaptureQualificationStatus.Affected, Analyze(leadIn, replays).Status);
        Assert.Equal(FrameTimingCaptureQualificationStatus.Qualified, Analyze(
            leadIn.Add(Point(FrameTimingSpan.CaptureLiveAnalysisIdle, 195)), replays).Status);
    }

    [Theory]
    [InlineData(0, null, true, nameof(FrameTimingCaptureQualificationStatus.Qualified))]
    [InlineData(1, null, true, nameof(FrameTimingCaptureQualificationStatus.Affected))]
    [InlineData(0, nameof(FrameTimingSpan.CaptureLiveAnalysisActive), true, nameof(FrameTimingCaptureQualificationStatus.Affected))]
    [InlineData(0, nameof(FrameTimingSpan.CaptureMonitorActivity), false, nameof(FrameTimingCaptureQualificationStatus.Affected))]
    [InlineData(0, null, false, nameof(FrameTimingCaptureQualificationStatus.Unknown))]
    public void AnalysisIdleAtInclusiveStartClearsOnlyLeadInCarryover(
        int idleOffset, string? observedActivity, bool recordComplete, string expectedStatus)
    {
        var leadIn = ImmutableArray.Create(Point(FrameTimingSpan.CaptureLiveAnalysisActive, 110), HiddenPublication(190, 2, 130));
        var records = ImmutableArray.Create(Point(FrameTimingSpan.CaptureLiveAnalysisIdle, Start + idleOffset) with { OperationId = 3 },
                                            Replay(210, 2, 180) with { OperationId = 5 });
        if (observedActivity is not null)
            records = records.Insert(1, Point(Enum.Parse<FrameTimingSpan>(observedActivity), Start) with { OperationId = 4 });

        var evidence = Analyze(leadIn, records, recordComplete: recordComplete);

        Assert.Equal(Enum.Parse<FrameTimingCaptureQualificationStatus>(expectedStatus), evidence.Status);
        Assert.Equal(1, evidence.ReplayEntries);
    }

    [Fact]
    public void KnownVisibleControlsContinuingFromLeadInAreAffectedWithoutFurtherFrames()
    {
        var evidence = Analyze([Point(FrameTimingSpan.CaptureControlsVisible, 110)], []);

        Assert.Equal(FrameTimingCaptureQualificationStatus.Affected, evidence.Status);
    }

    [Theory]
    [InlineData(true, 12000, true)]
    [InlineData(false, 12000, false)]
    [InlineData(true, 11000, false)]
    public async Task RecordedCloseProvesVisibilityOnlyWhenPreviouslyVisibleAndInsideMeasurement(bool previouslyVisible, int closeTick, bool affected)
    {
        var clock = new CaptureClock();
        var recorder = new FrameTimingRecorder(captureCapacity: 16, captureClock: clock);
        var controls = new FrameTimingCaptureControls(recorder);
        if (previouslyVisible)
            controls.Initialize(debugMenuOpen: true);

        Assert.True(recorder.SetEnabled(true));
        var options = new FrameTimingCaptureOptions(TimeSpan.FromSeconds(1), null,
            new(60, FrameTimingSource.DxgiPresent, false, false, "test", null, null), new("fixture", "test", false));
        Assert.True(recorder.TryStartCapture(options, out var error), error);

        clock.AdvanceTo(closeTick);
        controls.SetDebugMenuOpen(false);
        clock.AdvanceTo(closeTick + 20);
        var publication = recorder.Begin(FrameTimingSpan.Step, out _);
        var snapshot = publication.CreateSnapshot(clock.GetTimestamp());
        Assert.True(publication.RecordCapturePoint(FrameTimingSpan.CaptureHiddenPublication, snapshot, controlsClosedTick: closeTick,
                                                   controlsGeneration: FrameTimingCaptureControls.GetGeneration(controls.State)));
        publication.End();

        clock.AdvanceTo(13000);
        using (var replay = recorder.BeginCapturePoint())
            Assert.True(replay.Record(FrameTimingSpan.CaptureReplayEntry, snapshot));

        clock.AdvanceTo(14000);
        Assert.True(recorder.StopCapture());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (recorder.FrozenCapture is null)
            await Task.Delay(1, timeout.Token);

        var capture = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
        Assert.Equal(11000, capture.Summary.RetainedFromTick);
        Assert.True(capture.LeadInCoverageComplete);
        Assert.True(capture.Summary.CoverageComplete);
        Assert.Empty(capture.LeadInEvidence);
        Assert.Contains(capture.Summary.Records, record => record.Span == FrameTimingSpan.CaptureControlsHidden && record.StartTick == closeTick);
        Assert.Equal(affected ? FrameTimingCaptureQualificationStatus.Affected : FrameTimingCaptureQualificationStatus.Unknown,
                     capture.Qualification.Status);

        var directory = Directory.CreateTempSubdirectory("DalamudControlClose");
        var path = Path.Combine(directory.FullName, "capture.frametime");
        try
        {
            FrameTimingCaptureFile.Write(path, capture);
            Assert.Equal(capture.Qualification, FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken).Capture.Qualification);
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    private static FrameTimingCaptureQualification Analyze(
        ImmutableArray<FrameTimingRecord> leadIn, ImmutableArray<FrameTimingRecord> records, bool leadInComplete = true, bool recordComplete = true)
    {
        var summary = new FrameTimingSummary(1, Start, Start, Cutoff, Cutoff, false, 64, 0, 0, 0, recordComplete,
            FrameTimingHistory.Create(records.AsSpan(), null), []);
        return FrameTimingCaptureQualification.Analyze(Armed, summary, leadIn, leadInComplete);
    }

    private static FrameTimingRecord Point(FrameTimingSpan span, long tick) =>
        new(1, tick, tick, 1, FrameTimingSource.None, span, FrameTimingRecordKind.Point);

    private static FrameTimingRecord HiddenPublication(long tick, long snapshot, long hiddenSince) =>
        Point(FrameTimingSpan.CaptureHiddenPublication, tick) with { SnapshotId = snapshot, ControlsClosedTick = hiddenSince };

    private static FrameTimingRecord Replay(long tick, long snapshot, long rendered) =>
        Point(FrameTimingSpan.CaptureReplayEntry, tick) with { SnapshotId = snapshot > 0 ? snapshot : null, SnapshotAgeTicks = tick - rendered };

    private sealed class CaptureClock : TimeProvider
    {
        private long timestamp = 10000;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Volatile.Read(ref this.timestamp);

        internal void AdvanceTo(long tick) => Volatile.Write(ref this.timestamp, tick);
    }
}
