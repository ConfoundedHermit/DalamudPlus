using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingAutomaticExportTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly FrameTimingCaptureOptions Timed = new(
        TimeSpan.Zero, TimeSpan.FromSeconds(60), new(90, FrameTimingSource.DxgiPresent, false, true, "15.0.0.1", "rev", null),
        new("arm workload", "arm machine", false));

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("dalamud-automatic-export-");
    private readonly ManualClock clock = new();

    private string Destination => Path.Combine(this.directory.FullName, "automatic.frametime");

    [Fact]
    public async Task AutomaticExportDefaultsOffAndOnlyAppliesToTheRequestedRun()
    {
        var writes = 0;
        var recorder = this.CreateRecorder(() => Interlocked.Increment(ref writes));
        Assert.True(recorder.TryStartCapture(Timed, out var error), error);
        Assert.True(recorder.StopCapture());
        await WaitForIdleAsync(recorder);
        Assert.Null(recorder.AutomaticExport);
        Assert.Empty(this.directory.GetFileSystemInfos());
        Assert.Equal(0, writes);

        var destination = Path.Combine(this.directory.FullName, ".", "automatic.frametime");
        Assert.True(recorder.TryStartCapture(Timed, out error, automaticExportPath: destination), error);
        var armed = Assert.IsType<FrameTimingAutomaticExport>(recorder.AutomaticExport);
        Assert.False(armed.IsCompleted);
        Assert.Null(armed.Error);
        Assert.Equal(this.Destination, armed.Path);
        Assert.Empty(this.directory.GetFileSystemInfos());
        this.clock.SetTick(1250);
        Assert.True(recorder.StopCapture());
        await WaitForIdleAsync(recorder);

        var frozen = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
        Assert.Equal(frozen.Identity, armed.CaptureId);
        Assert.Equal(armed with { IsCompleted = true }, recorder.AutomaticExport);
        Assert.Equal(Timed, FrameTimingCaptureFile.Read(this.Destination, TestContext.Current.CancellationToken).Capture.Options);
        var contents = File.ReadAllText(this.Destination);
        Assert.DoesNotContain("automatic.frametime", contents);
        Assert.DoesNotContain(this.directory.Name, contents);

        Assert.True(recorder.TryStartCapture(Timed, out error), error);
        Assert.Null(recorder.AutomaticExport);
        Assert.True(recorder.StopCapture());
        await WaitForIdleAsync(recorder);
        Assert.Single(this.directory.GetFileSystemInfos());
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task ExhaustedRouteStoragePreservesUncertaintyThroughAutomaticExportAndSharing()
    {
        var recorder = this.CreateRecorder();
        var game = new ReShadeRoute(SwapChainOrder.ReShadeAboveNvPresent, PresentationRoute.Game, RouteReason.NoRuntime,
                                    Policy: CallbackPolicy.Direct, Capability: ReShadeCapability.Full, Recognized: true,
                                    NvPresent: NvPresentDetector.DetectionResult.Detected);
        var late = game with { Route = PresentationRoute.Late, Reason = RouteReason.Ready };
        recorder.SetRoute(game);
        Assert.True(recorder.TryStartCapture(Timed, out var error, automaticExportPath: this.Destination), error);
        for (var i = 1; i <= FrameTimingRoutes.MaximumChanges + 1; i++)
        {
            this.clock.SetTick(1000 + i);
            recorder.SetRoute(i % 2 == 0 ? game : late);
        }

        this.clock.SetTick(61000);
        recorder.StopCapture();
        await WaitForIdleAsync(recorder);
        Assert.Null(recorder.AutomaticExport!.Error);
        var token = TestContext.Current.CancellationToken;
        var (document, digest) = FrameTimingCaptureFile.ReadForInspection(this.Destination, token);
        var routes = Assert.IsType<FrameTimingRoutes>(document.Capture.Summary.Routes);
        Assert.Equal(FrameTimingRoutes.MaximumChanges, routes.Changes.Length);
        Assert.Equal(1000 + FrameTimingRoutes.MaximumChanges, routes.UncertainFromTick);
        Assert.Equal(game, document.Capture.Options.Settings.Route);
        Assert.Equal(late, routes.Changes[1].State);
        var shared = Path.Combine(this.directory.FullName, "shared.frametime");
        FrameTimingCaptureFile.ConvertToSanitized(this.Destination, digest, shared, token);
        var copy = FrameTimingCaptureFile.Read(shared, token);
        var shifted = Assert.IsType<FrameTimingRoutes>(copy.Capture.Summary.Routes);
        Assert.Equal(game, copy.Capture.Options.Settings.Route);
        Assert.Equal(1, shifted.Changes[0].Tick);
        Assert.Equal(2, shifted.Changes[1].Tick);
        Assert.Equal(1 + FrameTimingRoutes.MaximumChanges, shifted.UncertainFromTick);
        Assert.True(FrameTimingCaptureComparison.Inspect(shared, token).Metadata.Presentation.Uncertain);
        Assert.True(FrameTimingCaptureComparison.Inspect(this.Destination, token).Metadata.Presentation.Uncertain);
    }

    [Fact]
    public async Task InvalidSetupPreservesFrozenDataAndThePreviousResult()
    {
        var recorder = this.CreateRecorder();
        Assert.True(recorder.TryStartCapture(Timed, out var error, automaticExportPath: this.Destination), error);
        Assert.True(recorder.StopCapture());
        await WaitForIdleAsync(recorder);
        var previous = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
        var result = Assert.IsType<FrameTimingAutomaticExport>(recorder.AutomaticExport);
        Assert.Null(result.Error);
        var original = File.ReadAllBytes(this.Destination);

        Assert.False(recorder.TryStartCapture(Timed with { Duration = null }, out error, automaticExportPath: this.Destination));
        Assert.Contains("timed", error);
        string[] invalid =
        [
            "", "  ", "invalid\0path", new('x', 4097), this.directory.FullName, this.Destination,
            Path.Combine(this.directory.FullName, "missing", "capture.frametime"),
            Path.Combine(this.directory.FullName, "COM1.frametime"),
        ];
        foreach (var path in invalid)
        {
            Assert.False(recorder.TryStartCapture(Timed, out error, automaticExportPath: path));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.Null(recorder.CaptureStatus);
            Assert.Same(previous, recorder.FrozenCapture);
            Assert.Same(result, recorder.AutomaticExport);
        }

        Assert.Single(this.directory.GetFileSystemInfos());
        Assert.Equal(original, File.ReadAllBytes(this.Destination));
    }

    [Theory]
    [InlineData((int)FrameTimingCaptureStopReason.Manual, 1250, false)]
    [InlineData((int)FrameTimingCaptureStopReason.Disabled, 1250, false)]
    [InlineData((int)FrameTimingCaptureStopReason.Capacity, 1251, false)]
    [InlineData((int)FrameTimingCaptureStopReason.Deadline, 61000, false)]
    [InlineData((int)FrameTimingCaptureStopReason.Manual, 1250, true)]
    [InlineData((int)FrameTimingCaptureStopReason.Disabled, 1250, true)]
    [InlineData((int)FrameTimingCaptureStopReason.Capacity, 1251, true)]
    [InlineData((int)FrameTimingCaptureStopReason.Deadline, 61000, true)]
    public async Task WinningCutoffIsExportedExactlyOnce(int stopReason, long expectedCutoff, bool sanitize)
    {
        var writes = 0;
        var recorder = this.CreateRecorder(() => Interlocked.Increment(ref writes), capacity: 1);
        var reason = (FrameTimingCaptureStopReason)stopReason;
        var options = Timed with
        {
            LeadIn = reason == FrameTimingCaptureStopReason.Manual ? TimeSpan.FromSeconds(2) : TimeSpan.Zero,
            Sanitize = sanitize,
        };
        Assert.True(recorder.TryStartCapture(options, out var error, automaticExportPath: this.Destination), error);
        var armed = Assert.IsType<FrameTimingCaptureStatus>(recorder.CaptureStatus);
        Assert.Equal(sanitize, armed.Sanitize);
        Assert.Equal(armed.CaptureId, recorder.AutomaticExport!.CaptureId);
        this.clock.SetTick(1250);
        switch (reason)
        {
            case FrameTimingCaptureStopReason.Manual:
                Assert.True(recorder.StopCapture());
                break;
            case FrameTimingCaptureStopReason.Disabled:
                Assert.True(recorder.SetEnabled(false));
                break;
            case FrameTimingCaptureStopReason.Capacity:
                recorder.RecordCapturePoint(FrameTimingSpan.CaptureMonitorActivity);
                break;
            case FrameTimingCaptureStopReason.Deadline:
                // Even competing stops that beat the timer worker must use the nominal deadline.
                this.clock.SetTick(expectedCutoff + 10);
                var token = TestContext.Current.CancellationToken;
                await Task.WhenAll(Task.Run(recorder.StopCapture, token), Task.Run(() => recorder.SetEnabled(false), token))
                    .WaitAsync(Timeout, CancellationToken.None);
                break;
        }

        Assert.False(recorder.StopCapture());
        this.clock.SetTick(90000);
        await WaitForIdleAsync(recorder);
        Assert.Equal(1, writes);
        var status = Assert.IsType<FrameTimingAutomaticExport>(recorder.AutomaticExport);
        Assert.True(status.IsCompleted);
        Assert.Null(status.Error);
        Assert.Equal(sanitize, status.Sanitize);
        var frozen = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
        Assert.Equal(frozen.Identity, status.CaptureId);
        Assert.Equal(options, frozen.Options);
        Assert.Equal(expectedCutoff, frozen.Summary.CutoffTick);
        Assert.Single(this.directory.GetFileSystemInfos());
        var document = FrameTimingCaptureFile.Read(status.Path, TestContext.Current.CancellationToken);
        Assert.Equal(sanitize, document.IsSanitized);
        var saved = document.Capture;
        Assert.Equal(reason, saved.StopReason);
        Assert.Equal(frozen.StopReason, saved.StopReason);
        Assert.Equal(expectedCutoff - (sanitize ? 999 : 0), saved.Summary.CutoffTick);
        Assert.Equal(frozen.Summary.CoverageComplete, saved.Summary.CoverageComplete);
        Assert.Equal(frozen.Summary.Records.Count, saved.Summary.Records.Count);
        if (sanitize)
        {
            var header = JsonSerializer.Deserialize<JsonElement>(File.ReadAllLines(status.Path)[1]);
            Assert.Equal(frozen.Qualification.Reason, header.GetProperty("qualification").GetProperty("reason").GetString());
            Assert.Equal(new FrameTimingCaptureNotes("", "", false), saved.Options.Notes);
            Assert.Equal(options.Settings with { Revision = null, ScmVersion = null }, saved.Options.Settings);
        }
        else
        {
            Assert.Equal(options, saved.Options);
            Assert.Equal<FrameTimingRecord>(frozen.Summary.Records, saved.Summary.Records);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ShutdownBeforeOrAfterLeaseNeverWaitsForTheWriterOrReopensReview(bool stopFirst, bool sanitize)
    {
        var token = TestContext.Current.CancellationToken;
        var leased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        var writes = 0;
        var recorder = this.CreateRecorder(() =>
        {
            Interlocked.Increment(ref writes);
            leased.TrySetResult();
            if (!resume.Wait(Timeout))
                throw new TimeoutException();
        });
        Assert.True(recorder.TryStartCapture(Timed with { Sanitize = sanitize }, out var error, automaticExportPath: this.Destination), error);
        this.clock.SetTick(1250);
        try
        {
            if (stopFirst)
            {
                Assert.True(recorder.StopCapture());
                await leased.Task.WaitAsync(Timeout, token);
                Assert.Null(recorder.CaptureStatus);
                var frozen = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
                Assert.True(recorder.IsExportingCapture);
                Assert.Null(recorder.TryAcquireCaptureExport());
                Assert.False(recorder.TryStartCapture(Timed, out _));
                Assert.False(recorder.TryStartCapture(Timed, out error, automaticExportPath: "invalid\0path"));
                Assert.Contains("in use", error);
                Assert.Same(frozen, recorder.FrozenCapture);
                Assert.True(recorder.SetEnabled(false));
                this.clock.SetTick(90000);
            }

            // Shutdown must still stop the active capture if the test stops waiting.
            await Task.Run(recorder.Shutdown, CancellationToken.None).WaitAsync(Timeout, token);
            await leased.Task.WaitAsync(Timeout, token);
            Assert.True(recorder.IsExportingCapture);
            Assert.True(recorder.IsCaptureReviewClosed);
            Assert.True(recorder.CaptureReviewShutdown.IsCancellationRequested);
            Assert.Null(recorder.FrozenCapture);
            Assert.Null(recorder.AutomaticExport);
            Assert.False(File.Exists(this.Destination));
        }
        finally
        {
            resume.Set();
            await WaitForIdleAsync(recorder);
        }

        Assert.Equal(1, writes);
        Assert.Single(this.directory.GetFileSystemInfos());
        var document = FrameTimingCaptureFile.Read(this.Destination, TestContext.Current.CancellationToken);
        Assert.Equal(sanitize, document.IsSanitized);
        var saved = document.Capture;
        Assert.Equal(stopFirst ? FrameTimingCaptureStopReason.Manual : FrameTimingCaptureStopReason.Shutdown, saved.StopReason);
        Assert.Equal(sanitize ? 251 : 1250, saved.Summary.CutoffTick);
        Assert.Null(recorder.FrozenCapture);
        Assert.Null(recorder.AutomaticExport);
        Assert.Null(recorder.TryAcquireCaptureExport());
        Assert.False(recorder.SetEnabled(true));
    }

    [Theory]
    [InlineData("collision", false)]
    [InlineData("missing directory", false)]
    [InlineData("permission", false)]
    [InlineData("write", false)]
    [InlineData("collision", true)]
    [InlineData("missing directory", true)]
    [InlineData("permission", true)]
    public async Task FailedWriteReleasesLeaseAndPermitsManualRetry(string failure, bool sanitize)
    {
        var recorder = this.CreateRecorder(() =>
        {
            if (failure == "permission")
                throw new UnauthorizedAccessException("private ⚠ " + new string('x', 2048), new IOException("private nested"));
        });
        var folder = this.directory.CreateSubdirectory("original");
        var destination = Path.Combine(folder.FullName, "attempt.frametime");
        // Exceed the writer's line limit after the temporary file and signature have been written.
        var options = Timed with
        {
            Notes = failure == "write" ? Timed.Notes with { Workload = new string('x', 65536) } : Timed.Notes,
            Sanitize = sanitize,
        };
        Assert.True(recorder.TryStartCapture(options, out var error, automaticExportPath: destination), error);
        if (failure == "collision")
            File.WriteAllText(destination, "keep this file");
        else if (failure == "missing directory")
            folder.Delete();

        this.clock.SetTick(1300);
        Assert.True(recorder.StopCapture());
        await WaitForIdleAsync(recorder);
        var frozen = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
        var result = Assert.IsType<FrameTimingAutomaticExport>(recorder.AutomaticExport);
        Assert.True(result.IsCompleted);
        Assert.Equal(frozen.Identity, result.CaptureId);
        Assert.Equal(destination, result.Path);
        Assert.Equal(sanitize, result.Sanitize);
        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.InRange(result.Error.Length, 1, 1024);
        Assert.Contains("No new copy was saved", result.Error);
        Assert.DoesNotContain("private", result.Error);
        Assert.DoesNotContain(this.directory.Name, result.Error);
        Assert.DoesNotContain("attempt.frametime", result.Error);
        if (failure == "write")
            Assert.Contains("unsupported capture data", result.Error);
        if (failure == "permission")
            Assert.Contains("Access denied", result.Error);

        if (failure == "collision")
        {
            Assert.Equal("keep this file", File.ReadAllText(destination));
            Assert.Single(folder.GetFileSystemInfos());
        }
        else
        {
            Assert.False(File.Exists(destination));
            Assert.Empty(this.directory.GetFiles("*", SearchOption.AllDirectories));
        }

        var retry = Path.Combine(this.directory.FullName, "manual.frametime");
        using (var lease = Assert.IsType<FrameTimingCaptureExportLease>(recorder.TryAcquireCaptureExport()))
        {
            Assert.True(recorder.IsExportingCapture);
            Assert.Same(frozen, lease.Capture);
            FrameTimingCaptureFile.Write(retry, lease.Capture, Timed.Notes);
        }

        Assert.False(recorder.IsExportingCapture);
        Assert.Same(frozen, recorder.FrozenCapture);
        var document = FrameTimingCaptureFile.Read(retry, TestContext.Current.CancellationToken);
        Assert.Equal(sanitize, document.IsSanitized);
        var saved = document.Capture;
        Assert.Equal(300, saved.Summary.CutoffTick - saved.ArmedTick);
        Assert.Equal(sanitize ? new FrameTimingCaptureNotes("", "", false) : Timed.Notes, saved.Options.Notes);
    }

    [Fact]
    public async Task SaturatedDeadlineCannotBeChangedOrRetriedAsStandard()
    {
        var recorder = this.CreateRecorder();
        this.clock.SetTick(long.MaxValue - 1000);
        Assert.True(recorder.TryStartCapture(Timed with { Sanitize = true }, out var error, automaticExportPath: this.Destination), error);
        this.clock.SetTick(long.MaxValue);
        recorder.StopCapture();
        await WaitForIdleAsync(recorder);
        var result = Assert.IsType<FrameTimingAutomaticExport>(recorder.AutomaticExport);
        Assert.True(result.Sanitize);
        Assert.Contains("No new copy was saved", result.Error);
        using (var lease = Assert.IsType<FrameTimingCaptureExportLease>(recorder.TryAcquireCaptureExport()))
        {
            Assert.Equal(FrameTimingCaptureStopReason.Deadline, lease.Capture.StopReason);
            Assert.Equal(long.MaxValue, lease.Capture.Summary.CutoffTick);
            Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.Write(this.Destination, lease.Capture));
        }

        Assert.False(recorder.IsExportingCapture);
        Assert.Empty(this.directory.GetFileSystemInfos());
    }

    public void Dispose() => this.directory.Delete(recursive: true);

    private static async Task WaitForIdleAsync(FrameTimingRecorder recorder)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (recorder.CaptureStatus is not null || recorder.IsExportingCapture)
            await Task.Delay(5, timeout.Token);

        Assert.Null(recorder.CaptureError);
    }

    private FrameTimingRecorder CreateRecorder(Action? beforeExport = null, int capacity = 16)
    {
        var recorder = new FrameTimingRecorder(capacity: 16, captureCapacity: capacity, captureClock: this.clock, beforeAutomaticExport: beforeExport);
        Assert.True(recorder.SetEnabled(true));
        return recorder;
    }

    private sealed class ManualClock : TimeProvider
    {
        private long timestamp = 1000;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Volatile.Read(ref this.timestamp);

        internal void SetTick(long tick) => Volatile.Write(ref this.timestamp, tick);
    }
}
