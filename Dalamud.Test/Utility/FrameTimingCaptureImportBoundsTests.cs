using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingCaptureImportBoundsTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("dalamud-frametime-bounds-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AggregateLimitAllowsMaximumWriterOutput(bool cadenceLoss)
    {
        const int maxHeaderCharacters = 64 * 1024;
        const long maxLeadInRows = 4 * 1024;
        const int newlineBytes = 2;
        const long widestRecordBytes = 640;
        const long widestLossBytes = 128;
        const long widestChangeBytes = 512;
        const long start = 1000;
        const long lostTick = long.MaxValue - 1;
        var capacity = FrameTimingCaptureLimits.MaximumRecords;

        // A replay entry can have a parent ID. Other rows can carry a role. Neither
        // can have both. Maximize every other field even when combinations are impossible.
        var widestRecord = new FrameTimingRecord(
            long.MinValue, long.MinValue, long.MinValue, int.MinValue, LongestName<FrameTimingSource>(),
            LongestName<FrameTimingSpan>(), LongestName<FrameTimingRecordKind>(), LongestName<FrameTimingOutcome>(),
            LongestName<FrameTimingTarget>(), int.MinValue, long.MinValue, long.MinValue, long.MinValue,
            HasCaptureControls: false, ControlsWereVisible: true, ControlsGeneration: long.MinValue, SnapshotAgeSampleTick: long.MinValue,
            CadenceBeforeCaptureTick: long.MinValue, ReplayParentId: long.MinValue);
        var withRole = widestRecord with { ReplayParentId = 0, Role = LongestName<FrameTimingRole>() };
        var state = new ReShadeRoute(
            LongestName<SwapChainOrder>(), LongestName<PresentationRoute>(), LongestName<RouteReason>(), 2,
            LongestName<CallbackPolicy>(), LongestName<ReShadeCapability>(), false, LongestName<NvPresentDetector.DetectionResult>());
        ImmutableArray<FrameTimingRecordLoss> spanLosses = cadenceLoss ? [] : [new(lostTick, lostTick)];
        ImmutableArray<FrameTimingCaptureCadenceLoss> cadenceLosses = cadenceLoss
            ? [new(LongestName<FrameTimingSource>(), lostTick, lostTick)]
            : [];
        var summary = FrameTimingCaptureSummary.Create(
            1, start, long.MaxValue, 1000, capacity, 1, 0, true, [],
            nonCadenceLosses: spanLosses, cadenceLosses: cadenceLosses, routes: new([new(lostTick, state)]));
        var settings = new FrameTimingCaptureSettings(60, FrameTimingSource.None, false, false, "1", "revision", null);
        var notes = new FrameTimingCaptureNotes(string.Empty, string.Empty, false);
        var options = new FrameTimingCaptureOptions(TimeSpan.FromMilliseconds(500), null, settings, notes);
        var capture = new FrameTimingFrozenCapture(options, FrameTimingCaptureStopReason.Manual, summary, start - 500, [widestRecord, withRole], true);
        var initialPath = Path.Combine(this.directory.FullName, "initial.frametime");
        FrameTimingCaptureFile.Write(initialPath, capture);
        var header = File.ReadLines(initialPath).Skip(1).First();
        var largestHeaderPath = Path.Combine(this.directory.FullName, "largest-header.frametime");
        FrameTimingCaptureFile.Write(largestHeaderPath, capture, notes with { Workload = new string('a', maxHeaderCharacters - header.Length) });
        var lines = File.ReadAllLines(largestHeaderPath);

        Assert.Equal(6, lines.Length);
        Assert.Equal(maxHeaderCharacters, lines[1].Length);
        Assert.InRange(Encoding.UTF8.GetByteCount(lines[2]) + newlineBytes, 1, widestLossBytes);
        Assert.InRange(Encoding.UTF8.GetByteCount(lines[3]) + newlineBytes, 1, widestRecordBytes);
        Assert.InRange(Encoding.UTF8.GetByteCount(lines[4]) + newlineBytes, 1, widestRecordBytes);
        Assert.InRange(Encoding.UTF8.GetByteCount(lines[5]) + newlineBytes, 1, widestChangeBytes);
        Assert.All(lines, line => Assert.InRange(line.Length, 1, maxHeaderCharacters));

        // The writer permits at most one loss in total. Allow non-ASCII header metadata at up
        // to 3 bytes per UTF-16 code unit.
        var maximumHeaderAndSignatureBytes = (maxHeaderCharacters * 3) + Encoding.UTF8.GetByteCount(lines[0]) + (newlineBytes * 2);
        // The contributor and GPU fixtures check their individual block and poll limits.
        var maximumBytes = maximumHeaderAndSignatureBytes + ((capacity + maxLeadInRows) * widestRecordBytes) + widestLossBytes +
                           (widestChangeBytes * FrameTimingRoutes.MaximumChanges) + ((79L + 28) * 1024 * 1024);
        Assert.InRange(maximumBytes, 1, FrameTimingCaptureFile.MaximumFileBytes);

        static TEnum LongestName<TEnum>()
            where TEnum : struct, Enum => Enum.GetValues<TEnum>().MaxBy(static value => value.ToString().Length);
    }

    [Fact]
    public void ReaderHandlesCrLfSplitAcrossBuffersAndUnterminatedLastRow()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Utility", "Fixtures", "frame-timing-v1-smoke.frametime");
        var lines = File.ReadAllLines(path);
        // Put the header's CR at the end of the first 4096-character buffer and its LF at the start of the next.
        lines[1] = lines[1].PadRight(4096 - lines[0].Length - "\r\n".Length - 1);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\r\n", lines)));
        var token = TestContext.Current.CancellationToken;
        var expected = FrameTimingCaptureFile.Read(path, token).Capture;
        var actual = FrameTimingCaptureFile.ReadFromStream(stream, token).Capture;
        Assert.Equal(expected.Options, actual.Options);
        Assert.Equal<FrameTimingRecord>(expected.Summary.Records, actual.Summary.Records);
    }

    [Fact]
    public void ReaderAcceptsEscapedEnumNamesRegardlessOfCaseOrEncodedLength()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Utility", "Fixtures", "frame-timing-v1-smoke.frametime");
        var escaped = string.Concat("frameworkupdate".Select(static ch => $"\\u{(int)ch:x4}"));
        var data = File.ReadAllText(path)
                       .Replace("\"source\":\"FrameworkUpdate\"", $"\"source\":\"{escaped}\"", StringComparison.Ordinal)
                       .Replace("\"kind\":\"Cadence\"", "\"kind\":\"\\u0063adence\"", StringComparison.Ordinal);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data));
        var token = TestContext.Current.CancellationToken;
        var expected = FrameTimingCaptureFile.Read(path, token).Capture;
        var actual = FrameTimingCaptureFile.ReadFromStream(stream, token).Capture;
        Assert.Equal<FrameTimingRecord>(expected.Summary.Records, actual.Summary.Records);
    }

    [Fact]
    public void OversizedInputIsRejectedBeforeReading()
    {
        using var stream = new TrackingStream(FrameTimingCaptureFile.MaximumFileBytes + 1);
        var error = Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.ReadFromStream(stream, TestContext.Current.CancellationToken));
        Assert.Contains("import limit", error.Message);
        Assert.False(stream.ReadRequested);
    }

    [Fact]
    public void GrowthAfterSizeCheckCannotBypassAggregateLimit()
    {
        using var stream = new TrackingStream(FrameTimingCaptureFile.MaximumFileBytes, FrameTimingCaptureFile.MaximumFileBytes + 1);
        var error = Assert.Throws<InvalidDataException>(() => FrameTimingCaptureFile.ReadFromStream(stream, TestContext.Current.CancellationToken));
        Assert.Contains("import limit", error.Message);
        Assert.True(stream.ReadRequested);
    }

    [Fact]
    public void AlreadyCanceledReadDoesNotOpenThePath()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var missing = Path.Combine(this.directory.FullName, "does-not-exist.frametime");
        var error = Assert.Throws<OperationCanceledException>(() => FrameTimingCaptureFile.Read(missing, canceled.Token));
        Assert.Equal(canceled.Token, error.CancellationToken);
    }

    [Fact]
    public void CancellationDuringReadStopsBeforeParsingTheBuffer()
    {
        using var canceled = new CancellationTokenSource();
        using var stream = new TrackingStream(64, afterRead: canceled.Cancel);
        var error = Assert.Throws<OperationCanceledException>(() => FrameTimingCaptureFile.ReadFromStream(stream, canceled.Token));
        Assert.Equal(canceled.Token, error.CancellationToken);
        Assert.True(stream.ReadRequested);
    }

    [Fact]
    public void ReaderReportsAnExclusivelyLockedFileWithoutParsing()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var path = Path.Combine(this.directory.FullName, "locked.frametime");
        using var locked = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var error = Assert.ThrowsAny<IOException>(() => FrameTimingCaptureFile.Read(path, TestContext.Current.CancellationToken));
        Assert.Equal(unchecked((int)0x80070020), error.HResult);
    }

    public void Dispose() => this.directory.Delete(recursive: true);

    private sealed class TrackingStream(long reportedLength, long? positionAfterRead = null, Action? afterRead = null)
        : MemoryStream("Not a valid frame timing capture"u8.ToArray())
    {
        internal bool ReadRequested { get; private set; }

        public override long Length => reportedLength;

        public override long Position
        {
            get => this.ReadRequested && positionAfterRead is { } position ? position : base.Position;
            set => base.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            this.ReadRequested = true;
            var read = base.Read(buffer, offset, count);
            afterRead?.Invoke();
            return read;
        }
    }
}
