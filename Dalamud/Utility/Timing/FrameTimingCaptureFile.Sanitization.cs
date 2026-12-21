using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>Applies the version 1 sharing rules to all retained rows, including references to absent operations.</summary>
internal static partial class FrameTimingCaptureFile
{
    private sealed partial class Sanitization
    {
        private readonly OrderedIds threads;
        private readonly OrderedIds snapshots;
        private readonly OrderedIds operations;
        private readonly OrderedIds contributors;
        private readonly OrderedIds controls;
        private readonly OrderedIds submissions;
        private readonly OrderedIds devices;
        private readonly FirstUseIds plugins;
        private readonly FirstUseIds viewports;
        private readonly FirstUseIds guards;
        private long earliest = long.MaxValue;

        private Sanitization(CaptureHeader header, FrameTimingFrozenCapture capture, bool validating, CancellationToken token)
        {
            var rows = header.RecordCount + header.LeadInCount;
            var details = header.Details?.RecordCount ?? 0;
            var gpu = header.Gpu?.RecordCount ?? 0;
            this.threads = new(validating, rows + (2 * details) + gpu);
            this.snapshots = new(validating, 1 + rows + details + gpu);
            this.operations = new(validating, (2 * rows) + details);
            this.contributors = new(validating, (4 * details) + (2 * gpu));
            this.controls = new(validating, rows);
            this.submissions = new(validating, gpu);
            this.devices = new(validating, gpu);
            this.plugins = new(validating);
            this.viewports = new(validating);
            this.guards = new(validating);

            this.Scan(header, capture, validating, token);
            foreach (var domain in new[] { this.threads, this.snapshots, this.operations, this.contributors, this.controls, this.submissions, this.devices })
            {
                token.ThrowIfCancellationRequested();
                domain.Finish();
            }

            if (validating)
            {
                if (this.earliest != 1 || this.plugins.Count != (header.Details?.OwnerCount ?? 0))
                    throw new InvalidDataException("Invalid sanitized clock origin or unused owner.");

                this.Header = header;
                return;
            }

            // Keep the exact names of referenced loads. Distinct loads can have the same name.
            var owners = ImmutableArray.CreateBuilder<DetailOwner>(this.plugins.Count);
            owners.Count = this.plugins.Count;
            foreach (var (original, local) in this.plugins.Assignments)
            {
                var name = capture.Details!.Owners[(int)original - 1].Label;
                ValidatePluginName(name);
                owners[local - 1] = new(name, local);
            }

            this.Owners = owners.MoveToImmutable();
            this.Header = this.MapHeader(header);
        }

        internal ImmutableArray<DetailOwner> Owners { get; }

        // Include missing references in the map, but never reserve more validation entries than there are rows.
        internal int OperationCapacity => Math.Min(this.operations.Count, this.Header.LeadInCount + this.Header.RecordCount);

        private CaptureHeader Header { get; }

        internal static Sanitization Create(CaptureHeader header, FrameTimingFrozenCapture capture, CancellationToken token) =>
            new(header, capture, validating: false, token);

        internal static void ValidateMetadata(CaptureHeader header)
        {
            if (header.SanitizationVersion != 1 || !SupportsSanitization(header.CollectorVersion) ||
                header.SessionId != 1 || header.Options.Notes is not { Workload: "", Machine: "" } ||
                header.Options.Settings != SharedSettings(header.Options.Settings))
                throw new InvalidDataException("Invalid sanitized metadata.");
        }

        internal static void ValidateOwner(DetailOwner owner, int expectedGeneration)
        {
            if (owner.Generation != expectedGeneration)
                throw new InvalidDataException("Invalid sanitized owner.");

            ValidatePluginName(owner.Label);
        }

        internal static void ValidateEvidence(CaptureHeader header, FrameTimingFrozenCapture capture, CancellationToken token)
        {
            // Earlier v1 writers left this empty. A stored explanation must agree with the evidence.
            if (header.Qualification.Reason != string.Empty && header.Qualification.Reason != capture.Qualification.Reason)
                throw new InvalidDataException("Inconsistent sanitized qualification explanation.");

            _ = new Sanitization(header, capture, validating: true, token);
        }

