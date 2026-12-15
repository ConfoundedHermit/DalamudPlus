using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

using Dalamud.Utility.Timing;

using Xunit;

namespace Dalamud.Test.Utility;

public sealed class FrameTimingSanitizationCostTests(ITestOutputHelper output)
{
    // Run alone in Release. The synthetic rows fill each section independently of real callback rates.
    [Fact]
    public void MeasureMaximumCaptureWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("DALAMUD_FRAME_TIMING_COST") != "1")
            return;

        var token = TestContext.Current.CancellationToken;
        var capture = MaximumCapture();
        output.WriteLine($"summary={capture.Summary.Records.Count} lead_in={capture.LeadInEvidence.Length} " +
                         $"details={capture.Details!.Records.Length} owners={capture.Details.Owners.Length} " +
                         $"gpu={capture.Gpu!.Records.Length} polls={capture.Gpu.Records.Sum(row => row.Polls)}");
        var directory = Directory.CreateTempSubdirectory("frametime-share-");
        var standard = Path.Combine(directory.FullName, "standard.frametime");
        var sanitized = Path.Combine(directory.FullName, "sanitized.frametime");
        var converted = Path.Combine(directory.FullName, "converted.frametime");
        try
        {
            Measure("export", standard, () => FrameTimingCaptureFile.Write(standard, capture));
            Measure("export_sanitized", sanitized, () => FrameTimingCaptureFile.Write(sanitized, capture, sanitize: true));

            FrameTimingCaptureProjection original = null!;
            Measure("inspect", standard, () => original = FrameTimingCaptureComparison.Inspect(standard, token));
            Assert.NotNull(original.Digest);
            Measure("convert", converted, () => FrameTimingCaptureFile.ConvertToSanitized(standard, original.Digest, converted, token));

            FrameTimingCaptureProjection copy = null!;
            Measure("inspect_sanitized", converted, () => copy = FrameTimingCaptureComparison.Inspect(converted, token));
            Assert.True(copy.Metadata.IsSanitized);
            Assert.Equal(FrameTimingCaptureLimits.MaximumRecords, copy.Metadata.RecordCount);
            Assert.Equal(DetailBuffer.Capacity, copy.Metadata.Details!.RecordCount);
            Assert.Equal(DetailBuffer.MaxOwners, copy.Metadata.Details.Owners.Length);
            Assert.Equal(FrameTimingGpu.Capacity * FrameTimingGpu.MaxPolls, copy.Metadata.Gpu!.Records.Sum(row => row.Polls));
            Assert.Equal<FrameTimingComparisonCadence>(original.Cadence, copy.Cadence);
            Assert.Equal<FrameTimingComparisonPhase>(original.Phases, copy.Phases);
            using var direct = File.OpenRead(sanitized);
            using var fromDisk = File.OpenRead(converted);
            Assert.Equal(SHA256.HashData(direct), SHA256.HashData(fromDisk));
            GC.KeepAlive(capture); // Simulate the local frozen slot remaining occupied throughout conversion.
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        void Measure(string operation, string path, Action action)
        {
            // Force collection between stages only. Sample managed heap use even if Wine omits the process high-water mark.
            var baseline = GC.GetTotalMemory(forceFullCollection: true);
            var peak = baseline;
            using var done = new ManualResetEventSlim();
            var sampler = new Thread(() =>
            {
                while (!done.Wait(20))
                    peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: false));
            });
            sampler.Start();
            TimeSpan elapsed;
            try
            {
                var start = Stopwatch.GetTimestamp();
                action();
                elapsed = Stopwatch.GetElapsedTime(start);
            }
            finally
            {
                done.Set();
                sampler.Join();
            }

            peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: false));
            using var process = Process.GetCurrentProcess();
            var bytes = new FileInfo(path).Length;
            Assert.InRange(bytes, 1, FrameTimingCaptureFile.MaximumFileBytes);
            output.WriteLine($"operation={operation} elapsed_ms={elapsed.TotalMilliseconds:F2} file_bytes={bytes} " +
                             $"managed_before={baseline} managed_peak_sampled={peak} process_peak_working_set={process.PeakWorkingSet64}");
        }
    }

    private static FrameTimingFrozenCapture MaximumCapture()
    {
        const long frequency = 1_024_000;
        const long armed = 987_654_321_000;
        const long spacing = 8000;
        const int callbacks = FrameTimingCaptureLimits.MaximumRecords / 2;
        const long start = armed + (16 * frequency);
        const long cutoff = start + (callbacks * spacing);
        const int thread = 317;
        const FrameTimingSource source = FrameTimingSource.DxgiPresent;
        var options = new FrameTimingCaptureOptions(
            TimeSpan.FromSeconds(16), TimeSpan.FromSeconds((cutoff - start) / (double)frequency),
            new(128, source, false, false, "test", "revision", "scm"), new("Synthetic callbacks", "test", false))
        {
            Details = DetailGroup.All,
            GpuTiming = true,
        };
        var leadIn = ImmutableArray.CreateBuilder<FrameTimingRecord>(4096);
        for (var i = 0; i < leadIn.Capacity; i++)
        {
            var tick = armed + (i * spacing / 2);
            leadIn.Add(new(i + 1, tick, tick, thread, FrameTimingSource.None, FrameTimingSpan.CaptureMonitorActivity, FrameTimingRecordKind.Point));
        }

        var records = new FrameTimingRecord[FrameTimingCaptureLimits.MaximumRecords];
        var owners = Enumerable.Range(1, DetailBuffer.MaxOwners).Select(i => new DetailOwner($"Load {i}", 5 * i)).ToImmutableArray();
        var details = ImmutableArray.CreateBuilder<DetailRecord>(DetailBuffer.Capacity);
        var gpu = ImmutableArray.CreateBuilder<FrameTimingGpuRecord>(FrameTimingGpu.Capacity);
        for (var i = 0; i < callbacks; i++)
        {
            var tick = start + (i * spacing);
            var operation = 10_000 + (i * 2);
            records[i * 2] = new(operation, tick, tick, thread, source, FrameTimingSpan.OverlayCallback, FrameTimingRecordKind.Cadence);
            records[(i * 2) + 1] = new(operation, tick, tick + 40, thread, source, FrameTimingSpan.OverlayCallback,
                                      FrameTimingRecordKind.Elapsed, FrameTimingOutcome.Completed);

            var root = 30_000 + (i * 4);
            var owner = owners.Length - (i % owners.Length);
            var snapshot = 100 + (i * 3);
            details.Add(new(root, 0, root, tick, tick + 40, 0, operation, thread, thread, 0, -1, -1, 0, 0, 0,
                            DetailPhase.OverlayCallback, source, DetailPass.Unknown, DetailResult.Completed));
            details.Add(new(root + 2, root, root, tick + 10, tick + 30, snapshot, 0, thread, thread, (uint)(300 + i), 0, -1, owner, 0, 0,
                            DetailPhase.CustomCallback, source, DetailPass.Direct, DetailResult.Completed));
            if (i % (callbacks / FrameTimingGpu.Capacity) != 0)
                continue;

            var polls = ImmutableArray.CreateBuilder<long>(FrameTimingGpu.MaxPolls);
            for (var poll = 1; poll <= FrameTimingGpu.MaxPolls; poll++)
                polls.Add(tick + (poll * 2000));
            var result = polls[^1];
            gpu.Add(new(operation, 77, root + 2, 0, snapshot, thread, owner, DetailPhase.CustomCallback, DetailPass.Direct,
                        tick + 10, tick + 30, polls.MoveToImmutable(), result, FrameTimingGpuStatus.Completed, 900, 950, 1_000_000));
        }

        var summary = FrameTimingCaptureSummary.CreateOwned(27, start, cutoff, frequency, records.Length, 0, 0, true, records);
        return new(options, FrameTimingCaptureStopReason.Deadline, summary, armed, leadIn.MoveToImmutable(), true)
        {
            Details = new(options.Details, details.MoveToImmutable(), owners, 0, 0, 0, start, 0),
            Gpu = new(summary.SessionId, start, cutoff, frequency, 0, gpu.MoveToImmutable()),
        };
    }
}
