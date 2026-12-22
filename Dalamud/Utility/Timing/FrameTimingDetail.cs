using System;
using System.Runtime.CompilerServices;

namespace Dalamud.Utility.Timing;

/// <summary>Locates an invocation without keeping the backing array alive during the observed work.</summary>
internal readonly record struct DetailCursor(
    DetailBuffer? Buffer, long Id, int Index, long StepId = 0, long OperationId = 0, int PluginSlot = 0);

/// <summary>Tracks local nesting without inserting new parents into the persisted detail graph.</summary>
internal readonly ref struct CallbackStage
{
    [ThreadStatic]
    private static (DetailBuffer? Buffer, SlowCallbackRecord Row) current;

    private readonly (DetailBuffer? Buffer, SlowCallbackRecord Row) previous;
    private readonly long id;

    /// <summary>Initializes a new instance of the <see cref="CallbackStage"/> struct.</summary>
    /// <param name="buffer">The capture that admitted the stage.</param>
    /// <param name="row">The stage to make current on this thread.</param>
    internal CallbackStage(DetailBuffer buffer, scoped in SlowCallbackRecord row)
    {
        this.id = row.Id;
        this.previous = current;
        current = (buffer, row);
    }

    /// <summary>Records exceptional unwind unless the stage already ended.</summary>
    public void Dispose() => this.End(DetailResult.Failed);

    /// <summary>Links a callback to its nearest active parent in the same capture.</summary>
    /// <param name="buffer">The capture that owns the callback.</param>
    /// <param name="row">The callback whose ancestry and attribution may change.</param>
    /// <param name="windowOwnerId">The enclosing plugin invocation ID, zero if unknown, or null outside window stages.</param>
    /// <remarks>Local stages and ordinary contributors share increasing invocation IDs. Either can be the most recent parent.</remarks>
    internal static void Link(DetailBuffer buffer, ref SlowCallbackRecord row, long? windowOwnerId = null)
    {
        if (current.Buffer != buffer)
            return;

        ref readonly var stage = ref current.Row;
        if (stage.Id > row.ParentId)
            row = row with { ParentId = stage.Id };
        if (stage.RootId < row.RootId)
            row = row with { RootId = stage.RootId, OperationId = stage.OperationId };
        if (stage.Id > windowOwnerId)
            row = row with { Owner = stage.Owner, Ordinal = stage.Ordinal };
    }

    /// <summary>Restores the previous stage and records the return if this stage is still current.</summary>
    /// <param name="result">The stage's outcome.</param>
    internal void End(DetailResult result = DetailResult.Completed)
    {
        if (this.id == 0 || current.Row.Id != this.id)
            return;

        var (buffer, row) = current;
        current = this.previous;
        buffer!.EndStage(row, result);
    }
}

/// <summary>A synchronous contributor. Disposal without an explicit result records exceptional unwind.</summary>
internal struct DetailScope(DetailCursor cursor, DetailCursor previous) : IDisposable
{
    /// <summary>Gets the unique invocation ID, or zero for an inactive scope.</summary>
    internal readonly long Id => cursor.Id;

    /// <summary>Gets the issuing invocation for an optional GPU measurement.</summary>
    internal readonly DetailCursor Cursor => cursor;

    /// <summary>Gets the capture ID to retain alongside a queued submission.</summary>
    internal readonly long CaptureId => cursor.Buffer?.CaptureId ?? 0;

    /// <inheritdoc/>
    public void Dispose() => this.End(DetailResult.Failed);

    /// <summary>Restores synchronous ancestry and records the observed return.</summary>
    /// <param name="result">The operation's outcome.</param>
    /// <param name="value">The phase-specific result value.</param>
    /// <param name="count">The number of items observed by this operation.</param>
    internal void End(DetailResult result = DetailResult.Completed, int value = 0, int count = 0)
    {
        if (cursor.Buffer is null)
            return;

        using var writer = this.BeginReturn();
        writer.Commit(result, value, count);
        this = default;
    }

    /// <summary>Restores synchronous ancestry before sampling the return.</summary>
    /// <returns>A short-lived reservation to publish the completion.</returns>
    internal readonly DetailBuffer.ReturnWriter BeginReturn()
    {
        if (cursor.Buffer is null)
            return default;

        FrameTimingDetail.Restore(cursor, previous);
        return new(cursor);
    }