        // Validate translated values using the same collector rules as import. Project each pass from the
        // immutable source so publishing a maximum-size capture never requires a second full record set.
        internal CaptureHeader ValidateOutput(
            FrameTimingFrozenCapture capture, ImmutableArray<FrameTimingCaptureCadenceLoss> losses, CancellationToken token)
        {
            var header = this.Header;
            ValidateHeader(header);
            foreach (var loss in capture.Summary.NonCadenceLosses)
                ValidateLoss(this.Map(loss), header);
            foreach (var loss in losses)
                ValidateLoss(this.Map(loss), header);

            var complete = header.ReadValidated && header.StartTick < header.CutoffTick &&
                           header.NonCadenceLossCount == 0 && header.CadenceLossCount == 0;
            if (complete != header.CoverageComplete)
                throw new InvalidDataException("Inconsistent capture coverage.");

            var unverified = ValidateCollectorRows(
                capture.LeadInEvidence.AsSpan(), capture.Summary.Records.CaptureRows, header.ReadValidated || header.CadenceReadValidated == true,
                losses.Length == 1 ? this.Map(losses[0]) : null, header.CadenceUncertainFromTick, header.CadenceUncertainty,
                header.ArmedTick, header.StartTick, header.CollectorVersion, capture.Details, token, this);

            // Qualification depends only on the order of ticks and generations, snapshot equality and age.
            // Those relations survive translation. Recompute against the original evidence without editing it.
            var qualification = FrameTimingCaptureQualification.Analyze(
                capture.ArmedTick, capture.Summary, capture.LeadInEvidence, capture.LeadInCoverageComplete, false, token);
            var effective = EffectiveQualification(qualification, unverified);
            var stored = capture.Qualification with { Reason = qualification.Reason };
            if (stored != qualification && stored != qualification with { Status = effective.Status })
                throw new InvalidDataException("Inconsistent closed-window qualification.");

            return header with
            {
                Qualification = effective with
                {
                    ObservedCloseTick = this.Tick(effective.ObservedCloseTick),
                    VerifiedSnapshotId = effective.VerifiedSnapshotId is { } id ? this.snapshots.Map(id) : null,
                    PublicationTick = this.Tick(effective.PublicationTick),
                },
            };
        }

        internal FrameTimingRecordLoss Map(in FrameTimingRecordLoss loss) =>
            new(this.Tick(loss.LatestStartTick), this.Tick(loss.EarliestEndTick));

        internal FrameTimingCaptureCadenceLoss Map(in FrameTimingCaptureCadenceLoss loss) =>
            new(loss.Source, this.Tick(loss.StartTick), this.Tick(loss.EndTick));

        internal FrameTimingRouteChange Map(FrameTimingRouteChange change) => new(this.Tick(change.Tick), change.State);

        internal FrameTimingRecord Map(in FrameTimingRecord row) => row with
        {
            OperationId = this.operations.Map(row.OperationId),
            ReplayParentId = this.operations.Map(row.ReplayParentId),
            ThreadId = this.threads.Map(row.ThreadId),
            SnapshotId = row.SnapshotId is { } snapshot ? this.snapshots.Map(snapshot) : null,
            ControlsGeneration = this.controls.Map(row.ControlsGeneration),
            StartTick = this.Tick(row.StartTick),
            EndTick = this.Tick(row.EndTick),
            ControlsClosedTick = this.Tick(row.ControlsClosedTick),
            CadenceBeforeCaptureTick = this.Tick(row.CadenceBeforeCaptureTick),
            SnapshotAgeSampleTick = this.OptionalTick(row.SnapshotAgeSampleTick),
        };

