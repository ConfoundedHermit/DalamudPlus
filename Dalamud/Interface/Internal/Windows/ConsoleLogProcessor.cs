using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using static Dalamud.Interface.Internal.Windows.ConsoleLog;

using LogEntry = Dalamud.Interface.Internal.Windows.ConsoleWindow.LogEntry;

namespace Dalamud.Interface.Internal.Windows;

/// <summary>Owns console history on the framework thread. Only one batch can be outstanding.</summary>
internal sealed class ConsoleLogProcessor : IDisposable
{
    internal const int MaxEvents = 128;
    internal const int MaxCharacters = (256 * 1024) / sizeof(char);
    internal const int MaxRows = 256;
    internal const int HistoryChunk = 1024;

    private readonly InputQueue input;
    private readonly Func<Action, Task> run;
    private Filter filter;
    private long generation;
    private long historyVersion;
    private List<Input> events = [];
    private Cursor cursor;
    private Prepared? prepared;
    private Rebuild? rebuild;
    private Task<Result?>? pending;
    private CancellationTokenSource? cancellation;
    private bool disposed;

    internal ConsoleLogProcessor(int limit, InputQueue input, Filter filter, Func<Action, Task>? run = null)
    {
        this.input = input;
        this.filter = filter;
        this.run = run ?? Task.Run;
        this.Raw = new(limit);
        this.Filtered = new(limit);
    }

    internal ConsoleLogHistory Raw { get; private set; }

    internal ConsoleLogHistory Filtered { get; private set; }

    internal int NewRolledLines { get; private set; }

    internal string? TimedOutPattern { get; private set; }

    internal Task? Pending => this.pending;

    public void Dispose()
    {
        this.disposed = true;
        this.Reset();
        this.pending = null;
    }

    internal void Clear()
    {
        this.Reset();
        this.input.Clear();
    }

    internal void Resize(int limit)
    {
        if (this.Raw.Size == limit)
            return;

        this.Raw = this.Raw.Resize(limit);
        this.Filtered = this.Filtered.Resize(limit);
        if (this.rebuild is { } scan)
        {
            this.CancelMatching();
            this.StartRebuild(scan.Filter, scan.Through);
        }
    }

    internal void SetFilter(Filter filter, bool refilter = true)
    {
        this.CancelMatching();
        this.filter = filter;
        if (refilter || (this.TimedOutPattern is { } pattern && !filter.UsesPattern(pattern)))
            this.TimedOutPattern = null;

        if (refilter)
            this.StartRebuild(filter, this.Raw.Count == 0 ? default : this.Raw[^1].Data.Id);
    }

    internal void Update()
    {
        this.NewRolledLines = 0;
        if (this.disposed || this.pending is { IsCompleted: false })
            return;

        Line[]? reusable = null;
        if (this.pending is { } completed)
        {
            this.pending = null;
            if (completed.GetAwaiter().GetResult() is { } result && result.Generation == this.generation)
            {
                reusable = result.History;

                // Keep split text until Apply commits its cursor, even if the decision is obsolete.
                if (this.events.Count != 0)
                    this.prepared = result.Incoming;

                if (result.Revision == this.filter.Revision && result.HistoryVersion == this.historyVersion)
                {
                    if (result.TimedOutPattern is { } pattern)
                    {
                        // Keep the last complete view and continue raw delivery without retrying the bad expression.
                        this.rebuild = null;
                        if (this.filter.UsesPattern(pattern))
                            this.TimedOutPattern = pattern;
                    }
                    else
                    {
                        this.Apply(result);
                    }
                }
            }
        }
        else if (this.rebuild is { } scan)
        {
            this.MergeArrivals(scan, HistoryChunk);
        }

        if (this.events.Count == 0)
            this.TakeEvents();

        var history = this.CaptureHistory(reusable);
        if (this.events.Count != 0 || history.Length != 0)
        {
            this.cancellation ??= new();
            this.pending = RunAsync(
                this.run, this.generation, this.historyVersion, this.filter, this.rebuild?.Filter,
                history, this.events, this.cursor, this.prepared, this.TimedOutPattern != null, this.cancellation.Token);
        }
    }

