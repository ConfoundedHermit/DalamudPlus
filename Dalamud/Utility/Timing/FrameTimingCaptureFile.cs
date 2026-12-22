using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>A versioned, streaming capture file for recorder exports and saved comparisons.</summary>
internal static partial class FrameTimingCaptureFile
{
    /// <summary>The CPU collector with measured presentation routes and callback roles.</summary>
    internal const int CollectorVersion = 7;

    /// <summary>The aggregate byte limit for an imported capture.</summary>
    /// <remarks>
    /// The JSON writer emits at most 640 bytes per timing row and 128 for its single loss row, including CRLF.
    /// All 655,360 timing rows, 4,096 lead-in rows, the loss, the signature and a full 64 Ki-character
    /// UTF-8 header fit below 403 MiB. There are at most 655,360 detail records encoded in
    /// 1,280 base64 blocks, plus 512 bounded owner labels (under 79 MiB together).
    /// GPU timing adds up to 8,192 rows including 128 poll ticks each (under 28 MiB).
    /// The 4,096 route changes have separate lines and fit in 2 MiB.
    /// The import limit also applies to unknown collectors.
    /// </remarks>
    internal const long MaximumFileBytes = 512L * 1024 * 1024;

    private const int GpuCollectorVersion = 8;
    private const string Signature = "Dalamud Frame Timing Capture 1";
    private const int MetricVersion = 1;
    private const int MaximumRecordCount = FrameTimingCaptureLimits.MaximumRecords;
    private const int MaximumLeadInCount = 4 * 1024;
    private const int MaximumLineLength = 64 * 1024;
    private const int SharingViolationHResult = unchecked((int)0x80070020);
    private const int SharingViolationRetries = 4;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        AllowDuplicateProperties = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 16,
        Converters = { new DeclaredEnumNameConverterFactory() },
    };

    private static readonly JsonSerializerOptions LegacyRecordOptions = CreateLegacyOptions();

    /// <summary>Returns the version of the selected collector for both frozen and exported captures.</summary>
    /// <param name="capture">The capture to inspect.</param>
    /// <returns>The CPU collector version or the version that adds GPU observations.</returns>
    internal static int VersionFor(FrameTimingFrozenCapture capture) =>
        capture.CollectorVersion != 0 ? capture.CollectorVersion : capture.Options.GpuTiming ? GpuCollectorVersion : CollectorVersion;

    /// <summary>Identifies CPU and GPU formats with full sharing support.</summary>
    /// <param name="collectorVersion">The original collector, including when converting an inspected file.</param>
    /// <returns>Whether the collector can be sanitized without changing its evidence model.</returns>
    internal static bool SupportsSanitization(int collectorVersion) => collectorVersion is 5 or 6 or CollectorVersion or GpuCollectorVersion;

    /// <summary>Streams the capture to a sibling temporary file, then publishes it without replacing an existing file.</summary>
    /// <remarks>Call on a background worker while holding an export lease.</remarks>
    /// <param name="destinationPath">The requested path to a new capture file.</param>
    /// <param name="capture">The frozen capture.</param>
    /// <param name="notes">Optional notes entered after the capture. They do not change its automated qualification.</param>
    /// <param name="sanitize">Request a shareable copy. A capture armed with sanitization always uses it.</param>
    internal static void Write(
        string destinationPath, FrameTimingFrozenCapture capture, FrameTimingCaptureNotes? notes = null,
        bool sanitize = false) =>
        WriteCore(destinationPath, capture, notes, sanitize || capture.Options.Sanitize, default, default);

    /// <summary>Reads a bounded file and reconstructs the same summary used by the live monitor.</summary>
    /// <param name="path">The capture file.</param>
    /// <returns>The frozen capture, its collector version, and whether collector-specific validation was skipped.</returns>
    internal static FrameTimingCaptureDocument Read(string path) => Read(path, CancellationToken.None);

    /// <summary>Reads a bounded file and reconstructs the same summary used by the live monitor.</summary>
    /// <param name="path">The capture file.</param>
    /// <param name="cancellationToken">A request to stop between file operations and validation steps.</param>
    /// <returns>The frozen capture, its collector version, and whether collector-specific validation was skipped.</returns>
    internal static FrameTimingCaptureDocument Read(string path, CancellationToken cancellationToken)
    {
        using var stream = OpenCapture(path, cancellationToken);
        return ReadFromStream(stream, cancellationToken);
    }

    /// <summary>Validates the complete input and fingerprints exactly the bytes consumed by the reader.</summary>
    /// <param name="path">The inspected file.</param>
    /// <param name="cancellationToken">The inspection request.</param>
    /// <returns>The document and an in-memory fingerprint for a subsequent conversion.</returns>
    internal static (FrameTimingCaptureDocument Document, byte[] Digest) ReadForInspection(string path, CancellationToken cancellationToken)
    {
        using var stream = OpenCapture(path, cancellationToken);
        using var hash = SHA256.Create();
        var document = ReadCore(stream, cancellationToken, projectDetails: true, hash);
        return (document, hash.Hash!);
    }

    /// <summary>Reopens a fully inspected original and converts that same validated input to a new file.</summary>
    /// <param name="sourcePath">The absolute path used during inspection.</param>
    /// <param name="digest">The fingerprint returned by inspection.</param>
    /// <param name="destinationPath">A new destination.</param>
    /// <param name="cancellationToken">The conversion request.</param>
    /// <param name="shutdown">Recorder shutdown, checked directly even if linked callbacks are delayed.</param>
    internal static void ConvertToSanitized(
        string sourcePath, byte[] digest, string destinationPath, CancellationToken cancellationToken, CancellationToken shutdown = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown);
        linked.Token.ThrowIfCancellationRequested();
        var destination = FrameTimingAutomaticExport.ResolveDestination(destinationPath);
        using var stream = OpenCapture(sourcePath, linked.Token);
        using var hash = SHA256.Create();
        FrameTimingCaptureDocument document;
        try
        {
            document = ReadCore(stream, linked.Token, projectDetails: false, hash);
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException or OverflowException)
        {
            throw new FrameTimingSourceChangedException();
        }

        if (!document.CanSanitize || !CryptographicOperations.FixedTimeEquals(hash.Hash!, digest))
            throw new FrameTimingSourceChangedException();

        WriteCore(destination, document.Capture, null, true, cancellationToken, shutdown);
    }

    /// <summary>Loads a capture from a seekable stream without taking ownership of it.</summary>
    /// <param name="stream">The stream, positioned at the start of the capture.</param>
    /// <param name="cancellationToken">A request to stop between file operations and validation steps.</param>
    /// <returns>The frozen capture, its collector version, and whether collector-specific validation was skipped.</returns>
    internal static FrameTimingCaptureDocument ReadFromStream(Stream stream, CancellationToken cancellationToken = default) =>
        ReadCore(stream, cancellationToken, projectDetails: true);

    /// <summary>Retries an open or rename blocked by a Windows sharing violation, with a 150 ms retry-delay budget.</summary>
    /// <typeparam name="T">The operation's result type.</typeparam>
    /// <param name="operation">The file operation to attempt.</param>
    /// <returns>The operation's result.</returns>
    internal static T RetrySharingViolation<T>(Func<T> operation) => RetrySharingViolation(operation, CancellationToken.None);

    /// <summary>Retries an open or rename blocked by a Windows sharing violation, with a 150 ms retry-delay budget.</summary>
    /// <typeparam name="T">The operation's result type.</typeparam>
    /// <param name="operation">The file operation to attempt.</param>
    /// <param name="cancellationToken">A request to stop before the next attempt.</param>
    /// <returns>The operation's result.</returns>
    internal static T RetrySharingViolation<T>(Func<T> operation, CancellationToken cancellationToken)
    {
        for (var retry = 0; ; retry++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return operation();
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && ex.HResult == SharingViolationHResult && retry < SharingViolationRetries)
            {
                var delay = 10 << retry;
                if (!cancellationToken.CanBeCanceled)
                    Thread.Sleep(delay);
                else if (cancellationToken.WaitHandle.WaitOne(delay))
                    cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private static FileStream OpenCapture(string path, CancellationToken cancellationToken) =>
        RetrySharingViolation(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.SequentialScan), cancellationToken);

    private static void WriteCore(
        string destinationPath, FrameTimingFrozenCapture capture, FrameTimingCaptureNotes? notes,
        bool sanitize, CancellationToken cancellationToken, CancellationToken shutdown)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = sanitize ? FrameTimingAutomaticExport.ResolveNewPath(destinationPath) : Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(path) ?? throw new ArgumentException("A capture path must name a file.", nameof(destinationPath));
        var temporaryPath = Path.Combine(directory, $".frametime-{Guid.NewGuid():N}.tmp");
        var summary = capture.Summary;
        var options = notes is null ? capture.Options : capture.Options with { Notes = notes };
        var cadenceLosses = summary.Cadence.SelectMany(static series => series.LossRanges.Select(
            loss => new FrameTimingCaptureCadenceLoss(series.Source, loss.StartTick, loss.EndTick))).ToImmutableArray();
        FrameTimingCadenceBound[]? cadenceUncertainty = null;
        if (summary.CadenceUncertainFromTick is null && summary.Cadence.Any(static series => series.UncertainFromTick is not null))
        {
            cadenceUncertainty = summary.Cadence.Where(static series => series.UncertainFromTick is not null)
                                        .Select(static series => new FrameTimingCadenceBound(series.Source, series.UncertainFromTick.GetValueOrDefault()))
                                        .ToArray();
        }

        var header = new CaptureHeader(
            MetricVersion,
            VersionFor(capture),
            options,
            capture.StopReason,
            capture.Qualification,
            capture.ArmedTick,
            summary.SessionId,
            summary.RetainedFromTick,
            summary.CutoffTick,
            summary.ClockFrequency,
            summary.Capacity,
            summary.DroppedRecords,
            summary.UnreadRecords,
            summary.ReadValidated,
            summary.CoverageComplete,
            summary.Records.Count,
            capture.LeadInEvidence.Length,
            capture.LeadInCoverageComplete,
            summary.NonCadenceLosses.Length,
            cadenceLosses.Length,
            !summary.ReadValidated && summary.Cadence.All(static series => series.ReadValidated) ? true : null,
            summary.CadenceUncertainFromTick,
            cadenceUncertainty,
            !summary.ReadValidated && summary.CompletionReadValidated ? true : null,
            DetailHeader.FromCapture(capture),
            GpuHeader.FromCapture(capture),
            Routes: RouteHeader.FromSummary(summary));
        ValidateHeader(header);

        var temporaryCreated = false;
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768, FileOptions.SequentialScan))
            {
                temporaryCreated = true;
                WriteRows(stream);
                ThrowIfOversized(stream.Position);
                stream.Flush(flushToDisk: true);
            }

            RetrySharingViolation(() =>
            {
                shutdown.ThrowIfCancellationRequested();
                File.Move(temporaryPath, path, overwrite: false);
                return true;
            }, cancellationToken);
            temporaryCreated = false;
        }
        finally
        {
            if (temporaryCreated)
                TryDelete(temporaryPath);
        }

        void WriteRows(Stream stream)
        {
            var mapping = sanitize ? Sanitization.Create(header, capture, cancellationToken) : null;
            var output = mapping is null ? header : mapping.ValidateOutput(capture, cadenceLosses, cancellationToken);

            var newline = Utf8.GetBytes(Environment.NewLine);
            var line = new ArrayBufferWriter<byte>(1024);
            using var writer = new Utf8JsonWriter(line);
            stream.Write(Utf8.GetBytes(Signature));
            stream.Write(newline);
            WriteLine(output);
            foreach (var loss in summary.NonCadenceLosses)
            {
                WriteLine(mapping is null ? loss : mapping.Map(loss));
            }

            foreach (var loss in cadenceLosses)
            {
                WriteLine(mapping is null ? loss : mapping.Map(loss));
            }

            foreach (var record in capture.LeadInEvidence)
            {
                var row = mapping is null ? record : mapping.Map(record);
                if (mapping is not null)
                    ValidateRecord(row, output.ArmedTick, output.StartTick, output.CollectorVersion);
                WriteLine(row);
            }

            foreach (var block in summary.Records.Blocks)
            {
                foreach (ref readonly var record in block.Span)
                {
                    var row = mapping is null ? record : mapping.Map(record);
                    if (mapping is not null)
                        ValidateRecord(row, output.StartTick, output.CutoffTick, output.CollectorVersion);
                    WriteLine(row);
                }
            }

            if (summary.Routes is { } routes)
            {
                var previous = output.StartTick - 1;
                foreach (var change in routes.Changes)
                {
                    var row = mapping is null ? change : mapping.Map(change);
                    ValidateRouteChange(row, output, previous);
                    WriteLine(row);
                    previous = row.Tick;
                }
            }

            Dictionary<long, int>? index = null;
            if (capture.Details is { } details)
            {
                foreach (var owner in mapping?.Owners ?? details.Owners)
                    WriteLine(owner);

                index = WriteDetailBlocks(output, details.Records, mapping, WriteLine, cancellationToken);
            }

            if (capture.Gpu is { } gpu)
            {
                var lastId = 0L;
                foreach (ref readonly var record in gpu.Records.AsSpan())
                {
                    var row = mapping is null ? record : mapping.Map(record);
                    if (mapping is not null)
                        ValidateGpuRow(row, lastId, output, capture.Details!, index!, mapping);
                    WriteLine(row);
                    lastId = row.Id;
                }
            }

            void WriteLine<T>(T data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                line.ResetWrittenCount();
                writer.Reset();
                JsonSerializer.Serialize(writer, data, JsonOptions);
                if (line.WrittenCount > MaximumLineLength && Utf8.GetCharCount(line.WrittenSpan) > MaximumLineLength)
                {
                    throw new InvalidDataException("A frame timing capture line exceeds the supported length.");
                }

                stream.Write(line.WrittenSpan);
                stream.Write(newline);
            }
        }
    }

    private static FrameTimingCaptureDocument ReadCore(
        Stream stream, CancellationToken cancellationToken, bool projectDetails, SHA256? hash = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!stream.CanSeek)
            throw new InvalidDataException("A frame timing capture must be a seekable file.");

        var length = stream.Length;
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfOversized(length);

        using var hashing = hash is null ? null : new CryptoStream(stream, hash, CryptoStreamMode.Read, leaveOpen: true);
        using var reader = new StreamReader(hashing ?? stream, Utf8, detectEncodingFromByteOrderMarks: false, 32768, leaveOpen: true);
        var lines = new CaptureLines(reader, stream, cancellationToken);
        if (!lines.TryReadLine(out var signature) || !signature.SequenceEqual(Signature))
        {
            throw new InvalidDataException("Unrecognized or unsupported frame timing capture file version.");
        }

        var header = ReadHeader(lines);
        ValidateHeader(header);
        if (header.MetricVersion != MetricVersion)
        {
            throw new InvalidDataException($"Incompatible metric definitions (file {header.MetricVersion}, supported {MetricVersion}).");
        }

        // Even without quoting, padding or any Summary rows, the declared blocks must fit.
        if (header.Details is { } section && section.RecordCount * DetailRowBytes(header) * 4L > length * 3)
            throw new InvalidDataException("The declared contributor blocks exceed the capture file length.");

        var hasCollectorValidation = SupportsCollectorValidation(header.CollectorVersion);
        var nonCadenceLosses = ImmutableArray.CreateBuilder<FrameTimingRecordLoss>(header.NonCadenceLossCount);
        for (var i = 0; i < header.NonCadenceLossCount; i++)
        {
            var loss = ReadLine<FrameTimingRecordLoss>(lines);
            ValidateLoss(loss, header);
            nonCadenceLosses.Add(loss);
        }

        var cadenceLosses = ImmutableArray.CreateBuilder<FrameTimingCaptureCadenceLoss>(header.CadenceLossCount);
        for (var i = 0; i < header.CadenceLossCount; i++)
        {
            var loss = ReadLine<FrameTimingCaptureCadenceLoss>(lines);
            ValidateLoss(loss, header);
            cadenceLosses.Add(loss);
        }

        var leadIn = ImmutableArray.CreateBuilder<FrameTimingRecord>(header.LeadInCount);
        for (var i = 0; i < header.LeadInCount; i++)
        {
            leadIn.Add(ReadRecord(lines, header.ArmedTick, header.StartTick, header.CollectorVersion));
        }

        var records = new FrameTimingRecord[header.RecordCount];
        for (var i = 0; i < records.Length; i++)
        {
            records[i] = ReadRecord(lines, header.StartTick, header.CutoffTick, header.CollectorVersion);
        }

        var routes = ReadRoutes(lines, header);
        var details = ReadDetails(lines, header, out var detailIndex, cancellationToken);
        var gpu = ReadGpu(lines, header, details, detailIndex);
        // Only the linked contributor projections still need the validation index.
        if (!projectDetails || details is null ||
            (!SupportsRoutes(header.CollectorVersion) && (details.Groups & (DetailGroup.Queue | DetailGroup.Retirement | DetailGroup.Secondary)) == 0))
            detailIndex = null;

        if (lines.TryReadLine(out _))
        {
            throw new InvalidDataException("Unexpected data after the last frame timing record.");
        }

        var leadInEvidence = leadIn.MoveToImmutable();
        var cadenceReadValidated = header.ReadValidated || header.CadenceReadValidated == true;
        var localizedCadenceLoss = cadenceLosses.Count == 1 ? cadenceLosses[0] : (FrameTimingCaptureCadenceLoss?)null;
        var unverifiedReplayInRange = hasCollectorValidation &&
                                      ValidateCollectorRows(leadInEvidence.AsSpan(), records, cadenceReadValidated, localizedCadenceLoss,
                                                            header.CadenceUncertainFromTick, header.CadenceUncertainty,
                                                            header.ArmedTick, header.StartTick, header.CollectorVersion, details, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        var summary = FrameTimingCaptureSummary.CreateOwned(
            header.SessionId,
            header.StartTick,
            header.CutoffTick,
            header.ClockFrequency,
            header.Capacity,
            header.DroppedRecords,
            header.UnreadRecords,
            header.ReadValidated,
            records,
            nonCadenceLosses.MoveToImmutable(),
            cadenceLosses.MoveToImmutable(),
            cadenceReadValidated,
            header.CadenceUncertainFromTick,
            header.CadenceUncertainty is { } bounds ? ImmutableArray.Create(bounds) : default,
            cancellationToken, hasReplayEvidence: hasCollectorValidation && header.CollectorVersion >= 4,
            completionReadValidated: header.CompletionReadValidated == true, routes: routes);
        if (summary.CoverageComplete != header.CoverageComplete)
        {
            throw new InvalidDataException("Recorded frame timing coverage does not match the stored evidence.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var entryOnlyQualification = FrameTimingCaptureQualification.Analyze(
            header.ArmedTick, summary, leadInEvidence, header.LeadInCoverageComplete, legacyAnalysisCarryover: false, cancellationToken);
        var options = header.Options with { Details = details?.Groups ?? default, GpuTiming = gpu is not null };
        var capture = new FrameTimingFrozenCapture(
            options, header.StopReason, summary, header.ArmedTick, leadInEvidence, header.LeadInCoverageComplete,
            EffectiveQualification(entryOnlyQualification, unverifiedReplayInRange))
        {
            CollectorVersion = header.CollectorVersion,
            Details = details,
            Gpu = gpu,
        };

        // Standard files can predate the replay correction. Sanitized files must store the effective result.
        var sanitized = header.SanitizationVersion is 1;
        if (capture.Qualification with { Reason = header.Qualification.Reason } != header.Qualification &&
            (sanitized || entryOnlyQualification with { Reason = header.Qualification.Reason } != header.Qualification))
        {
            // Older v1 exports retained valid evidence but could mark a start-tick idle as affected.
            // Require an exact match to that former calculation and return the corrected result.
            if (header.CollectorVersion != 1 || header.Qualification.Status != FrameTimingCaptureQualificationStatus.Affected ||
                entryOnlyQualification.Status == FrameTimingCaptureQualificationStatus.Affected ||
                FrameTimingCaptureQualification.Analyze(
                    header.ArmedTick, summary, leadInEvidence, header.LeadInCoverageComplete, legacyAnalysisCarryover: true, cancellationToken: cancellationToken)
                    with { Reason = header.Qualification.Reason } != header.Qualification)
                throw new InvalidDataException("Recorded closed-window qualification does not match the stored evidence.");
        }

        if (sanitized)
            Sanitization.ValidateEvidence(header, capture, cancellationToken);

        // Reuse validation's operation positions without retaining the index in the imported capture.
        if (projectDetails && details is not null)
            capture = capture with { DetailView = FrameTimingDetailProjection.Create(details, summary, cancellationToken, detailIndex) };

        cancellationToken.ThrowIfCancellationRequested();
        return new(capture, HasReducedCollectorValidation: !hasCollectorValidation) { IsSanitized = sanitized };
    }

    // Both the reader and the sharing writer must explain the effective result, including missing entry evidence.
    private static FrameTimingCaptureQualification EffectiveQualification(FrameTimingCaptureQualification qualification, bool unverifiedReplay) =>
        unverifiedReplay && qualification.Status == FrameTimingCaptureQualificationStatus.Qualified
            ? qualification with
            {
                Status = FrameTimingCaptureQualificationStatus.Unknown,
                Reason = "A retained replay in the measured range lacks verified renderer-entry evidence.",
            }
            : qualification;

    // Metric compatibility does not imply that this reader knows a collector's evidence rules.
    private static bool SupportsCollectorValidation(int collectorVersion) => collectorVersion is >= 1 and <= GpuCollectorVersion;

    private static void ValidateHeader(CaptureHeader header)
    {
        if (header.SanitizationVersion is not null)
            Sanitization.ValidateMetadata(header);

        var hasCollectorValidation = SupportsCollectorValidation(header.CollectorVersion);
        var cadenceReadValidated = header.ReadValidated || header.CadenceReadValidated == true;
        if (header.ClockFrequency <= 0 || header.SessionId <= 0 || header.ArmedTick < 0 ||
            header.StartTick < header.ArmedTick || header.CutoffTick < header.StartTick ||
            header.Capacity is <= 0 or > MaximumRecordCount || header.RecordCount < 0 || header.RecordCount > header.Capacity ||
            header.LeadInCount is < 0 or > MaximumLeadInCount ||
            header.NonCadenceLossCount is < 0 or > MaximumRecordCount || header.CadenceLossCount is < 0 or > MaximumRecordCount ||
            header.DroppedRecords < 0 || header.UnreadRecords < 0 || header.UnreadRecords > header.Capacity ||
            (header.ReadValidated && header.UnreadRecords != 0) ||
            (header.CadenceReadValidated is not null && (header.ReadValidated || header.CadenceReadValidated != true)) ||
            (header.CompletionReadValidated is not null &&
             (header.CompletionReadValidated != true || header.CollectorVersion < 4 || header.CadenceReadValidated != true ||
              header.CadenceUncertainFromTick is not null)) ||
            (header.CadenceUncertainFromTick is { } legacyBound &&
             (header.CadenceReadValidated != true || legacyBound <= header.StartTick || legacyBound >= header.CutoffTick)) ||
            (hasCollectorValidation &&
             ((cadenceReadValidated && header.DroppedRecords > 1) ||
              header.NonCadenceLossCount + header.CadenceLossCount > (header.DroppedRecords == 1 ? 1 : 0))) ||
            header.Options.LeadIn < TimeSpan.Zero || header.Options.Duration <= TimeSpan.Zero ||
            !double.IsFinite(header.Options.Settings.TargetRate) || header.Options.Settings.TargetRate is <= 0 ||
            !double.IsFinite(1000 / header.Options.Settings.TargetRate) || header.CollectorVersion <= 0 ||
            header.Qualification.ReplayEntries < 0)
        {
            throw new InvalidDataException("Invalid frame timing capture metadata.");
        }

        ValidateRouteHeader(header);
        header.Details?.Validate(header);
        if ((header.CollectorVersion is 6 or GpuCollectorVersion) != (header.Gpu is not null))
            throw new InvalidDataException("GPU metadata does not match the capture collector.");

        header.Gpu?.Validate(header);
        if (header.CadenceUncertainty is { } bounds)
        {
            if (bounds.Length == 0 || header.CadenceUncertainFromTick is not null || header.CadenceReadValidated != true)
                throw new InvalidDataException("Invalid source-specific cadence uncertainty.");

            var seen = new HashSet<FrameTimingSource>();
            foreach (var bound in bounds)
            {
                if (bound.Source == FrameTimingSource.None || !SupportsSource(header.CollectorVersion, bound.Source) || !seen.Add(bound.Source) ||
                    bound.FromTick < header.StartTick || bound.FromTick >= header.CutoffTick)
                    throw new InvalidDataException("Invalid source-specific cadence uncertainty.");
            }
        }

        if (hasCollectorValidation)
            ValidateCaptureTiming(header);
    }

    private static void ValidateCaptureTiming(CaptureHeader header)
    {
        try
        {
            var leadInTicks = FrameTimingCaptureTicks.FromDuration(header.Options.LeadIn, header.ClockFrequency);
            var nominalStart = FrameTimingCaptureTicks.Add(header.ArmedTick, leadInTicks);
            var nominalDeadline = header.Options.Duration is { } duration
                                      ? FrameTimingCaptureTicks.Add(nominalStart, FrameTimingCaptureTicks.FromDuration(duration, header.ClockFrequency))
                                      : (long?)null;
            if (header.StartTick != Math.Min(nominalStart, header.CutoffTick))
                throw new InvalidDataException("The capture start does not match its declared lead-in and cutoff.");

            var isDeadline = header.StopReason == FrameTimingCaptureStopReason.Deadline;
            if (nominalDeadline is { } deadline)
            {
                if (header.CutoffTick > deadline || isDeadline != (header.CutoffTick == deadline))
                    throw new InvalidDataException("The capture cutoff or stop reason does not match its nominal deadline.");
            }
            else if (isDeadline)
            {
                throw new InvalidDataException("A deadline stop requires a timed capture duration.");
            }
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("The capture timing exceeds the declared clock's range.", ex);
        }
    }

    private static void ValidateLoss(FrameTimingRecordLoss loss, CaptureHeader header)
    {
        if (loss.LatestStartTick < header.StartTick || loss.LatestStartTick >= header.CutoffTick ||
            loss.EarliestEndTick < header.StartTick || loss.EarliestEndTick >= header.CutoffTick)
            throw new InvalidDataException("A lost span lies outside the capture range.");
    }

    private static void ValidateLoss(FrameTimingCaptureCadenceLoss loss, CaptureHeader header)
    {
        if (loss.Source == FrameTimingSource.None || !SupportsSource(header.CollectorVersion, loss.Source) || loss.StartTick < header.StartTick ||
            loss.EndTick < loss.StartTick || loss.EndTick >= header.CutoffTick)
            throw new InvalidDataException("A lost cadence entry lies outside the capture range.");

        if (SupportsCollectorValidation(header.CollectorVersion) && loss.EndTick != loss.StartTick)
            throw new InvalidDataException("A cadence loss must identify a single entry tick.");
    }

    private static bool ValidateCollectorRows(
        ReadOnlySpan<FrameTimingRecord> leadIn, ReadOnlySpan<FrameTimingRecord> records, bool cadenceReadValidated,
        FrameTimingCaptureCadenceLoss? localizedLoss, long? cadenceUncertainFromTick,
        ReadOnlySpan<FrameTimingCadenceBound> cadenceUncertainty, long armedTick, long measuredStartTick,
        int collectorVersion, FrameTimingDetails? details, CancellationToken cancellationToken, Sanitization? mapping = null)
    {
        var separateCallbackBoundaries = collectorVersion >= 2;
        // A source is assigned to an operation before any child rows are issued, even when the root
        // isn't retained. Lead-in evidence can share an operation with rows in the measured range.
        var operations = new Dictionary<long, OperationRows>(mapping?.OperationCapacity ?? 0);
        var snapshots = new Dictionary<long, SnapshotRows>();
        List<(long EntryTick, long EndTick, long SnapshotId, int ThreadId, bool HasExplicitEntry)>? elapsedReplays = null;
        var hasUnidentifiedReplay = false;
        List<(long Tick, int ThreadId, long SnapshotId)>? replayEntries = null;
        Dictionary<long, (int ThreadId, long? SnapshotId, long Tick, FrameTimingOutcome Outcome, FrameTimingSource Source)>? linkedEntries = null;
        Dictionary<long, PublicationMarker>? stepPublications = null;
        Dictionary<long, (long? SnapshotId, long Tick)>? hiddenPublications = null;
        Dictionary<long, long>? uiFinalizations = null;
        Dictionary<(long OperationId, FrameTimingSpan Span), FrameTimingInterval>? retainedParents = null;
        foreach (ref readonly var record in leadIn)
            ValidateRow(mapping is null ? record : mapping.Map(record));
        foreach (ref readonly var record in records)
            ValidateRow(mapping is null ? record : mapping.Map(record));

        if (linkedEntries is not null)
        {
            if (SupportsRoutes(collectorVersion))
                ValidateReplayParents(leadIn);
            ValidateReplayParents(records);
        }

        // A callback that crossed the measurement boundary may survive only as a contributor.
        // Only callback roots and renderer entries link to Summary operations. Queue and retirement links use contributor IDs.
        if (SupportsRoutes(collectorVersion) && details is not null)
        {
            foreach (ref readonly var detail in details.Records.AsSpan())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (detail.Link == 0 || detail.Phase is not (DetailPhase.FrameworkUpdate or DetailPhase.KernelPresent or
                                                            DetailPhase.OverlayCallback or DetailPhase.MainReplay))
                    continue;

                var contributor = mapping is null ? detail : mapping.Map(detail);
                var link = contributor.Link;
                if (operations.TryGetValue(link, out var operation) &&
                    (operation.HasReplayEntry != (detail.Phase == DetailPhase.MainReplay) ||
                     (detail.Source != FrameTimingSource.None && operation.Source != FrameTimingSource.None && detail.Source != operation.Source) ||
                     (detail.Role != FrameTimingRole.Unknown && operation.Role != FrameTimingRole.Unknown && detail.Role != operation.Role)))
                    throw new InvalidDataException("Contributor disagrees with the linked presentation operation.");

                if (linkedEntries != null && linkedEntries.TryGetValue(link, out var entry) &&
                    (detail.Phase != DetailPhase.OverlayCallback ||
                     (detail.Source != FrameTimingSource.None && !IsOverlay(detail.Source)) ||
                     contributor.ThreadId != entry.ThreadId || contributor.StartTick > entry.Tick ||
                     (contributor.EndTick != 0 && contributor.EndTick < entry.Tick) ||
                     detail.Role is FrameTimingRole.Observation or FrameTimingRole.Correlation ||
                     (entry.Source != FrameTimingSource.None && detail.Source != FrameTimingSource.None && entry.Source != detail.Source)))
                    throw new InvalidDataException("Renderer entry disagrees with its parent contributor.");
            }
        }

        void ValidateReplayParents(ReadOnlySpan<FrameTimingRecord> rows)
        {
            foreach (ref readonly var source in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = mapping is null ? source : mapping.Map(source);
                if (!linkedEntries!.TryGetValue(record.OperationId, out var entry))
                    continue;

                // The parent can cross either boundary. Check only the rows retained for it.
                if (record.ThreadId != entry.ThreadId ||
                    record.Source is FrameTimingSource.FrameworkUpdate or FrameTimingSource.KernelPresent ||
                    (entry.Source != FrameTimingSource.None && record.Source != entry.Source) ||
                    record.Role is FrameTimingRole.Observation or FrameTimingRole.Correlation ||
                    record.Span == FrameTimingSpan.CaptureReplayEntry ||
                    (record.Kind == FrameTimingRecordKind.Cadence && record.StartTick > entry.Tick) ||
                    (SupportsRoutes(collectorVersion) && record is { Span: FrameTimingSpan.OverlayCallback, Kind: FrameTimingRecordKind.Elapsed } &&
                     (record.StartTick > entry.Tick || record.EndTick < entry.Tick)) ||
                    (record.Span == FrameTimingSpan.MainReplay &&
                     (record.SnapshotId != entry.SnapshotId || record.Outcome != entry.Outcome ||
                      record.StartTick < entry.Tick || (record.SnapshotId.HasValue && record.EffectiveSnapshotAgeSampleTick != entry.Tick))))
                    throw new InvalidDataException("Renderer entry disagrees with its parent operation.");
            }
        }

        // The two markers can be retained independently. If both were recorded, the same Step
        // produced them under one write lock, with the ordinary publication sampled first.
        if (stepPublications is not null && hiddenPublications is not null)
        {
            foreach (var (operationId, hidden) in hiddenPublications)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!stepPublications.TryGetValue(operationId, out var ordinary))
                    continue;
                if (hidden.SnapshotId != ordinary.SnapshotId)
                    throw new InvalidDataException("Publication markers for one Step disagree on the snapshot ID.");
                if (hidden.Tick < ordinary.Tick)
                    throw new InvalidDataException("A hidden publication precedes the ordinary Step publication.");
            }
        }

        if (uiFinalizations is not null)
        {
            foreach (var (operationId, finalizedTick) in uiFinalizations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The publishing Step uses its UiFinalize end as the origin for every recorded age.
                // Either marker can identify the snapshot when the other marker was not retained.
                if (stepPublications is not null && stepPublications.TryGetValue(operationId, out var ordinary))
                    BindUiFinalization(ordinary.SnapshotId, finalizedTick);
                else if (hiddenPublications is not null && hiddenPublications.TryGetValue(operationId, out var hidden) &&
                         hidden.SnapshotId is > 0 and var hiddenSnapshotId)
                    BindUiFinalization(hiddenSnapshotId, finalizedTick);
            }
        }

        // A publication replaces lower IDs and completes before the next Step can finalize UI.
        // A replay of a newer snapshot also proves replacement, even if its publication is absent.
        // Descending IDs keep the bounds independent of file or same-tick row order.
        var earliestNewerPublication = long.MaxValue;
        var earliestNewerFinalization = long.MaxValue;
        var earliestNewerReplay = long.MaxValue;
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var snapshotId in snapshots.Keys.OrderDescending())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = snapshots[snapshotId];
            if (snapshot.LatestReplayEndTick is { } replayEndTick)
            {
                if (replayEndTick > earliestNewerPublication)
                    throw new InvalidDataException("A replay ends after a newer snapshot was published.");
                if (replayEndTick > earliestNewerReplay)
                    throw new InvalidDataException("A replay ends after a newer snapshot entered replay.");
            }

            if (snapshot.LatestPublicationTick is { } latestPublicationTick)
            {
                if (latestPublicationTick > earliestNewerPublication)
                    throw new InvalidDataException("Snapshot publication order disagrees with snapshot IDs.");
                if (latestPublicationTick > earliestNewerFinalization)
                    throw new InvalidDataException("An older snapshot was published after a newer snapshot was finalized.");
            }

            if (snapshot.EarliestPublicationTick is { } publicationTick)
                earliestNewerPublication = Math.Min(earliestNewerPublication, publicationTick);
            if (snapshot.FinalizationTick is { } finalizedTick)
                earliestNewerFinalization = Math.Min(earliestNewerFinalization, finalizedTick);
            if (snapshot.EarliestReplayTick is { } replayTick)
                earliestNewerReplay = Math.Min(earliestNewerReplay, replayTick);
        }

        var unidentifiedReplayFollowsElapsed = false;
        var hasSharedElapsedEntryTick = false;
        if (elapsedReplays is { Count: > 1 })
        {
            // The render lock serializes calls regardless of snapshot identity. Sorting by entry
            // then end places a zero-tick replay before a positive replay with the same entry.
            cancellationToken.ThrowIfCancellationRequested();
            elapsedReplays.Sort();
            var previous = elapsedReplays[0];
            var firstMeasuredReplayEntry = previous.EndTick >= measuredStartTick ? previous.EntryTick : long.MaxValue;
            for (var i = 1; i < elapsedReplays.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var replay = elapsedReplays[i];
                hasSharedElapsedEntryTick |= replay.EntryTick == previous.EntryTick;
                if (replay.EntryTick < previous.EndTick)
                {
                    throw new InvalidDataException(replay.SnapshotId != 0 && replay.SnapshotId == previous.SnapshotId
                                                       ? "Elapsed replays of the same snapshot overlap."
                                                       : "Elapsed main replays overlap.");
                }

                // An earlier completion rules out a lead-in entry for the next replay. An
                // equal-tick pair of zero-length rows alone does not prove which came first.
                if (replay.SnapshotId == 0 && firstMeasuredReplayEntry < replay.EndTick)
                    unidentifiedReplayFollowsElapsed = true;
                if (replay.EndTick >= measuredStartTick)
                    firstMeasuredReplayEntry = Math.Min(firstMeasuredReplayEntry, replay.EntryTick);

                previous = replay;
            }
        }

        if (elapsedReplays is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            replayEntries?.Sort();
            foreach (var replay in elapsedReplays)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A point at an endpoint can belong to either call. Only a strict interior point
                // needs to be explained by the legacy order (begin elapsed, record entry, draw).
                var tickAfterEntry = replay.EntryTick + 1;
                if (replayEntries is null || tickAfterEntry >= replay.EndTick)
                    continue;

                var index = replayEntries.BinarySearch((tickAfterEntry, int.MinValue, long.MinValue));
                if (index < 0)
                    index = ~index;
                if (index == replayEntries.Count || replayEntries[index].Tick >= replay.EndTick)
                    continue;

                var point = replayEntries[index];
                // In v1 the independently recorded companion can be inside this elapsed span.
                // Both rows can lack snapshot metadata. If present, its finalization is checked above.
                if (separateCallbackBoundaries || replay.HasExplicitEntry ||
                    point.ThreadId != replay.ThreadId || point.SnapshotId != replay.SnapshotId ||
                    (index + 1 < replayEntries.Count && replayEntries[index + 1].Tick < replay.EndTick))
                    throw new InvalidDataException("A renderer entry falls inside an elapsed main replay.");
            }
        }

        foreach (var operation in operations.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation.CadenceTick is null && operation.CallbackEndTick is null)
                continue;

            if (operation.HasCadenceBeforeCapture && operation.CadenceTick is not null)
                throw new InvalidDataException("A callback with pre-capture cadence evidence cannot also have a retained cadence entry.");

            // Either callback row establishes the start. Only a retained completion establishes the end.
            var callbackStart = operation.CallbackStartTick ?? operation.CadenceTick.GetValueOrDefault();
            if (operation.ElapsedBounds is { } elapsed &&
                (elapsed.StartTick < callbackStart ||
                 (operation.CallbackEndTick is { } callbackEndTick && elapsed.EndTick > callbackEndTick)))
                throw new InvalidDataException("An elapsed timing row lies outside its callback.");

            if (!cadenceReadValidated || operation.CadenceTick is not null || operation.HasCadenceBeforeCapture)
                continue;

            var uncertainFrom = cadenceUncertainFromTick;
            foreach (ref readonly var bound in cadenceUncertainty)
            {
                if (bound.Source == operation.Source)
                    uncertainFrom = bound.FromTick;
            }

            if (callbackStart >= uncertainFrom)
                continue;

            // For v2 a localized loss can identify an earlier cadence tick, but never a later one.
            if (localizedLoss is not { } loss || loss.Source != operation.Source ||
                (separateCallbackBoundaries ? loss.StartTick > callbackStart : loss.StartTick != callbackStart))
                throw new InvalidDataException("A completed callback is missing its cadence entry despite validated coverage.");

            // A localized loss identifies one dropped entry, even if several operations share its tick.
            localizedLoss = null;
        }

        if (retainedParents is not null)
        {
            foreach (ref readonly var record in leadIn)
                ValidateNestedBounds(mapping is null ? record : mapping.Map(record));
            foreach (ref readonly var record in records)
                ValidateNestedBounds(mapping is null ? record : mapping.Map(record));
        }

        if (unidentifiedReplayFollowsElapsed || HasMissingReplayEntry())
            return true;

        if (hasUnidentifiedReplay)
        {
            var firstKnownEntry = long.MaxValue;
            foreach (ref readonly var source in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = mapping is null ? source : mapping.Map(source);
                if (record is { Span: FrameTimingSpan.CaptureReplayEntry, SnapshotId: > 0 })
                    firstKnownEntry = Math.Min(firstKnownEntry, record.StartTick);
            }

            foreach (ref readonly var source in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = mapping is null ? source : mapping.Map(source);
                if (record is not { Span: FrameTimingSpan.MainReplay, SnapshotId: null })
                    continue;

                // The entry and elapsed row use the same locked snapshot and session. A known point
                // strictly before this draw ends must be from a different, earlier renderer call.
                if (firstKnownEntry < record.EndTick)
                    return true;

                var operation = operations[record.OperationId];
                if (operation.CadenceTick >= measuredStartTick || operation.CallbackStartTick >= measuredStartTick ||
                    (operation.ReplayReaderGuardEndTick is { } guardEnd && guardEnd >= measuredStartTick && guardEnd <= record.StartTick) ||
                    (retainedParents is not null && retainedParents.TryGetValue((record.OperationId, FrameTimingSpan.MainRender), out var parent) &&
                     parent.StartTick >= measuredStartTick))
                    return true;
            }
        }

        return false;

        bool HasMissingReplayEntry()
        {
            if (elapsedReplays is null)
                return false;

            if (separateCallbackBoundaries && hasSharedElapsedEntryTick)
                elapsedReplays.Sort(static (a, b) => (a.EntryTick, a.ThreadId, a.SnapshotId).CompareTo((b.EntryTick, b.ThreadId, b.SnapshotId)));

            var nextPoint = 0;
            foreach (var replay in elapsedReplays)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (replay.EntryTick < measuredStartTick || !(replay.HasExplicitEntry || (separateCallbackBoundaries && replay.SnapshotId > 0)))
                    continue;

                if (replayEntries is null)
                    return true;

                var key = (replay.EntryTick, replay.ThreadId, replay.SnapshotId);
                if (!separateCallbackBoundaries)
                {
                    if (replayEntries.BinarySearch(key) < 0)
                        return true;

                    continue;
                }

                // Distinct calls can share a clock tick, but cannot share an entry observation.
                while (nextPoint < replayEntries.Count && replayEntries[nextPoint].CompareTo(key) < 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    nextPoint++;
                }

                if (nextPoint == replayEntries.Count || replayEntries[nextPoint++] != key)
                    return true;
            }

            return false;
        }

        void BindUiFinalization(long snapshotId, long finalizedTick)
        {
            var snapshot = snapshots[snapshotId];
            if (finalizedTick <= 0)
                throw new InvalidDataException("A known snapshot must have a positive finalization tick.");
            if (snapshot.FinalizationTick is { } ageDerivedTick && ageDerivedTick != finalizedTick)
                throw new InvalidDataException("Snapshot ages disagree with the publishing Step's retained UiFinalize end tick.");

            snapshot = snapshot with { FinalizationTick = finalizedTick };
            ValidateSnapshotFinalization(snapshot);
            snapshots[snapshotId] = snapshot;
        }

        void ValidateRow(in FrameTimingRecord record)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!operations.TryGetValue(record.OperationId, out var operation))
                operation = new(record.Source, record.Role);

            var isEntry = record.Kind == FrameTimingRecordKind.Cadence;
            var isElapsed = record.Kind == FrameTimingRecordKind.Elapsed;
            var isCompletion = isElapsed && record.Span is
                FrameTimingSpan.FrameworkUpdate or FrameTimingSpan.KernelPresent or FrameTimingSpan.OverlayCallback;
            var hasCompletion = operation.CallbackEndTick.HasValue;
            if (record.CadenceBeforeCaptureTick is { } beforeCapture &&
                (collectorVersion < 3 || !isCompletion || record.StartTick < measuredStartTick || beforeCapture < 0 ||
                 beforeCapture > measuredStartTick || (beforeCapture == measuredStartTick && measuredStartTick != armedTick)))
                throw new InvalidDataException("Invalid pre-capture cadence evidence.");

            // Each callback has at most one target decision. Contention is separate from delivery.
            var singleton = record.Span switch
            {
                FrameTimingSpan.MainDelivery or FrameTimingSpan.MainDuplicate or FrameTimingSpan.MainAmbiguousRepeat or
                FrameTimingSpan.MainRejected => FrameTimingSpan.MainDelivery,
                FrameTimingSpan.MainContention or FrameTimingSpan.MainMiss => record.Span,
                FrameTimingSpan.SecondaryDraw or FrameTimingSpan.SecondaryPresent => FrameTimingSpan.None,
                _ when isElapsed && !isCompletion => record.Span,
                _ => FrameTimingSpan.None,
            };
            var spanBit = singleton == FrameTimingSpan.None ? 0 : 1UL << (int)singleton;
            var isReadyAttempt = record.Span == FrameTimingSpan.MainReadyAttempt;
            var isReplayEntry = record.Span == FrameTimingSpan.CaptureReplayEntry;
            if (record.ReplayParentId != 0 &&
                (!isReplayEntry || collectorVersion < 4 || record.ReplayParentId < 0 || record.ReplayParentId >= record.OperationId ||
                 !(linkedEntries ??= []).TryAdd(record.ReplayParentId, (record.ThreadId, record.SnapshotId, record.StartTick, record.Outcome, record.Source))))
                throw new InvalidDataException("Invalid renderer entry parent operation.");
            if (isReplayEntry && collectorVersion >= 4 &&
                record.Outcome is not (FrameTimingOutcome.Unknown or FrameTimingOutcome.Completed or FrameTimingOutcome.Failed))
                throw new InvalidDataException("Invalid renderer entry outcome.");
            if ((isEntry && operation.CadenceTick is not null) || (isCompletion && hasCompletion))
                throw new InvalidDataException("Duplicate callback entry or completion for one operation.");
            if ((operation.SingletonSpans & spanBit) != 0)
            {
                if (!isElapsed)
                    throw new InvalidDataException("Duplicate presentation decision for one operation.");
                throw new InvalidDataException(record.Span == FrameTimingSpan.MainReplay
                                                   ? "Duplicate main replay for one operation."
                                                   : $"Duplicate elapsed span {record.Span} for one operation.");
            }

            if (isReadyAttempt && operation.HasReadyAttempt)
                throw new InvalidDataException("Duplicate main ready attempt for one operation.");
            if (isReplayEntry && operation.HasReplayEntry)
                throw new InvalidDataException("Duplicate renderer entry for one operation.");
            if (record.Source != operation.Source)
                throw new InvalidDataException("Rows for one operation disagree on their source.");
            if (record.Role != operation.Role)
                throw new InvalidDataException("Rows for one operation disagree on their callback role.");
            var cadenceTick = isEntry ? record.StartTick : operation.CadenceTick;
            var callbackStartTick = isCompletion ? record.StartTick : operation.CallbackStartTick;
            if (cadenceTick is { } cadence && callbackStartTick is { } start &&
                (separateCallbackBoundaries ? cadence > start : cadence != start))
            {
                throw new InvalidDataException(separateCallbackBoundaries
                                                   ? "Callback elapsed start precedes its cadence entry."
                                                   : "Callback entry and completion disagree on their start tick.");
            }

            ValidateSnapshotRow(record);
            if (record.Span == FrameTimingSpan.MainReplay)
            {
                var snapshotId = record.SnapshotId.GetValueOrDefault();
                hasUnidentifiedReplay |= snapshotId == 0;
                (elapsedReplays ??= []).Add((record.EffectiveSnapshotAgeSampleTick, record.EndTick, snapshotId,
                                            record.ThreadId, record.SnapshotAgeSampleTick != 0));
            }
            else if (isReplayEntry)
            {
                (replayEntries ??= []).Add((record.StartTick, record.ThreadId, record.SnapshotId.GetValueOrDefault()));
            }

            if (record.Span == FrameTimingSpan.CaptureHiddenPublication &&
                !(hiddenPublications ??= []).TryAdd(record.OperationId, (record.SnapshotId, record.StartTick)))
                throw new InvalidDataException("Duplicate hidden publication for one Step.");

            var elapsedBounds = operation.ElapsedBounds;
            if (isElapsed || singleton >= FrameTimingSpan.MainDelivery)
            {
                if (record.Span == FrameTimingSpan.UiFinalize)
                    (uiFinalizations ??= []).Add(record.OperationId, record.EndTick);

                if (record.Span is FrameTimingSpan.MainAdmission or FrameTimingSpan.MainRender or FrameTimingSpan.Step or FrameTimingSpan.SecondaryWork)
                    (retainedParents ??= []).Add((record.OperationId, record.Span), new(record.StartTick, record.EndTick));

                // For MainReplay, an explicit entry tick is inside the enclosing callback too.
                var earliestTick = record.EffectiveSnapshotAgeSampleTick;
                elapsedBounds = elapsedBounds is { } bounds
                                    ? new(Math.Min(bounds.StartTick, earliestTick), Math.Max(bounds.EndTick, record.EndTick))
                                    : new(earliestTick, record.EndTick);
            }

            operations[record.OperationId] = operation with
            {
                CadenceTick = cadenceTick,
                CallbackStartTick = callbackStartTick,
                CallbackEndTick = isCompletion ? record.EndTick : operation.CallbackEndTick,
                HasCadenceBeforeCapture = operation.HasCadenceBeforeCapture || record.CadenceBeforeCaptureTick.HasValue,
                ReplayReaderGuardEndTick = record.Span == FrameTimingSpan.ReplayReaderGuard ? record.EndTick : operation.ReplayReaderGuardEndTick,
                SingletonSpans = operation.SingletonSpans | spanBit,
                HasReadyAttempt = isReadyAttempt || operation.HasReadyAttempt,
                HasReplayEntry = isReplayEntry || operation.HasReplayEntry,
                ElapsedBounds = elapsedBounds,
            };
        }

        void ValidateNestedBounds(in FrameTimingRecord record)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record.Kind != FrameTimingRecordKind.Elapsed)
                return;

            // A child can be retained even if an enclosing span crosses the capture boundary.
            for (var parent = GetElapsedParent(record.Span); parent != FrameTimingSpan.None; parent = GetElapsedParent(parent))
            {
                if (retainedParents!.TryGetValue((record.OperationId, parent), out var bounds) &&
                    (record.EffectiveSnapshotAgeSampleTick < bounds.StartTick || record.EndTick > bounds.EndTick))
                    throw new InvalidDataException($"A timing record lies outside its retained {parent} parent.");
            }
        }

        void ValidateSnapshotRow(in FrameTimingRecord record)
        {
            if (record is { Span: FrameTimingSpan.CaptureHiddenPublication, HasCaptureControls: true })
                throw new InvalidDataException("Hidden publication cannot contain capture controls.");
            if (record is { Span: FrameTimingSpan.CaptureHiddenPublication, Outcome: not FrameTimingOutcome.Unknown })
                throw new InvalidDataException("Hidden publication must have an Unknown outcome.");

            var isReplay = record.Span is FrameTimingSpan.MainReplay or FrameTimingSpan.CaptureReplayEntry;
            if (isReplay && !(record is { SnapshotId: null, SnapshotAgeTicks: null } or { SnapshotId: > 0, SnapshotAgeTicks: >= 0 }))
                throw new InvalidDataException("A replay must have a positive snapshot ID and age of zero or more, or neither.");

            var isStepPublication = record is { Span: FrameTimingSpan.Step, Kind: FrameTimingRecordKind.Publication };
            if (isStepPublication)
            {
                if (record.SnapshotId is not > 0)
                    throw new InvalidDataException("Step publication requires a positive snapshot ID.");
                if (record.Outcome != FrameTimingOutcome.Completed)
                    throw new InvalidDataException("Step publication must have a Completed outcome.");
                if (!(stepPublications ??= []).TryAdd(record.OperationId, new(record.SnapshotId.GetValueOrDefault(), record.StartTick)))
                    throw new InvalidDataException("Duplicate Step publication for one operation.");
            }

            var isPublication = isStepPublication || record is { Span: FrameTimingSpan.CaptureHiddenPublication, Kind: FrameTimingRecordKind.Point };
            if (record.SnapshotId is not { } snapshotId || snapshotId <= 0 || (!isReplay && !isPublication && record.SnapshotAgeTicks is not >= 0))
                return;

            snapshots.TryGetValue(snapshotId, out var snapshot);
            if (isStepPublication && snapshot.HasStepPublication)
                throw new InvalidDataException("Duplicate Step publication for one snapshot.");

            if (record.SnapshotAgeTicks is >= 0 and var age)
            {
                var finalizedTick = record.EffectiveSnapshotAgeSampleTick - age;
                if (finalizedTick <= 0)
                    throw new InvalidDataException("A known snapshot must have a positive finalization tick.");
                if (snapshot.FinalizationTick is { } previousTick && previousTick != finalizedTick)
                    throw new InvalidDataException("Rows for one snapshot disagree on the finalization tick.");

                snapshot = snapshot with { FinalizationTick = finalizedTick };
            }

            // Both publication samples are taken under the write lock before replay can acquire the read lock.
            // Keep the tightest bounds so validation is independent of which row was read first.
            if (isPublication)
            {
                snapshot = snapshot with
                {
                    EarliestPublicationTick = Math.Min(snapshot.EarliestPublicationTick ?? record.StartTick, record.StartTick),
                    LatestPublicationTick = Math.Max(snapshot.LatestPublicationTick ?? record.StartTick, record.StartTick),
                    HasStepPublication = snapshot.HasStepPublication || isStepPublication,
                };
            }

            if (isReplay)
            {
                snapshot = snapshot with
                {
                    EarliestReplayTick = Math.Min(snapshot.EarliestReplayTick ?? record.EffectiveSnapshotAgeSampleTick,
                                                  record.EffectiveSnapshotAgeSampleTick),
                    LatestReplayEndTick = Math.Max(snapshot.LatestReplayEndTick ?? record.EndTick, record.EndTick),
                };
            }

            if (record is { Span: FrameTimingSpan.CaptureHiddenPublication, ControlsClosedTick: { } hiddenTick })
                snapshot = snapshot with { LatestHiddenBuildTick = Math.Max(snapshot.LatestHiddenBuildTick ?? hiddenTick, hiddenTick) };

            ValidateSnapshotFinalization(snapshot);
            if (snapshot is { LatestPublicationTick: { } publicationTick, EarliestReplayTick: { } replayTick } && replayTick < publicationTick)
                throw new InvalidDataException("A replay starts before its snapshot was published.");

            snapshots[snapshotId] = snapshot;
        }

        static void ValidateSnapshotFinalization(in SnapshotRows snapshot)
        {
            if (snapshot is { EarliestPublicationTick: { } earliestTick, FinalizationTick: { } finalizationTick } && finalizationTick > earliestTick)
                throw new InvalidDataException("A snapshot was finalized after it was published.");
            if (snapshot is { LatestHiddenBuildTick: { } hiddenBuildTick, FinalizationTick: { } knownFinalizationTick } && hiddenBuildTick > knownFinalizationTick)
                throw new InvalidDataException("A hidden build observation follows snapshot finalization.");
        }
    }

    private static FrameTimingSpan GetElapsedParent(FrameTimingSpan span) => span switch
    {
        FrameTimingSpan.MainFrameworkGuard or FrameTimingSpan.MainRenderGuard => FrameTimingSpan.MainAdmission,
        FrameTimingSpan.ReplayDeviceGuard or FrameTimingSpan.ReplayRenderGuard or FrameTimingSpan.ReplayReaderGuard or FrameTimingSpan.MainReplay =>
            FrameTimingSpan.MainRender,
        FrameTimingSpan.UiBuild or FrameTimingSpan.UiFinalize or FrameTimingSpan.StepDeviceGuard or FrameTimingSpan.StepWriterGuard or
            FrameTimingSpan.Platform or FrameTimingSpan.SnapshotCopy or FrameTimingSpan.SecondaryWork or FrameTimingSpan.Retirement => FrameTimingSpan.Step,
        FrameTimingSpan.SecondaryDraw or FrameTimingSpan.SecondaryPresent => FrameTimingSpan.SecondaryWork,
        _ => FrameTimingSpan.None,
    };

    private static FrameTimingRecord ReadRecord(CaptureLines lines, long startTick, long cutoffTick, int collectorVersion)
    {
        var record = ReadLine<FrameTimingRecord>(lines, SupportsRoutes(collectorVersion) ? JsonOptions : LegacyRecordOptions);
        ValidateRecord(record, startTick, cutoffTick, collectorVersion);
        return record;
    }

    private static void ValidateRecord(in FrameTimingRecord record, long startTick, long cutoffTick, int collectorVersion)
    {
        if (record.StartTick < startTick || record.EndTick < record.StartTick || record.EndTick >= cutoffTick ||
            (record.Kind != FrameTimingRecordKind.Elapsed && record.EndTick != record.StartTick))
        {
            throw new InvalidDataException("Invalid timing record or record outside the declared range.");
        }

        if (!SupportsSource(collectorVersion, record.Source) || !ValidRole(record.Source, record.Role) ||
            !HasValidRecordBoundary(record, SupportsRoutes(collectorVersion)))
        {
            throw new InvalidDataException("Invalid timing record kind, span, or source.");
        }

        if (record.SnapshotAgeSampleTick != 0 &&
            (record is not { Span: FrameTimingSpan.MainReplay, Kind: FrameTimingRecordKind.Elapsed, SnapshotId: > 0, SnapshotAgeTicks: >= 0 } ||
             record.SnapshotAgeSampleTick < 0 || record.SnapshotAgeSampleTick > record.StartTick))
        {
            throw new InvalidDataException("Invalid replay age sample tick.");
        }

        // An entry precedes any outcome. A completed elapsed measurement always records one,
        // even when both clock samples are equal.
        if (record is { Kind: FrameTimingRecordKind.Cadence, Outcome: not FrameTimingOutcome.Unknown } or
            { Kind: FrameTimingRecordKind.Elapsed, Outcome: FrameTimingOutcome.Unknown })
        {
            throw new InvalidDataException("Invalid timing record outcome for its kind.");
        }
    }

    private static bool HasValidRecordBoundary(in FrameTimingRecord record, bool supportsRoutes)
    {
        // Callback entries and their elapsed spans share a boundary. Treating an entry as a
        // point instead could silently omit it from cadence without reducing reported coverage.
        var kind = record.Kind;
        var source = record.Source;
        var fromOverlay = IsOverlay(source);
        var fromStep = source is FrameTimingSource.KernelPresent or FrameTimingSource.None;
        var elapsed = kind == FrameTimingRecordKind.Elapsed;
        var point = kind == FrameTimingRecordKind.Point;
        var callback = kind is FrameTimingRecordKind.Cadence or FrameTimingRecordKind.Elapsed;
        if (record.Role == FrameTimingRole.Correlation && record.Span != FrameTimingSpan.OverlayCallback)
            return false;
        if (record.Role == FrameTimingRole.Observation &&
            record.Span is not (FrameTimingSpan.OverlayCallback or FrameTimingSpan.MainDelivery or FrameTimingSpan.MainDuplicate or
                                FrameTimingSpan.MainAmbiguousRepeat or FrameTimingSpan.MainRejected))
            return false;

        return record.Span switch
        {
            FrameTimingSpan.FrameworkUpdate => source == FrameTimingSource.FrameworkUpdate && callback,
            FrameTimingSpan.KernelPresent => source == FrameTimingSource.KernelPresent && callback,
            FrameTimingSpan.OverlayCallback => fromOverlay && callback,
            FrameTimingSpan.FrameworkManagedTick or FrameTimingSpan.FrameworkGuard or FrameTimingSpan.FrameworkNativeUpdate =>
                source == FrameTimingSource.FrameworkUpdate && elapsed,
            FrameTimingSpan.KernelStepAdmission or FrameTimingSpan.KernelNativePresent or FrameTimingSpan.FrameworkReacquisition =>
                source == FrameTimingSource.KernelPresent && elapsed,
            FrameTimingSpan.MainAdmission or FrameTimingSpan.MainFrameworkGuard or FrameTimingSpan.MainRenderGuard or
            FrameTimingSpan.MainPreQueue or FrameTimingSpan.MainPostQueue => fromOverlay && elapsed,
            FrameTimingSpan.MainReadyAttempt => fromOverlay && point,
            FrameTimingSpan.MainContention when source == FrameTimingSource.KernelPresent =>
                supportsRoutes && point && record.Target == FrameTimingTarget.Display,
            FrameTimingSpan.MainDelivery or FrameTimingSpan.MainDuplicate or FrameTimingSpan.MainAmbiguousRepeat or
            FrameTimingSpan.MainRejected or FrameTimingSpan.MainContention =>
                supportsRoutes && fromOverlay && point &&
                (record.Span == FrameTimingSpan.MainRejected || record.Target == FrameTimingTarget.Display),
            FrameTimingSpan.MainMiss => supportsRoutes && source == FrameTimingSource.KernelPresent && point && record.Target == FrameTimingTarget.Display,
            FrameTimingSpan.DxgiNativePresent => source == FrameTimingSource.DxgiPresent && elapsed,
            FrameTimingSpan.LegacyReShadeContinuation => source == FrameTimingSource.LegacyReShadePresent && elapsed,
            FrameTimingSpan.Step => fromStep && (elapsed || kind == FrameTimingRecordKind.Publication),
            FrameTimingSpan.UiBuild or FrameTimingSpan.UiFinalize or FrameTimingSpan.StepDeviceGuard or
            FrameTimingSpan.StepWriterGuard or FrameTimingSpan.Platform or FrameTimingSpan.SnapshotCopy or
            FrameTimingSpan.SecondaryWork or FrameTimingSpan.SecondaryDraw or FrameTimingSpan.SecondaryPresent or
            FrameTimingSpan.Retirement => fromStep && elapsed,
            FrameTimingSpan.MainRender or FrameTimingSpan.ReplayDeviceGuard or FrameTimingSpan.ReplayRenderGuard or
            FrameTimingSpan.ReplayReaderGuard or FrameTimingSpan.MainReplay => (fromOverlay || source == FrameTimingSource.None) && elapsed,
            FrameTimingSpan.CaptureControlsVisible or FrameTimingSpan.CaptureHiddenPublication => fromStep && point,
            FrameTimingSpan.CaptureReplayEntry =>
                point && record.Role == FrameTimingRole.Unknown && (source == FrameTimingSource.None || (supportsRoutes && fromOverlay)),
            FrameTimingSpan.CaptureControlsHidden or FrameTimingSpan.CaptureMonitorActivity or
            FrameTimingSpan.CaptureLiveAnalysisActive or FrameTimingSpan.CaptureLiveAnalysisIdle => source == FrameTimingSource.None && point,
            _ => false,
        };
    }

    private static T ReadLine<T>(CaptureLines lines, JsonSerializerOptions? options = null)
    {
        if (!lines.TryReadLine(out var line))
            throw new InvalidDataException("The frame timing capture is truncated.");

        try
        {
            return JsonSerializer.Deserialize<T>(line, options ?? JsonOptions) ?? throw new InvalidDataException("Missing frame timing capture data.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed frame timing capture data.", ex);
        }
    }

    private static void ThrowIfOversized(long bytes)
    {
        if (bytes > MaximumFileBytes)
            throw new InvalidDataException($"A frame timing capture exceeds the {MaximumFileBytes / (1024 * 1024)} MiB import limit.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private readonly record struct OperationRows(
        FrameTimingSource Source, FrameTimingRole Role, long? CadenceTick = null, long? CallbackStartTick = null, long? CallbackEndTick = null,
        long? ReplayReaderGuardEndTick = null,
        ulong SingletonSpans = 0, bool HasReadyAttempt = false, bool HasReplayEntry = false, bool HasCadenceBeforeCapture = false,
        FrameTimingInterval? ElapsedBounds = null);

    private readonly record struct PublicationMarker(long SnapshotId, long Tick);

    private readonly record struct SnapshotRows(
        long? FinalizationTick, long? EarliestPublicationTick, long? LatestPublicationTick, long? EarliestReplayTick,
        long? LatestReplayEndTick, bool HasStepPublication, long? LatestHiddenBuildTick);

    private sealed record CaptureHeader(
        int MetricVersion,
        int CollectorVersion,
        FrameTimingCaptureOptions Options,
        FrameTimingCaptureStopReason StopReason,
        FrameTimingCaptureQualification Qualification,
        long ArmedTick,
        long SessionId,
        long StartTick,
        long CutoffTick,
        long ClockFrequency,
        int Capacity,
        long DroppedRecords,
        int UnreadRecords,
        bool ReadValidated,
        bool CoverageComplete,
        int RecordCount,
        int LeadInCount,
        bool LeadInCoverageComplete,
        int NonCadenceLossCount,
        int CadenceLossCount,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? CadenceReadValidated = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? CadenceUncertainFromTick = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FrameTimingCadenceBound[]? CadenceUncertainty = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? CompletionReadValidated = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DetailHeader? Details = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GpuHeader? Gpu = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(SanitizationVersionConverter))]
        int? SanitizationVersion = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RouteHeader? Routes = null);

    // An absent marker is standard. A present marker, including an explicit null, must pass this converter.
    private sealed class SanitizationVersionConverter : JsonConverter<int?>
    {
        public override bool HandleNull => true;

        public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var version) && version == 1
                ? version : throw new JsonException("Unsupported sanitization version.");

        public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value ?? throw new JsonException("Missing sanitization version."));
    }

    private sealed class DeclaredEnumNameConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(DeclaredEnumNameConverter<>).MakeGenericType(typeToConvert), nonPublic: true)!;
    }

    private sealed class DeclaredEnumNameConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
    {
        private static readonly FrozenDictionary<string, TEnum> Names = Enum.GetNames<TEnum>().ToFrozenDictionary(
            static name => name, static name => Enum.Parse<TEnum>(name), StringComparer.OrdinalIgnoreCase);

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            // Unlike Enum.TryParse, name lookup never combines comma-separated values, even if the result is declared.
            if (reader.TokenType == JsonTokenType.String)
            {
                // All current names fit. Longer escaped or segmented input still uses the JSON reader's decoder.
                Span<char> buffer = stackalloc char[64];
                ReadOnlySpan<char> name = !reader.HasValueSequence && reader.ValueSpan.Length <= buffer.Length
                                              ? buffer[..reader.CopyString(buffer)]
                                              : reader.GetString().AsSpan();
                if (Names.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var value))
                    return value;
            }

            throw new JsonException($"Expected one declared {typeof(TEnum).Name} name.");
        }

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Enum.GetName(value) ?? throw new JsonException($"Undeclared {typeof(TEnum).Name} value."));
    }

    // Unlike StreamReader.ReadLine, this reader cannot allocate an arbitrarily long input line.
    private sealed class CaptureLines(StreamReader reader, Stream source, CancellationToken cancellationToken)
    {
        private readonly char[] buffer = new char[4096];
        private readonly ArrayBufferWriter<char> partial = new();
        private int position;
        private int length;

        // The returned span is valid until the next read. Only rows spanning buffers need a copy.
        internal bool TryReadLine(out ReadOnlySpan<char> line)
        {
            this.partial.ResetWrittenCount();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (this.position == this.length)
                {
                    this.length = reader.Read(this.buffer);
                    cancellationToken.ThrowIfCancellationRequested();
                    // Enforce the aggregate limit even if another process grows the file after open.
                    ThrowIfOversized(source.Position);
                    this.position = 0;
                    if (this.length == 0)
                    {
                        line = this.partial.WrittenSpan;
                        return !line.IsEmpty;
                    }
                }

                var available = this.buffer.AsSpan(this.position, this.length - this.position);
                var newline = available.IndexOf('\n');
                ReadOnlySpan<char> chunk = newline < 0 ? available : available[..newline];
                if (this.partial.WrittenCount + chunk.Length > MaximumLineLength + 1)
                {
                    throw new InvalidDataException("A frame timing capture line exceeds the supported length.");
                }

                this.position += chunk.Length;
                if (newline < 0)
                {
                    this.partial.Write(chunk);
                    continue;
                }

                this.position++;
                if (this.partial.WrittenCount != 0)
                {
                    this.partial.Write(chunk);
                    chunk = this.partial.WrittenSpan;
                }

                // The CR can be in the preceding buffer.
                line = chunk.TrimEnd('\r');
                return true;
            }
        }
    }
}

/// <summary>A frozen capture reconstructed from disk with its collector provenance and validation status.</summary>
internal sealed record FrameTimingCaptureDocument(FrameTimingFrozenCapture Capture, bool HasReducedCollectorValidation)
{
    /// <summary>Gets the original collector version retained by the imported capture.</summary>
    internal int CollectorVersion => this.Capture.CollectorVersion;

    /// <summary>Gets a value indicating whether this file passed all sanitized v1 checks.</summary>
    internal bool IsSanitized { get; init; }

    /// <summary>Gets a value indicating whether the file has a fully supported, original collector format.</summary>
    internal bool CanSanitize => !this.IsSanitized && !this.HasReducedCollectorValidation && FrameTimingCaptureFile.SupportsSanitization(this.CollectorVersion);
}