        internal DetailRecord Map(in DetailRecord row) => row with
        {
            Id = this.contributors.Map(row.Id),
            ParentId = this.contributors.Map(row.ParentId),
            RootId = this.contributors.Map(row.RootId),
            Link = row.Link == 0 ? 0 : this.Links(row.Phase).Map(row.Link),
            Target = row.Target == 0 ? 0 : (uint)this.Targets(row.Phase).Map(row.Target),
            SnapshotId = this.snapshots.Map(row.SnapshotId),
            ThreadId = this.threads.Map(row.ThreadId),
            EndThreadId = this.threads.Map(row.EndThreadId),
            Owner = row.Owner <= 0 ? row.Owner : this.plugins.Map((uint)row.Owner),
            StartTick = this.Tick(row.StartTick),
            EndTick = this.OptionalTick(row.EndTick),
        };

        internal FrameTimingGpuRecord Map(in FrameTimingGpuRecord row) => row with
        {
            Id = this.submissions.Map(row.Id),
            Generation = this.devices.Map(row.Generation),
            OperationId = this.contributors.Map(row.OperationId),
            StepId = this.contributors.Map(row.StepId),
            SnapshotId = this.snapshots.Map(row.SnapshotId),
            ThreadId = this.threads.Map(row.ThreadId),
            Owner = row.Owner <= 0 ? row.Owner : this.plugins.Map((uint)row.Owner),
            IssueTick = this.Tick(row.IssueTick),
            EndTick = this.OptionalTick(row.EndTick),
            PollTicks = row.PollTicks.Select(this.Tick).ToImmutableArray(),
            OpenPollTick = this.OptionalTick(row.OpenPollTick),
            ResultTick = this.OptionalTick(row.ResultTick),
            Start = 0,
            End = checked(row.End - row.Start),
        };

        // The assembly version alone cannot identify a fork release. Keep structured build identifiers,
        // excluding free-form Git tags and the local timestamp emitted by debug builds.
        private static FrameTimingCaptureSettings SharedSettings(FrameTimingCaptureSettings settings)
        {
            var revision = settings.Revision is { } hash && GitRevision().IsMatch(hash) ? hash : null;
            return new(settings.TargetRate, settings.EffectivePresentationSource, settings.DrawTrackingEnabled,
                       settings.FrameworkTrackingEnabled, SharedBuildVersion(settings.BuildVersion), revision,
                       SharedScmVersion(settings.ScmVersion, revision)) { Route = settings.Route };
        }

        [GeneratedRegex(@"\A[0-9a-fA-F]{40}(?:-dirty)?\z")]
        private static partial Regex GitRevision();

        [GeneratedRegex(@"\A(?:(?:dalamud-plus/)?v[0-9]{8}(?:-[0-9]{1,10})?|v?[0-9]{1,5}(?:\.[0-9]{1,5}){2,3})(?:-[0-9]{1,10}-g[0-9a-fA-F]{7,40})?(?:-dirty)?\z")]
        private static partial Regex ReleaseDescription();

        private static string? SharedScmVersion(string? value, string? revision)
        {
            if (value is null || ReleaseDescription().IsMatch(value))
                return value;

            // Without a tag, git describe --always emits an abbreviation of this same revision.
            const string dirty = "-dirty";
            var modified = value.EndsWith(dirty, StringComparison.Ordinal);
            if (revision is null || modified != revision.EndsWith(dirty, StringComparison.Ordinal))
                return null;

            var prefix = modified ? value.AsSpan(0, value.Length - dirty.Length) : value.AsSpan();
            return prefix.Length is >= 7 and <= 40 && revision.AsSpan(0, 40).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                       ? value : null;
        }

        private static string SharedBuildVersion(string value) =>
            Version.TryParse(value, out var version) &&
            version.Major <= ushort.MaxValue && version.Minor <= ushort.MaxValue &&
            version.Build <= ushort.MaxValue && version.Revision is >= 0 and <= ushort.MaxValue &&
            version.ToString() == value ? value : "Withheld";