    /// <summary>Records successful publication of a snapshot from this session.</summary>
    /// <param name="snapshot">The snapshot published by the current Step.</param>
    internal readonly void Publish(FrameTimingSnapshot snapshot)
    {
        if (cursor.Buffer is { } buffer && snapshot.SessionId == buffer.SessionId)
            buffer.Publish(cursor, snapshot.Id);
    }
}

/// <summary>Shares synchronous ancestry only on the invoking thread. Cross-thread work needs an explicit link.</summary>
internal static class FrameTimingDetail
{
    [ThreadStatic]
    private static DetailCursor current;

    private static DetailBuffer? Active => current.Buffer ?? FrameTimingRecorder.Instance.Details;

    /// <summary>Checks selection before collecting probe arguments.</summary>
    /// <param name="group">The requested probe group.</param>
    /// <returns>Whether the active capture accepts this group.</returns>
    internal static bool Enabled(DetailGroup group) => Active?.Enabled(group) == true;

    /// <summary>Starts a contributor under the current thread's active invocation.</summary>
    /// <param name="phase">The operation about to start.</param>
    /// <param name="group">The probe group that enables this operation.</param>
    /// <param name="pass">The active renderer path, if any.</param>
    /// <param name="ordinal">The operation's position or lock depth, or -1 if unknown.</param>
    /// <param name="layer">The callback layer index, or -1 if absent.</param>
    /// <param name="target">The viewport or guard identity, when known.</param>
    /// <param name="link">The originating submission's invocation ID.</param>
    /// <param name="linkCapture">The capture that recorded the submission. Links across captures are ignored.</param>
    /// <returns>The admitted scope, or an inactive scope if no entry was recorded.</returns>
    internal static DetailScope Begin(
        DetailPhase phase, DetailGroup group, DetailPass pass = default, int ordinal = -1, int layer = -1,
        uint target = 0, long link = 0, long linkCapture = 0)
    {
        var buffer = Active;
        if (buffer is null || !buffer.Enabled(group))
            return default;

        return buffer.Begin(phase, pass, ordinal, layer, target, link: linkCapture == buffer.CaptureId ? link : 0);
    }

    /// <summary>Starts a hold that can outlive the acquiring scope without changing the current parent.</summary>
    /// <param name="phase">The hold to observe.</param>
    /// <param name="group">The probe group that enables this hold.</param>
    /// <param name="ordinal">The observed recursion depth, or -1 if unknown.</param>
    /// <returns>The admitted hold, or an inactive scope if no entry was recorded.</returns>
    internal static DetailScope BeginDetached(DetailPhase phase, DetailGroup group, int ordinal = -1)
    {
        var buffer = Active;
        return buffer?.Enabled(group) == true ? buffer.Begin(phase, ordinal: ordinal, detached: true) : default;
    }

    /// <summary>Records dispatch and resolves the plugin load in the same capture.</summary>
    /// <param name="phase">The dispatch or individual handler being observed.</param>
    /// <param name="owner">The plugin load identity or attribution status.</param>
    /// <param name="ordinal">The handler's position in the invocation list, or -1 if absent.</param>
    /// <returns>The admitted scope, or an inactive scope if no entry was recorded.</returns>
    internal static DetailScope BeginPlugin(DetailPhase phase, DetailOwner owner, int ordinal = -1)
    {
        var buffer = Active;
        return buffer?.Enabled(DetailGroup.Plugins) == true ? buffer.Begin(phase, ordinal: ordinal, plugin: owner) : default;
    }

    /// <summary>Starts a local opening or managed tick stage only for plugin timing captures.</summary>
    /// <param name="phase">The callback stage about to start.</param>
    /// <param name="owner">The plugin load identity, when known.</param>
    /// <param name="ordinal">The handler's position in the invocation list, or -1 if absent.</param>
    /// <returns>The admitted stage, or an inactive stage if no entry was recorded.</returns>
    internal static CallbackStage BeginStage(CallbackPhase phase, DetailOwner owner = default, int ordinal = -1)
    {
        var buffer = Active;
        return buffer?.Enabled(DetailGroup.Plugins) == true ? buffer.BeginStage(phase, owner, ordinal) : default;
    }