    // The worker never captures the window, its lists or its clipper. Observe failures here even
    // if the window is disposed and the owner never polls this task again.
    private static async Task<Result?> RunAsync(
        Func<Action, Task> run, long generation, long historyVersion, Filter filter, Filter? historyFilter,
        Line[] history, List<Input> events, Cursor cursor, Prepared? prepared, bool filterTimedOut, CancellationToken token)
    {
        Result? result = null;
        try
        {
            await run(() =>
            {
                if (token.IsCancellationRequested)
                    return;

                var incoming = prepared ?? Split(events, cursor);
                var matches = new bool[history.Length + incoming.Rows.Count];
                string? timedOutPattern = null;
                try
                {
                    for (var i = 0; i < history.Length && !token.IsCancellationRequested; i++)
                        matches[i] = historyFilter!.Matches(history[i]);

                    if (!filterTimedOut)
                    {
                        for (var i = 0; i < incoming.Rows.Count && !token.IsCancellationRequested; i++)
                            matches[history.Length + i] = filter.Matches(incoming.Rows[i]);
                    }
                }
                catch (RegexMatchTimeoutException ex)
                {
                    timedOutPattern = ex.Pattern;
                }

                result = new(generation, historyVersion, filter.Revision, history, incoming, matches, timedOutPattern);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The owner retains the uncommitted cursor for retry. Don't feed a failure back into the log queue.
            Debug.WriteLine(ex);
            return null;
        }

        return result;
    }

    private static Prepared Split(List<Input> events, Cursor cursor)
    {
        var rows = new List<Line>(events.Count);
        var index = cursor.Event;
        var offset = cursor.Offset;
        var remaining = MaxCharacters;
        while (index < events.Count && rows.Count < MaxRows && remaining > 0)
        {
            var input = events[index];
            if (offset == 0 && input.IsIgnored)
            {
                index++;
                continue;
            }

            // Only an isolated oversized event can exceed the byte budget. Let a single long
            // line through on its own, without allocating its substring twice.
            if (rows.Count != 0 && input.Text.Length - offset > remaining &&
                input.Text.AsSpan(offset, remaining).IndexOfAny('\r', '\n') < 0)
                break;

            var row = input.ReadLine(ref offset);
            remaining -= row.Text.Length;
            rows.Add(row);
            if (offset == -1)
            {
                index++;
                offset = 0;
            }
        }

        return new(rows, new(index, offset));
    }

    private void TakeEvents()
    {
        long remaining = MaxCharacters;
        while (this.events.Count < MaxEvents && remaining > 0 &&
               this.input.TryTake(remaining, this.events.Count == 0, out var input))
        {
            this.events.Add(input);
            remaining -= input.Characters;
        }
    }

    private void CancelMatching()
    {
        this.cancellation?.Cancel();
        this.cancellation?.Dispose();
        this.cancellation = null;
    }

    private void Reset()
    {
        this.generation++;
        this.CancelMatching();
        this.events = [];
        this.cursor = default;
        this.prepared = null;
        this.rebuild = null;
        this.TimedOutPattern = null;
        this.Raw.Clear();
        this.Filtered.Clear();
        this.NewRolledLines = 0;
    }

    private void StartRebuild(Filter filter, (long Sequence, int Offset) through)
    {
        this.historyVersion++;
        this.rebuild = this.Raw.Count == 0 ? null : new(filter, through, this.Raw.Size);
    }

    private Line[] CaptureHistory(Line[]? reusable)
    {
        if (this.rebuild is not { } scan)
            return [];

        var count = 0;
        while (count < HistoryChunk && scan.Next + count < this.Raw.Count &&
               this.Raw[scan.Next + count].Data.Id.CompareTo(scan.Through) <= 0)
            count++;

        // Only a completed job can return its buffer. Never retain it after the last chunk.
        if (count == 0)
            return [];

        var history = reusable?.Length == count ? reusable : new Line[count];
        for (var i = 0; i < count; i++)
            history[i] = this.Raw[scan.Next + i].Data;

        return history;
    }

    private void Apply(Result result)
    {
        // Resolve the chunk before any raw slot can be overwritten. The scan consumes more
        // rows than intake can append, so even a full ring cannot evict an unvisited row.
        if (this.rebuild is { } scan)
        {
            for (var i = 0; i < result.History.Length; i++)
            {
                var entry = this.Raw[scan.Next++];
                Debug.Assert(entry.Data.Id == result.History[i].Id);
                if (result.Matches[i])
                    scan.Matches.Add(entry);
            }

            this.MergeArrivals(scan, HistoryChunk - result.History.Length);
        }

        for (var i = 0; i < result.Incoming.Rows.Count; i++)
        {
            var entry = new LogEntry(result.Incoming.Rows[i], result.Matches[result.History.Length + i]);
            if (this.rebuild is { } active && this.Raw.Count == this.Raw.Size)
                active.Next--;
            this.Raw.Add(entry);
            if (this.rebuild == null && entry.Matched)
            {
                if (this.Filtered.Count == this.Filtered.Size)
                    this.NewRolledLines++;
                this.Filtered.Add(entry);
            }
        }

        this.prepared = null;
        this.cursor = result.Incoming.Next;
        if (this.cursor.Event == this.events.Count)
        {
            this.events.Clear();
            this.cursor = default;
        }
    }

    private void MergeArrivals(Rebuild scan, int budget)
    {
        // Newer rows already have decisions. Use the raw ring as the bounded queue for them.
        while (budget-- > 0 && scan.Next < this.Raw.Count)
        {
            var entry = this.Raw[scan.Next];
            if (entry.Data.Id.CompareTo(scan.Through) <= 0)
                return;

            scan.Next++;
            if (entry.Matched)
            {
                if (scan.Matches.Count == scan.Matches.Size)
                    scan.Rolled++;
                scan.Matches.Add(entry);
            }
        }

        if (scan.Next == this.Raw.Count)
        {
            this.Filtered = scan.Matches;
            this.NewRolledLines = scan.Rolled;
            this.rebuild = null;
        }
    }

    private sealed class Rebuild(Filter filter, (long Sequence, int Offset) through, int limit)
    {
        public readonly Filter Filter = filter;
        public readonly (long Sequence, int Offset) Through = through;
        public readonly ConsoleLogHistory Matches = new(limit);
        public int Next;
        public int Rolled;
    }

    private readonly record struct Cursor(int Event, int Offset);

    private sealed record Prepared(List<Line> Rows, Cursor Next);

    private sealed record Result(
        long Generation, long HistoryVersion, long Revision, Line[] History, Prepared Incoming, bool[] Matches,
        string? TimedOutPattern);
}