        private static void ValidatePluginName(string name)
        {
            if (name is not { Length: > 0 and <= DetailOwner.MaxLabelLength } || string.IsNullOrWhiteSpace(name) ||
                name.AsSpan().ContainsAny('/', '\\') || name.Any(char.IsControl) ||
                (name.AsSpan().TrimStart() is [var drive, ':', ..] && char.IsAsciiLetter(drive)))
                throw new InvalidDataException("Invalid plugin name for sharing.");
        }

        private void Scan(CaptureHeader header, FrameTimingFrozenCapture capture, bool validating, CancellationToken token)
        {
            this.Observe(header.ArmedTick);
            this.Observe(header.StartTick);
            this.Observe(header.CutoffTick);
            this.Observe(header.Qualification.ObservedCloseTick);
            this.Observe(header.Qualification.PublicationTick);
            this.snapshots.Add(header.Qualification.VerifiedSnapshotId.GetValueOrDefault());
            this.Observe(header.CadenceUncertainFromTick);
            foreach (var bound in header.CadenceUncertainty.AsSpan())
                this.Observe(bound.FromTick);
            this.Observe(header.Routes?.UncertainFromTick);
            if (capture.Summary.Routes is { } routes)
            {
                foreach (var change in routes.Changes)
                    this.Observe(change.Tick);
            }

            foreach (var loss in capture.Summary.NonCadenceLosses)
            {
                this.Observe(loss.LatestStartTick);
                this.Observe(loss.EarliestEndTick);
            }

            foreach (var series in capture.Summary.Cadence)
            {
                foreach (var loss in series.LossRanges)
                {
                    this.Observe(loss.StartTick);
                    this.Observe(loss.EndTick);
                }
            }

            foreach (ref readonly var row in capture.LeadInEvidence.AsSpan())
                this.Observe(row);

            foreach (var block in capture.Summary.Records.Blocks)
            {
                token.ThrowIfCancellationRequested();
                foreach (ref readonly var row in block.Span)
                    this.Observe(row);
            }

            if (capture.Details is { } cpu)
            {
                this.Observe(cpu.RetainedFromTick);
                foreach (ref readonly var row in cpu.Records.AsSpan())
                {
                    token.ThrowIfCancellationRequested();
                    this.contributors.Add(row.Id);
                    this.contributors.Add(row.ParentId);
                    this.contributors.Add(row.RootId);
                    if (row.Link != 0)
                        this.Links(row.Phase).Add(row.Link);
                    if (row.Target != 0)
                        this.Targets(row.Phase).Add(row.Target);
                    this.snapshots.Add(row.SnapshotId);
                    this.threads.Add(row.ThreadId);
                    this.threads.Add(row.EndThreadId);
                    this.ObserveOwner(row.Owner, cpu.Owners.Length);
                    this.Observe(row.StartTick);
                    if (row.EndTick != 0)
                        this.Observe(row.EndTick);
                }
            }

            if (capture.Gpu is { } graphics)
            {
                foreach (ref readonly var row in graphics.Records.AsSpan())
                {
                    token.ThrowIfCancellationRequested();
                    // Check the original pair before rebasing. Equal nonzero timestamps on a
                    // non-completed row would otherwise turn into a seemingly valid zero pair.
                    if (!validating)
                        ValidateGpuProgress(row, header);
                    else if (row.Start != 0)
                        throw new InvalidDataException("The GPU clock was not normalized.");

                    this.submissions.Add(row.Id);
                    this.devices.Add(row.Generation);
                    this.contributors.Add(row.OperationId);
                    this.contributors.Add(row.StepId);
                    this.snapshots.Add(row.SnapshotId);
                    this.threads.Add(row.ThreadId);
                    this.ObserveOwner(row.Owner, header.Details!.OwnerCount);
                    this.Observe(row.IssueTick);
                    if (row.EndTick != 0)
                        this.Observe(row.EndTick);
                    foreach (var tick in row.PollTicks)
                        this.Observe(tick);
                    if (row.OpenPollTick != 0)
                        this.Observe(row.OpenPollTick);
                    if (row.ResultTick != 0)
                        this.Observe(row.ResultTick);
                }
            }
        }