    /// <summary>Links a main replay to its renderer entry and the snapshot under read exclusion.</summary>
    /// <param name="entry">The independently recorded renderer entry.</param>
    /// <param name="snapshot">The snapshot passed to the renderer.</param>
    /// <returns>The replay scope, or an inactive scope if no entry was recorded.</returns>
    internal static DetailScope BeginReplay(FrameTimingActiveCapture.Replay entry, FrameTimingSnapshot snapshot)
    {
        var buffer = entry.Capture is { } capture ? capture.Details : Active;
        return buffer?.Begin(DetailPhase.MainReplay, link: entry.OperationId, source: entry.Source, snapshot: snapshot, role: entry.Role) ?? default;
    }

    /// <summary>Starts contributor tracking at a selected Summary boundary.</summary>
    /// <param name="session">The recording session that admitted the Summary probe.</param>
    /// <param name="span">The measured phase.</param>
    /// <param name="source">The enclosing callback source.</param>
    /// <param name="operation">The Summary operation ID used to link callback roots.</param>
    /// <param name="role">The callback's role at admission.</param>
    /// <returns>The contributor scope, or an inactive scope for an unobserved boundary.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static DetailScope BeginSpan(
        FrameTimingSession session, FrameTimingSpan span, FrameTimingSource source, long operation, FrameTimingRole role = default)
        => session.Capture?.Details is { } buffer ? BeginSelected(buffer, span, source, operation, role) : default;

    /// <summary>Looks up synchronous ancestry within one capture.</summary>
    /// <param name="buffer">The capture receiving a new entry.</param>
    /// <returns>The current thread's parent in that buffer, or a default cursor.</returns>
    internal static DetailCursor Parent(DetailBuffer buffer) => current.Buffer == buffer ? current : default;

    /// <summary>Creates a scope and makes it the parent of nested work unless detached.</summary>
    /// <param name="cursor">The published entry.</param>
    /// <param name="detached">Whether to preserve the existing parent.</param>
    /// <returns>The scope that owns completion of the entry.</returns>
    internal static DetailScope Push(DetailCursor cursor, bool detached)
    {
        var previous = current;
        if (!detached)
            current = cursor;

        return new(cursor, previous);
    }

    /// <summary>Restores the previous parent only if the ending scope is still current.</summary>
    /// <param name="cursor">The invocation being completed.</param>
    /// <param name="previous">The parent saved on entry.</param>
    internal static void Restore(DetailCursor cursor, DetailCursor previous)
    {
        if (current == cursor)
            current = previous;
    }

    private static DetailScope BeginSelected(
        DetailBuffer buffer, FrameTimingSpan span, FrameTimingSource source, long operation, FrameTimingRole role)
    {
        // Admission and lock attempts have separate wait and ownership probes. Renderer entry is
        // sampled inside the renderer, where the snapshot and independent replay ID are both known.
        var phase = span switch
        {
            FrameTimingSpan.FrameworkUpdate => DetailPhase.FrameworkUpdate,
            FrameTimingSpan.FrameworkManagedTick => DetailPhase.FrameworkManagedTick,
            FrameTimingSpan.FrameworkNativeUpdate => DetailPhase.FrameworkNativeUpdate,
            FrameTimingSpan.KernelPresent => DetailPhase.KernelPresent,
            FrameTimingSpan.KernelNativePresent => DetailPhase.KernelNativePresent,
            FrameTimingSpan.OverlayCallback => DetailPhase.OverlayCallback,
            FrameTimingSpan.Step => DetailPhase.Step,
            FrameTimingSpan.UiBuild => DetailPhase.UiBuild,
            FrameTimingSpan.UiFinalize => DetailPhase.UiFinalize,
            FrameTimingSpan.Platform => DetailPhase.Platform,
            FrameTimingSpan.SnapshotCopy => DetailPhase.SnapshotCopy,
            FrameTimingSpan.SecondaryWork => DetailPhase.SecondaryWork,
            FrameTimingSpan.SecondaryDraw => DetailPhase.SecondaryDraw,
            FrameTimingSpan.SecondaryPresent => DetailPhase.SecondaryPresent,
            FrameTimingSpan.Retirement => DetailPhase.Retirement,
            FrameTimingSpan.MainRender => DetailPhase.MainRender,
            _ => DetailPhase.None,
        };
        var link = phase is DetailPhase.FrameworkUpdate or DetailPhase.KernelPresent or DetailPhase.OverlayCallback ? operation : 0;
        return phase != DetailPhase.None ? buffer.Begin(phase, source: source, link: link, role: role, operation: operation) : default;
    }
}
