using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.RegularExpressions;

using Serilog.Events;

namespace Dalamud.Interface.Internal.Windows;

/// <summary>Console intake and immutable data shared by the window and its worker.</summary>
internal static class ConsoleLog
{
    /// <summary>Creates a case-insensitive console expression with a match timeout.</summary>
    /// <param name="pattern">The expression entered in the console.</param>
    /// <returns>The expression, or null for an empty pattern.</returns>
    internal static Regex? Compile(string pattern) => string.IsNullOrEmpty(pattern)
        ? null
        : new(pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));

    /// <summary>The event data needed to split and filter one message on the worker.</summary>
    internal readonly record struct Input(
        long Sequence, string Text, DateTimeOffset Timestamp, LogEventLevel Level, bool HasException, string? Source)
    {
        /// <summary>Gets the combined message and source length charged to the batch.</summary>
        public long Characters => (long)this.Text.Length + (this.Source?.Length ?? 0);

        /// <summary>Gets a value indicating whether the entire event belongs in the log file only.</summary>
        public bool IsIgnored => this.Text.StartsWith("TROUBLESHOOTING:") || this.Text.StartsWith("LASTEXCEPTION:");

        /// <summary>Copies the fields used by the console without retaining the log event.</summary>
        /// <param name="sequence">The event's position in queue order.</param>
        /// <param name="text">The rendered message.</param>
        /// <param name="logEvent">The event containing the source and severity.</param>
        /// <returns>The event snapshot.</returns>
        public static Input Capture(long sequence, string text, LogEvent logEvent)
        {
            string? source = null;
            if (logEvent.Properties.ContainsKey("Dalamud.ModuleName"))
                source = "DalamudInternal";
            else if (logEvent.Properties.TryGetValue("Dalamud.PluginName", out var plugin) &&
                     plugin is ScalarValue { Value: string name })
                source = name;

            return new(sequence, text, logEvent.Timestamp, logEvent.Level, logEvent.Exception != null, source);
        }

        /// <summary>Reads one row. A trailing line break leaves an empty row at the end of the text.</summary>
        /// <param name="offset">The next character offset, starting at zero and set to -1 after the final row.</param>
        /// <returns>The row identified by this event and its starting offset.</returns>
        public Line ReadLine(ref int offset)
        {
            var start = offset;
            var remaining = this.Text.AsSpan(start);
            var length = remaining.IndexOfAny('\r', '\n');
            if (length < 0)
            {
                length = remaining.Length;
                offset = -1;
            }
            else
            {
                offset = start + length + (remaining[length..].StartsWith("\r\n") ? 2 : 1);
            }

            return new(this.Sequence, start, this.Text.Substring(start, length), this.Timestamp, this.Level, this.HasException, this.Source);
        }
    }

    /// <summary>One row of a log event, with its original character offset.</summary>
    internal readonly record struct Line(
        long Sequence, int Offset, string Text, DateTimeOffset Timestamp, LogEventLevel Level, bool HasException, string? Source)
    {
        /// <summary>Gets the row's stable position in event order.</summary>
        public (long Sequence, int Offset) Id => (this.Sequence, this.Offset);

        /// <summary>Gets a value indicating whether the row continues a previous line of the same event.</summary>
        public bool IsMultiline => this.Offset != 0;
    }

    /// <summary>A minimum level and optional text expression for one log source.</summary>
    internal readonly record struct Rule(string Source, LogEventLevel Level, Regex? Pattern);

    /// <summary>Many producers, one framework reader. Only the reader touches the deferred head.</summary>
    internal sealed class InputQueue
    {
        private readonly ConcurrentQueue<(string Line, LogEvent LogEvent)> entries = new();
        private Input? head;
        private long sequence;

        /// <summary>Gets the pending event count, including any deferred event.</summary>
        internal int Count => this.entries.Count + (this.head.HasValue ? 1 : 0);

        /// <summary>Queues a message for the framework reader.</summary>
        /// <param name="item">The rendered text and its log event.</param>
        internal void Enqueue((string Line, LogEvent LogEvent) item) => this.entries.Enqueue(item);

        /// <summary>Discards all pending events without resetting the sequence.</summary>
        internal void Clear()
        {
            this.head = null;
            this.entries.Clear();
        }

        /// <summary>Takes the next event or defers it until the next batch.</summary>
        /// <param name="remaining">The remaining character budget.</param>
        /// <param name="first">Whether the batch is empty and can accept an oversized event.</param>
        /// <param name="input">The event to process on success.</param>
        /// <returns>Whether an event was taken for this batch.</returns>
        internal bool TryTake(long remaining, bool first, out Input input)
        {
            // ConcurrentQueue.TryPeek preserves the entire segment, including consumed LogEvents.
            // Keep just the copied head if the next event needs a fresh batch.
            if (this.head is { } deferred)
            {
                input = deferred;
            }
            else if (this.entries.TryDequeue(out var item))
            {
                input = Input.Capture(++this.sequence, item.Line, item.LogEvent);
            }
            else
            {
                input = default;
                return false;
            }

            if (!first && input.Characters > remaining)
            {
                this.head = input;
                return false;
            }

            this.head = null;
            return true;
        }
    }

    /// <summary>One revision of the console's global and source filters.</summary>
    internal sealed record Filter(
        long Revision,
        LogEventLevel MinimumLevel,
        bool ShowUncaughtExceptions,
        Regex? Pattern,
        bool Invalid,
        ImmutableArray<Rule> Rules)
    {
        /// <summary>Checks whether a timed-out expression is still in use.</summary>
        /// <param name="pattern">The expression text.</param>
        /// <returns>Whether the global filter or a source rule uses the expression.</returns>
        public bool UsesPattern(string pattern)
        {
            if (this.Pattern?.ToString() == pattern)
                return true;

            if (!this.Rules.IsDefaultOrEmpty)
            {
                foreach (var rule in this.Rules)
                {
                    if (rule.Pattern?.ToString() == pattern)
                        return true;
                }
            }

            return false;
        }

        /// <summary>Applies the global and source filters to one row.</summary>
        /// <param name="line">The row to check.</param>
        /// <returns>Whether the row belongs in the filtered view.</returns>
        public bool Matches(in Line line)
        {
            if (this.Invalid || line.Level < this.MinimumLevel)
                return false;

            if (this.ShowUncaughtExceptions && line.HasException && line.Source is null)
                return true;

            if (this.Pattern is { } pattern &&
                (line.Source is null || !pattern.IsMatch(line.Source)) &&
                !pattern.IsMatch(line.Text))
                return false;

            if (this.Rules.IsDefaultOrEmpty)
                return true;

            foreach (var rule in this.Rules)
            {
                if (line.Level >= rule.Level &&
                    string.Equals(rule.Source, line.Source, StringComparison.InvariantCultureIgnoreCase) &&
                    rule.Pattern?.IsMatch(line.Text) is not false)
                    return true;
            }

            return false;
        }
    }
}