        private CaptureHeader MapHeader(CaptureHeader header)
        {
            var options = header.Options;
            var mapped = header with
            {
                SanitizationVersion = 1,
                Options = options with
                {
                    Settings = SharedSettings(options.Settings),
                    Notes = new(string.Empty, string.Empty, options.Notes.ConfirmClosedControls),
                },
                SessionId = 1,
                ArmedTick = this.Tick(header.ArmedTick),
                StartTick = this.Tick(header.StartTick),
                CutoffTick = this.Tick(header.CutoffTick),
                CadenceUncertainFromTick = this.Tick(header.CadenceUncertainFromTick),
                CadenceUncertainty = header.CadenceUncertainty?.Select(bound => new FrameTimingCadenceBound(bound.Source, this.Tick(bound.FromTick))).ToArray(),
                Routes = header.Routes is { } routes ? routes with { UncertainFromTick = this.Tick(routes.UncertainFromTick) } : null,
                Details = header.Details is { } details
                              ? details with { OwnerCount = this.plugins.Count, RetainedFromTick = this.Tick(details.RetainedFromTick) }
                              : null,
            };

            // An early stop can hide saturation in either nominal boundary. Both must still translate
            // exactly, even when neither appears directly as the stored start or cutoff.
            var lead = FrameTimingCaptureTicks.FromDuration(options.LeadIn, header.ClockFrequency);
            var start = FrameTimingCaptureTicks.Add(header.ArmedTick, lead);
            var mappedStart = FrameTimingCaptureTicks.Add(mapped.ArmedTick, lead);
            if (this.Tick(start) != mappedStart)
                throw new InvalidDataException("Sanitization would change the nominal capture start.");

            if (options.Duration is { } duration)
            {
                var length = FrameTimingCaptureTicks.FromDuration(duration, header.ClockFrequency);
                if (this.Tick(FrameTimingCaptureTicks.Add(start, length)) != FrameTimingCaptureTicks.Add(mappedStart, length))
                    throw new InvalidDataException("Sanitization would change the capture deadline.");
            }

            return mapped;
        }

        private OrderedIds Links(DetailPhase phase) => phase switch
        {
            DetailPhase.FrameworkUpdate or DetailPhase.KernelPresent or DetailPhase.OverlayCallback or DetailPhase.MainReplay => this.operations,
            DetailPhase.ExecuteBefore or DetailPhase.ExecuteAfter or DetailPhase.RetireAction or
            DetailPhase.RetirePromotion or DetailPhase.ReadbackTexture => this.contributors,
            _ => throw new InvalidDataException("Unexpected contributor link."),
        };

        private FirstUseIds Targets(DetailPhase phase) => phase switch
        {
            DetailPhase.UploadGeometry or DetailPhase.Blur or DetailPhase.CustomCallback or DetailPhase.SecondaryViewport or
            DetailPhase.ViewportCopy or DetailPhase.ViewportReadback => this.viewports,
            >= DetailPhase.BackendRenderWait and <= DetailPhase.DeviceProtection => this.guards,
            _ => throw new InvalidDataException("Unexpected contributor target."),
        };

        private void ObserveOwner(int owner, int count)
        {
            if (owner < -3 || owner > count)
                throw new InvalidDataException("Invalid contributor owner.");
            if (owner > 0)
                this.plugins.Add((uint)owner);
        }

