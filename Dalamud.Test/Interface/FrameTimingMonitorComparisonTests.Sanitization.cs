using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Interface;

public sealed partial class FrameTimingMonitorComparisonTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConversionChecksTheInspectedBytesAgainOnRetryWhileMonitoringIsOff(bool truncate)
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-private-雪-");
        var path = Path.Combine(directory.FullName, "local-details.frametime");
        var copy = Path.Combine(directory.FullName, "share.frametime");
        var recorder = new FrameTimingRecorder(capacity: 32);
        var controller = NewController(recorder);
        var cancellation = TestContext.Current.CancellationToken;
        try
        {
            FrameTimingCaptureFile.Write(path, CreateCapture(20, "scene-A"));
            var original = await File.ReadAllBytesAsync(path, cancellation);
            var written = File.GetLastWriteTimeUtc(path);
            Assert.False(controller.TryConvertInspection(copy));
            var preview = await InspectAsync(controller, path);
            Assert.True(controller.CanConvertInspection);
            Assert.True(controller.TryConvertInspection(path));
            await PollComparisonAsync(controller);
            Assert.Same(preview, controller.Inspection);
            Assert.Null(controller.ConvertedCapturePath);
            var collision = Assert.IsType<string>(controller.ConversionError);
            Assert.Contains("No new copy was saved", collision);
            Assert.DoesNotContain("local-details", collision);
            Assert.Equal(original, await File.ReadAllBytesAsync(path, cancellation));

            // Replacing just the withheld text also changes the identity of the input.
            var replacement = (await File.ReadAllTextAsync(path, cancellation)).Replace("scene-A", "scene-B");
            await File.WriteAllTextAsync(path, truncate ? replacement[..^20] : replacement, cancellation);
            File.SetLastWriteTimeUtc(path, written);
            Assert.Equal(original.Length - (truncate ? 20 : 0), new FileInfo(path).Length);
            Assert.Equal(written, File.GetLastWriteTimeUtc(path));
            Assert.True(controller.TryConvertInspection(copy));
            Assert.Null(controller.ConversionError);
            await PollComparisonAsync(controller);
            Assert.Contains("Inspect", controller.ConversionError);
            Assert.Null(controller.Inspection);
            Assert.Null(controller.ConvertedCapturePath);
            Assert.False(controller.TryConvertInspection(copy));
            Assert.False(File.Exists(copy));

            if (truncate)
                await File.WriteAllTextAsync(path, replacement, cancellation);

            var inspected = await InspectAsync(controller, path);
            Assert.Equal("scene-B", inspected.Metadata.Notes.Workload);
            Assert.True(controller.TryConvertInspection(copy));
            Assert.Equal(copy, controller.ConversionDestination);
            Assert.Null(controller.ConvertedCapturePath);
            await PollComparisonAsync(controller);
            Assert.Null(controller.ConversionError);
            Assert.Equal(copy, controller.ConvertedCapturePath);
            Assert.Equal(replacement, await File.ReadAllTextAsync(path, cancellation));
            var shared = await InspectAsync(controller, copy);
            Assert.Null(controller.ConvertedCapturePath);
            Assert.True(shared.Metadata.IsSanitized);
            Assert.Equal(inspected.Metadata.CollectorVersion, shared.Metadata.CollectorVersion);
            Assert.Equal<FrameTimingComparisonCadence>(inspected.Cadence, shared.Cadence);
            Assert.False(controller.TryConvertInspection(copy + ".second"));
            Assert.False(controller.IsEnabled);
            Assert.False(controller.SanitizeCaptures);
            Assert.Null(controller.FrozenCapture);
        }
        finally
        {
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConversionKeepsItsSlotWhenCanceledWithIoBlocked(bool shutdown, bool alreadyPublished)
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-conversion-");
        var source = Path.Combine(directory.FullName, "source.frametime");
        var copy = Path.Combine(directory.FullName, "copy.frametime");
        var other = Path.Combine(directory.FullName, "other.frametime");
        var clock = new ManualCaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 32, captureClock: clock);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var cancellation = TestContext.Current.CancellationToken;
        var scheduler = new ThreadBoundTaskScheduler();
        var controller = new FrameTimingMonitorController(
            new DalamudConfiguration(), recorder, () => FrameTimingSource.DxgiPresent,
            hitchScheduler: scheduler,
            convertCapture: (path, digest, destination, token) =>
            {
                if (alreadyPublished)
                    FrameTimingCaptureFile.ConvertToSanitized(path, digest, destination, token, recorder.CaptureReviewShutdown);

                entered.TrySetResult(token);
                Assert.True(release.Wait(Timeout, cancellation));
                if (!alreadyPublished)
                    FrameTimingCaptureFile.ConvertToSanitized(path, digest, destination, token, recorder.CaptureReviewShutdown);
            });
        try
        {
            FrameTimingCaptureFile.Write(source, CreateCapture(20, "saved"));
            Assert.True(recorder.SetEnabled(true));
            var notes = new FrameTimingCaptureNotes("local", "machine", false);
            var frozen = await FreezeCaptureAsync(controller, recorder, clock, notes);
            await PollAsync(() => controller.RequestReadout(5, 60), () => controller.Readout is not null);
            var history = Assert.IsType<FrameTimingRange>(controller.Readout);
            await InspectAsync(controller, source);
            var hitch = new FrameTimingHitch(FrameTimingSource.FrameworkUpdate, history.StartTick, history.EndTick);
            controller.RequestHitch(history, hitch);
            Assert.False(controller.TryConvertInspection(copy));
            scheduler.Run();
            Assert.True(controller.TryConvertInspection(copy));
            var token = await entered.Task.WaitAsync(Timeout, cancellation);
            Assert.True(controller.IsConvertingInspection);
            Assert.False(controller.TryStartComparison());
            Assert.False(controller.TryConvertInspection(other));
            controller.StartCapture(TimeSpan.Zero, null, 60, notes);
            controller.ExportCapture(frozen, other, notes);
            controller.RequestReadout(10, 120);
            Assert.Same(history, controller.Readout);
            Assert.False(controller.HasCaptureWork);
            Assert.False(token.IsCancellationRequested);

            if (shutdown)
                controller.ShutdownComparison();
            else
                controller.SetComparisonPaths(source, copy);

            Assert.True(token.IsCancellationRequested);
            Assert.True(controller.IsCancelingComparison);
            Assert.True(controller.IsConvertingInspection);
            Assert.False(controller.TryStartComparison());
            Assert.Null(controller.ConvertedCapturePath);
            release.Set();
            await PollComparisonAsync(controller);
            Assert.False(controller.IsConvertingInspection);
            Assert.Null(controller.ConvertedCapturePath);
            Assert.Null(controller.ConversionError);
            Assert.Null(controller.ComparisonError);
            Assert.Equal(alreadyPublished, File.Exists(copy));
            if (alreadyPublished)
                Assert.True(FrameTimingCaptureFile.Read(copy, cancellation).IsSanitized);

            Assert.False(File.Exists(other));
            Assert.Same(history, controller.Readout);
            Assert.Same(frozen, controller.FrozenCapture);
            Assert.True(controller.IsEnabled);
            Assert.False(controller.SanitizeCaptures);
            Assert.Equal(!shutdown, controller.CanStartComparison);
        }
        finally
        {
            release.Set();
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            controller.StopReadout();
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ADiscardedFrozenExportCannotPublishItsResultForAnotherDestination()
    {
        var directory = Directory.CreateTempSubdirectory("dalamud-frozen-");
        var first = Path.Combine(directory.FullName, "first.frametime");
        var second = Path.Combine(directory.FullName, "next.frametime");
        var clock = new ManualCaptureClock();
        var recorder = new FrameTimingRecorder(capacity: 32, captureCapacity: 32, captureClock: clock);
        var controller = NewController(recorder);
        try
        {
            Assert.True(recorder.SetEnabled(true));
            var notes = new FrameTimingCaptureNotes("local", "machine", false);
            var frozen = await FreezeCaptureAsync(controller, recorder, clock, notes);
            var lifecycle = Assert.IsType<Lock>(CaptureLifecycle.GetValue(recorder));
            using (lifecycle.EnterScope())
            {
                controller.ExportCapture(frozen, first, notes);
                Assert.Equal(first, controller.ExportDestination);
                controller.ClearExportResult();
                Assert.True(controller.IsExportingCapture);
                Assert.Null(controller.ExportDestination);
            }

            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsExportingCapture);
            Assert.Null(controller.ExportedCapturePath);
            Assert.Null(controller.CaptureExportError);
            Assert.False(FrameTimingCaptureFile.Read(first, TestContext.Current.CancellationToken).IsSanitized);

            controller.SanitizeCaptures = true;
            var next = await FreezeCaptureAsync(controller, recorder, clock, notes);
            Assert.NotEqual(frozen.Identity, next.Identity);
            Assert.True(next.Options.Sanitize);
            controller.SanitizeCaptures = false;
            controller.ExportCapture(next, second, notes);
            Assert.True(controller.ExportSanitized);
            Assert.Null(controller.ExportedCapturePath);
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsExportingCapture);
            Assert.Equal(second, controller.ExportedCapturePath);
            Assert.True(FrameTimingCaptureFile.Read(second, TestContext.Current.CancellationToken).IsSanitized);
            Assert.Equal(notes, next.Options.Notes);
        }
        finally
        {
            await PollAsync(controller.UpdateCaptureControls, () => !controller.IsExportingCapture);
            recorder.Shutdown();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReadingFailsPrivatelyBeforeTheHeaderAndClearsTheLastSuccessfulLabel()
    {
        const string privatePath = "入力-雪.frametime";
        var recorder = new FrameTimingRecorder(capacity: 32);
        var fail = false;
        var controller = NewController(recorder, (path, _) =>
            fail && path == privatePath
                ? throw new IOException("private outer", new InvalidDataException("private inner"))
                : FrameTimingCaptureComparison.Analyze(CreateCapture(20, "local")));
        try
        {
            await InspectAsync(controller, privatePath);
            fail = true;
            Assert.True(controller.TryStartComparison());
            Assert.Null(controller.Inspection);
            await AssertPrivateFailureAsync("Capture");
            controller.SetComparisonPaths(privatePath, "ok");
            Assert.True(controller.TryStartComparison());
            await AssertPrivateFailureAsync("Baseline");
            controller.SetComparisonPaths("ok", privatePath);
            Assert.True(controller.TryStartComparison());
            await AssertPrivateFailureAsync("Candidate");
            fail = false;
            Assert.True(controller.TryStartComparison());
            await PollComparisonAsync(controller);
            Assert.Null(controller.ComparisonError);
            Assert.NotNull(controller.Comparison);
        }
        finally
        {
            controller.ShutdownComparison();
            await PollComparisonAsync(controller);
            recorder.Shutdown();
        }

        async Task AssertPrivateFailureAsync(string input)
        {
            await PollComparisonAsync(controller);
            var error = Assert.IsType<string>(controller.ComparisonError);
            Assert.StartsWith(input + ":", error);
            Assert.DoesNotContain(privatePath, error);
            Assert.DoesNotContain("private", error);
            Assert.Contains("Check", error);
            Assert.Null(controller.Comparison);
            Assert.Null(controller.Inspection);
        }
    }

    private static async Task<FrameTimingCaptureProjection> InspectAsync(FrameTimingMonitorController controller, string path)
    {
        controller.SetInspectionPath(path);
        Assert.True(controller.TryStartComparison());
        await PollComparisonAsync(controller);
        Assert.Null(controller.ComparisonError);
        return Assert.IsType<FrameTimingCaptureProjection>(controller.Inspection);
    }
}
