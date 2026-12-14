using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingAutomaticExportTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly FrameTimingCaptureOptions Timed = new(
        TimeSpan.Zero, TimeSpan.FromSeconds(60), new(90, FrameTimingSource.DxgiPresent, false, true, "test", "rev", null),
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
        Assert.Equal(Timed, FrameTimingCaptureFile.Read(this.Destination).Capture.Options);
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
    [InlineData((int)FrameTimingCaptureStopReason.Manual, 1250)]
    [InlineData((int)FrameTimingCaptureStopReason.Disabled, 1250)]
    [InlineData((int)FrameTimingCaptureStopReason.Capacity, 1251)]
    [InlineData((int)FrameTimingCaptureStopReason.Deadline, 61000)]
    public async Task WinningCutoffIsExportedExactlyOnce(int stopReason, long expectedCutoff)
    {
        var writes = 0;
        var recorder = this.CreateRecorder(() => Interlocked.Increment(ref writes), capacity: 1);
        var reason = (FrameTimingCaptureStopReason)stopReason;
        var options = reason == FrameTimingCaptureStopReason.Manual ? Timed with { LeadIn = TimeSpan.FromSeconds(2) } : Timed;
        Assert.True(recorder.TryStartCapture(options, out var error, automaticExportPath: this.Destination), error);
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
                await Task.WhenAll(Task.Run(recorder.StopCapture, token), Task.Run(() => recorder.SetEnabled(false), token)).WaitAsync(Timeout);
                break;
        }

        Assert.False(recorder.StopCapture());
        this.clock.SetTick(90000);
        await WaitForIdleAsync(recorder);
        Assert.Equal(1, writes);
        var status = Assert.IsType<FrameTimingAutomaticExport>(recorder.AutomaticExport);
        Assert.True(status.IsCompleted);
        Assert.Null(status.Error);
        var frozen = Assert.IsType<FrameTimingFrozenCapture>(recorder.FrozenCapture);
        Assert.Equal(frozen.Identity, status.CaptureId);
        Assert.Single(this.directory.GetFileSystemInfos());
        var saved = FrameTimingCaptureFile.Read(status.Path).Capture;
        Assert.Equal(reason, saved.StopReason);
        Assert.Equal(expectedCutoff, saved.Summary.CutoffTick);
        Assert.Equal(options, saved.Options);
        Assert.Equal(frozen.StopReason, saved.StopReason);
        Assert.Equal(frozen.Summary.CutoffTick, saved.Summary.CutoffTick);
        Assert.Equal<FrameTimingRecord>(frozen.Summary.Records, saved.Summary.Records);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownBeforeOrAfterLeaseNeverWaitsForTheWriterOrReopensReview(bool stopFirst)
    {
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
        Assert.True(recorder.TryStartCapture(Timed, out var error, automaticExportPath: this.Destination), error);
        this.clock.SetTick(1250);
        try
        {
            if (stopFirst)
            {
                Assert.True(recorder.StopCapture());
                await leased.Task.WaitAsync(Timeout);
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

            await Task.Run(recorder.Shutdown, TestContext.Current.CancellationToken).WaitAsync(Timeout);
            await leased.Task.WaitAsync(Timeout);
            Assert.True(recorder.IsExportingCapture);
            Assert.True(recorder.IsCaptureReviewClosed);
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
        var saved = FrameTimingCaptureFile.Read(this.Destination).Capture;
        Assert.Equal(stopFirst ? FrameTimingCaptureStopReason.Manual : FrameTimingCaptureStopReason.Shutdown, saved.StopReason);
        Assert.Equal(1250, saved.Summary.CutoffTick);
        Assert.Null(recorder.FrozenCapture);
        Assert.Null(recorder.AutomaticExport);
        Assert.Null(recorder.TryAcquireCaptureExport());
        Assert.False(recorder.SetEnabled(true));
    }

    [Theory]
    [InlineData("collision")]
    [InlineData("missing directory")]
    [InlineData("permission")]
    [InlineData("write")]
    public async Task FailedWriteReleasesLeaseAndPermitsManualRetry(string failure)
    {
        var recorder = this.CreateRecorder(() =>
        {
            if (failure == "permission")
                throw new UnauthorizedAccessException("Access denied. " + new string('x', 2048));
        });
        var folder = this.directory.CreateSubdirectory("original");
        var destination = Path.Combine(folder.FullName, "attempt.frametime");
        // Exceed the writer's line limit after the temporary file and signature have been written.
        var options = failure == "write" ? Timed with { Notes = Timed.Notes with { Workload = new string('x', 65536) } } : Timed;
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
        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.InRange(result.Error.Length, 1, 1024);
        if (failure == "write")
            Assert.Contains("supported length", result.Error);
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
        var saved = FrameTimingCaptureFile.Read(retry).Capture;
        Assert.Equal(frozen.Summary.CutoffTick, saved.Summary.CutoffTick);
        Assert.Equal(Timed.Notes, saved.Options.Notes);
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