        private void Observe(in FrameTimingRecord row)
        {
            this.operations.Add(row.OperationId);
            this.operations.Add(row.ReplayParentId);
            this.threads.Add(row.ThreadId);
            this.snapshots.Add(row.SnapshotId.GetValueOrDefault());
            this.controls.Add(row.ControlsGeneration);
            this.Observe(row.StartTick);
            this.Observe(row.EndTick);
            this.Observe(row.ControlsClosedTick);
            this.Observe(row.CadenceBeforeCaptureTick);
            if (row.SnapshotAgeSampleTick != 0)
                this.Observe(row.SnapshotAgeSampleTick);
            if (row.SnapshotAgeTicks is { } age)
            {
                if (age < 0 || age > row.EffectiveSnapshotAgeSampleTick ||
                    (row.SnapshotId is > 0 && age == row.EffectiveSnapshotAgeSampleTick))
                    throw new InvalidDataException("Invalid snapshot age.");
                this.Observe(checked(row.EffectiveSnapshotAgeSampleTick - age));
            }
        }

        private void Observe(long? tick)
        {
            if (tick.HasValue)
                this.Observe(tick.Value);
        }

        private void Observe(long tick)
        {
            if (tick < 0)
                throw new InvalidDataException("Invalid CPU clock sample.");
            this.earliest = Math.Min(this.earliest, tick);
        }

        private long Tick(long tick)
        {
            // All samples are nonnegative. Only a range spanning the entire clock cannot start at 1.
            if (tick == long.MaxValue && this.earliest == 0)
                throw new InvalidDataException("The normalized capture exceeds the CPU clock range.");

            return checked(tick - this.earliest + 1);
        }

        private long? Tick(long? tick) => tick.HasValue ? this.Tick(tick.Value) : null;

        private long OptionalTick(long tick) => tick == 0 ? 0 : this.Tick(tick);

        // A reader only needs a bit per possible reference. Never size a table from an ID in the file.
        // A writer sorts the observed values once and keeps their ranks, including missing references.
        private sealed class OrderedIds(bool validating, int maximumReferences)
        {
            private readonly BitArray? seen = validating ? new(maximumReferences) : null;
            private readonly List<long> ids = [];
            private int distinct;
            private int highest;

            internal int Count => this.distinct;

            internal void Add(long id)
            {
                if (id == 0)
                    return;
                if (id < 0)
                    throw new InvalidDataException("Invalid capture identity.");

                if (this.seen is null)
                {
                    if (this.ids.Count == 0 || this.ids[^1] != id)
                        this.ids.Add(id);
                    return;
                }

                if (id > this.seen.Length)
                    throw new InvalidDataException("Sanitized identity exceeds its domain.");
                var index = (int)id - 1;
                if (!this.seen[index])
                {
                    this.seen[index] = true;
                    this.distinct++;
                    this.highest = Math.Max(this.highest, (int)id);
                }
            }

            internal void Finish()
            {
                if (this.seen is not null)
                {
                    if (this.highest != this.distinct)
                        throw new InvalidDataException("Sanitized identities must be consecutive.");
                    return;
                }

                this.ids.Sort();
                for (var i = 0; i < this.ids.Count; i++)
                {
                    if (i == 0 || this.ids[i] != this.ids[i - 1])
                        this.ids[this.distinct++] = this.ids[i];
                }

                this.ids.RemoveRange(this.distinct, this.ids.Count - this.distinct);
            }

            internal int Map(long id)
            {
                if (id == 0)
                    return 0;

                // Dense operation sequences are common in full captures.
                if (this.ids[^1] - this.ids[0] == this.ids.Count - 1)
                    return (int)(id - this.ids[0]) + 1;

                return this.ids.BinarySearch(id) + 1;
            }
        }

        private sealed class FirstUseIds(bool validating)
        {
            private readonly Dictionary<uint, int>? ids = validating ? null : [];

            internal int Count { get; private set; }

            internal IEnumerable<KeyValuePair<uint, int>> Assignments => this.ids!;

            internal void Add(uint id)
            {
                if (this.ids is not null)
                {
                    if (this.ids.TryAdd(id, this.Count + 1))
                        this.Count++;
                }
                else if (id == this.Count + 1)
                {
                    this.Count++;
                }
                else if (id > this.Count)
                {
                    throw new InvalidDataException("Invalid sanitized first-use order.");
                }
            }

            internal int Map(uint id) => this.ids![id];
        }
    }
}
