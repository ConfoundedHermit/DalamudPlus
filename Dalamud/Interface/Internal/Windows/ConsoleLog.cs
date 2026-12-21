using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.RegularExpressions;

using Serilog.Events;

namespace Dalamud.Interface.Internal.Windows;

/// <summary>Console intake and immutable data shared by the window and its worker.</summary>
internal static class ConsoleLog
{
    internal static Regex? Compile(string pattern) => string.IsNullOrEmpty(pattern)
        ? null
        : new(pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));

    /// <summary>Many producers, one framework reader. Only the reader touches the deferred head.</summary>
    internal sealed class InputQueue
    {
        private readonly ConcurrentQueue<(string Line, LogEvent LogEvent)> entries = new();
        private Input? head;
        private long sequence;

        internal int Count => this.entries.Count + (this.head.HasValue ? 1 : 0);

        internal void Enqueue((string Line, LogEvent LogEvent) item) => this.entries.Enqueue(item);

        internal void Clear()
        {
            this.head = null;
            this.entries.Clear();
        }

        internal bool TryTake(long remaining, bool first, out Input input)
        {
            // ConcurrentQueue.TryPeek preserves the entire segment, including consumed LogEvents.
            // Keep just the copied head if the next event needs a fresh batch.
            if (this.head is { } deferred)
                input = deferred;
            else if (this.entries.TryDequeue(out var item))
                input = Input.Capture(++this.sequence, item.Line, item.LogEvent);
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

    internal readonly record struct Input(
        long Sequence, string Text, DateTimeOffset Timestamp, LogEventLevel Level, bool HasException, string? Source)
    {
        public long Characters => (long)this.Text.Length + (this.Source?.Length ?? 0);

        // These diagnostics belong in the log file only. Check once per event, before splitting.
        public bool IsIgnored => this.Text.StartsWith("TROUBLESHOOTING:") || this.Text.StartsWith("LASTEXCEPTION:");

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

    internal readonly record struct Line(
        long Sequence, int Offset, string Text, DateTimeOffset Timestamp, LogEventLevel Level, bool HasException, string? Source)
    {
        public (long Sequence, int Offset) Id => (this.Sequence, this.Offset);

        public bool IsMultiline => this.Offset != 0;
    }

    internal readonly record struct Rule(string Source, LogEventLevel Level, Regex? Pattern);

    internal sealed record Filter(
        long Revision,
        LogEventLevel MinimumLevel,
        bool ShowUncaughtExceptions,
        Regex? Pattern,
        bool Invalid,
        ImmutableArray<Rule> Rules)
    {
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
