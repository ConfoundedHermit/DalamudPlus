using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.Windows;

using Serilog.Events;

using Xunit;

using static Dalamud.Interface.Internal.Windows.ConsoleLog;

using Processor = Dalamud.Interface.Internal.Windows.ConsoleLogProcessor;

namespace Dalamud.Test.Interface;

public class ConsoleLogProcessorTests
{
    private static readonly Filter All = new(1, LogEventLevel.Verbose, false, null, false, []);

    [Fact]
    public Task BusyUpdatesLeaveExcessEventsQueuedAndOnlyTheOwnerPublishes() => OnOwner(() =>
    {
        var worker = new Worker();
        var lines = Enumerable.Range(0, Processor.MaxEvents + 5).Select(i => $"event {i}").ToArray();
        using var log = worker.Create(lines.Length);
        foreach (var line in lines)
            worker.Enqueue(line);

        log.Update();
        var first = log.Pending;
        Assert.NotNull(first);
        for (var i = 0; i < 32; i++)
            log.Update();

        Assert.Same(first, log.Pending);
        Assert.Equal(1, worker.Submissions);
        Assert.Equal(5, worker.Input.Count);
        worker.Complete(first);
        Assert.NotEqual(Environment.CurrentManagedThreadId, worker.ThreadId);
        Assert.Empty(log.Raw);
        Assert.Empty(log.Filtered);

        worker.Drain(log);
        Assert.Equal(lines, log.Raw.Select(row => row.Data.Text));
        Assert.Equal(lines, log.Filtered.Select(row => row.Data.Text));
        var ids = log.Raw.Select(row => row.Data.Sequence).ToArray();
        Assert.Equal(ids.Distinct().Order(), ids);
    });

    [Fact]
    public Task TaggedMultilineInputAndCommandsKeepTheOriginalFilterOrder() => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(10, All with
        {
            Pattern = new Regex("plugin", RegexOptions.IgnoreCase),
            Rules = [new("Plugin", LogEventLevel.Warning, new Regex("pass"))],
        });
        var plugin = new LogEvent(default, LogEventLevel.Warning, null, MessageTemplate.Empty, []);
        plugin.AddOrUpdateProperty(new LogEventProperty("Dalamud.PluginName", new ScalarValue("PLUGIN")));
        worker.Enqueue("TROUBLESHOOTING:details\npass", plugin);
        worker.Enqueue("echo");
        worker.Enqueue("pass\rmiss\r\npass again\n", plugin);
        log.Update();
        plugin.AddOrUpdateProperty(new LogEventProperty("Dalamud.ModuleName", new ScalarValue("Module")));
        worker.Enqueue("plugin pass", plugin);
        worker.Drain(log);

        Assert.Equal(["echo", "pass", "miss", "pass again", "", "plugin pass"], log.Raw.Select(row => row.Data.Text));
        Assert.Equal(["pass", "pass again"], log.Filtered.Select(row => row.Data.Text));
        Assert.Equal("DalamudInternal", log.Raw[^1].Data.Source);
    });

    [Fact]
    public Task ByteBudgetAdmitsOneOversizedLineWithoutLettingLaterInputPass() => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(10);
        var half = new string('a', (Processor.MaxCharacters / 2) + 1);
        var oversized = new string('b', Processor.MaxCharacters + 1);
        worker.Enqueue(half);
        worker.Enqueue(half);
        worker.Enqueue($"before\n{oversized}\nafter");
        worker.Enqueue("echo");
        log.Update();
        Assert.Equal(3, worker.Input.Count);

        while (log.Pending is { } pending)
        {
            var previous = log.Raw.Count;
            worker.Complete(pending);
            log.Update();
            var added = log.Raw.Skip(previous).Select(row => row.Data.Text).ToArray();
            if (added.Sum(line => line.Length) > Processor.MaxCharacters)
                Assert.Equal(oversized, Assert.Single(added));
        }

        Assert.Equal([half, half, "before", oversized, "after", "echo"], log.Raw.Select(row => row.Data.Text));
    });

    [Fact]
    public Task ClearingTheQueueAlsoDropsItsDeferredHead() => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(10);
        worker.Enqueue(new string('a', Processor.MaxCharacters - 1));
        worker.Enqueue("deferred");
        log.Update();
        Assert.Equal(1, worker.Input.Count);
        log.Clear();
        worker.Enqueue("after clear");
        worker.Drain(log);
        Assert.Equal("after clear", Assert.Single(log.Raw).Data.Text);
    });

    [Fact]
    public Task FaultAfterOneChunkRetriesFromTheUncommittedOffset() => OnOwner(() =>
    {
        var worker = new Worker();
        var lines = Enumerable.Range(0, (2 * Processor.MaxRows) + 3).Select(i => i.ToString()).ToArray();
        using var log = worker.Create(lines.Length + 2);
        worker.Enqueue(string.Join("\r\n", lines) + "\n");
        worker.Enqueue("echo");
        log.Update();
        worker.Complete(log.Pending!);
        log.Update();
        var committed = log.Raw.Count;
        Assert.InRange(committed, 1, Processor.MaxRows);
        worker.Complete(log.Pending!, fail: true);
        log.Update();
        Assert.Equal(committed, log.Raw.Count);

        worker.Drain(log);
        Assert.Equal(lines.Append("").Append("echo"), log.Raw.Select(row => row.Data.Text));
        Assert.Equal(log.Raw.Count, log.Raw.Select(row => row.Data.Id).Distinct().Count());
        Assert.Equal(log.Raw[0].Data.Sequence, log.Raw[^2].Data.Sequence);
        Assert.True(log.Raw[^1].Data.Sequence > log.Raw[^2].Data.Sequence);
    });

    [Fact]
    public Task RefilterMergesNewMatchesAfterTheCapturedRowsEvenWhenRawHistoryRolls() => OnOwner(() =>
    {
        var worker = new Worker();
        var lines = Enumerable.Range(0, (2 * Processor.HistoryChunk) + 1).Select(i => $"row {i}").ToArray();
        using var log = worker.Create(lines.Length);
        worker.Enqueue(string.Join('\n', lines));
        worker.Drain(log);
        var old = log.Filtered;
        var selected = old[0];
        selected.SelectedForCopy = true;

        log.SetFilter(All with { Revision = 2, Pattern = new Regex("0$") });
        var arrivals = Enumerable.Range(0, Processor.MaxRows + 3).Select(i => $"later {i}").ToArray();
        worker.Enqueue(string.Join('\n', arrivals));
        log.Update();
        worker.Complete(log.Pending!);
        log.Update();
        Assert.Same(old, log.Filtered);
        Assert.Equal(lines, old.Select(row => row.Data.Text));
        Assert.NotSame(selected, log.Raw[0]);

        worker.Drain(log);
        var all = lines.Concat(arrivals);
        Assert.Equal(all.TakeLast(lines.Length), log.Raw.Select(row => row.Data.Text));
        Assert.Equal(all.Where(line => line.EndsWith('0')), log.Filtered.Select(row => row.Data.Text));
        Assert.Same(selected, Assert.Single(log.Filtered, row => row.SelectedForCopy));
    });

    [Fact]
    public Task RefilterCatchesUpWithContinuousInputMidEvent() => OnOwner(() =>
    {
        var worker = new Worker();
        var limit = 6 * Processor.HistoryChunk;
        var lines = Enumerable.Range(0, limit + (3 * Processor.HistoryChunk)).Select(i => $"line {i}").ToArray();
        using var log = worker.Create(limit);
        worker.Enqueue(string.Join('\n', lines));
        log.Update();
        while (log.Raw.Count < limit)
        {
            worker.Complete(log.Pending!);
            log.Update();
        }

        var old = log.Filtered;
        log.SetFilter(All with { Revision = 2, Pattern = new Regex("[02468]$") });
        while (log.Filtered == old)
        {
            worker.Complete(log.Pending!);
            log.Update();
        }

        Assert.NotNull(log.Pending);
        worker.Drain(log);
        Assert.Equal(lines.TakeLast(limit), log.Raw.Select(row => row.Data.Text));
        Assert.Equal(lines.Where((_, i) => i % 2 == 0), log.Filtered.Select(row => row.Data.Text));
        Assert.Equal(log.Filtered.Count, log.Filtered.Select(row => row.Data.Id).Distinct().Count());
        Assert.Equal(log.Raw[^1].Data.Sequence, log.Filtered[0].Data.Sequence);
    });

    [Fact]
    public Task CopyAndLazyHighlightsFollowTheSelectedEntryAfterRawRollover() => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(2, All with { Pattern = new Regex("keep") });
        worker.Enqueue("keep one\r\nkeep two");
        worker.Drain(log);
        var entry = log.Filtered[1];
        entry.SelectedForCopy = true;
        var highlights = new ConsoleWindow.HighlightCache();
        var one = new Regex("one");
        highlights.BeginFrame(one);
        var first = highlights.Get(entry);
        Assert.Empty(first!);
        worker.Enqueue("other\nmore");
        worker.Drain(log);

        Assert.DoesNotContain(entry, log.Raw);
        Assert.Same(entry, Assert.Single(log.Filtered, row => row.SelectedForCopy));
        Assert.Equal($"{default(DateTimeOffset):HH:mm:ss.fff} | INF | keep one", log.Filtered[0].ToString());
        Assert.Equal("\tkeep two", entry.ToString());
        highlights.BeginFrame(one);
        Assert.Same(first, highlights.Get(entry));
        highlights.BeginFrame(one);
        highlights.BeginFrame(one);
        Assert.NotSame(first, highlights.Get(entry));
        highlights.BeginFrame(new Regex("two"));
        Assert.Equal("two", Assert.Single(highlights.Get(entry)!).Value);
        highlights.BeginFrame(null);
        Assert.Null(highlights.Get(entry));
    });

    [Fact]
    public Task FullHistoryChunkLeavesArrivalMergeAndScrollAdjustmentForTheNextUpdate() => OnOwner(() =>
    {
        var worker = new Worker();
        var size = 2 * Processor.HistoryChunk;
        using var log = worker.Create(size);
        worker.Enqueue(new string('\n', size - 1));
        worker.Drain(log);
        var old = log.Filtered;
        log.SetFilter(All with { Revision = 2 });
        worker.Enqueue("first\nsecond");
        worker.Drain(log);
        Assert.Same(old, log.Filtered);
        Assert.Equal(0, log.NewRolledLines);
        var submitted = worker.Submissions;

        log.Update();
        Assert.Equal(submitted, worker.Submissions);
        Assert.Equal(2, log.NewRolledLines);
        Assert.Equal(log.Raw.Select(row => row.Data.Id), log.Filtered.Select(row => row.Data.Id));
    });

    [Fact]
    public Task EditsCoalesceAndRecheckPreparedInputUnderTheLatestFilter() => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(10);
        worker.Enqueue("old\nkeep");
        worker.Drain(log);
        log.SetFilter(All with { Revision = 2, Pattern = new Regex("old") });
        worker.Enqueue("old again\rkeep again\r\n");
        log.Update();
        var submitted = worker.Submissions;
        for (var i = 3; i <= 32; i++)
        {
            log.SetFilter(All with { Revision = i, Pattern = new Regex(i.ToString()) });
            log.Update();
        }

        Assert.Equal(submitted, worker.Submissions);
        worker.Complete(log.Pending!);
        log.SetFilter(All with { Revision = 33, Pattern = new Regex("keep") });
        worker.Drain(log);
        Assert.Equal(["old", "keep", "old again", "keep again", ""], log.Raw.Select(row => row.Data.Text));
        Assert.Equal(["keep", "keep again"], log.Filtered.Select(row => row.Data.Text));
    });

    [Fact]
    public Task CompletedUnpublishedLinesAreRecheckedAfterAnEditAndDiscardedAfterClear() => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(8);
        worker.Enqueue("first\r\nsecond");
        log.Update();
        worker.Complete(log.Pending!);
        log.SetFilter(All with { Revision = 2, Pattern = new Regex("second") });
        worker.Drain(log);
        Assert.Equal(["first", "second"], log.Raw.Select(row => row.Data.Text));
        Assert.Same(log.Raw[1], Assert.Single(log.Filtered));

        worker.Enqueue("second stale");
        log.Update();
        worker.Complete(log.Pending!);
        log.Clear();
        worker.Enqueue("second current");
        worker.Drain(log);
        Assert.Equal("second current", Assert.Single(log.Raw).Data.Text);
        Assert.Same(log.Raw[0], Assert.Single(log.Filtered));
    });

    [Fact]
    public Task InvalidEditPreservesTheLastViewAndRejectsInFlightExceptionsUntilCorrection() => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(10);
        worker.Enqueue("visible");
        worker.Drain(log);
        worker.Enqueue("uncaught", new LogEvent(default, LogEventLevel.Error, new Exception(), MessageTemplate.Empty, []));
        log.Update();
        log.SetFilter(All with { Revision = 2, Invalid = true, ShowUncaughtExceptions = true }, refilter: false);
        worker.Drain(log);
        Assert.Equal(["visible", "uncaught"], log.Raw.Select(row => row.Data.Text));
        Assert.Equal("visible", Assert.Single(log.Filtered).Data.Text);

        log.SetFilter(All with { Revision = 3, Pattern = new Regex("missing"), ShowUncaughtExceptions = true });
        worker.Drain(log);
        Assert.Equal("uncaught", Assert.Single(log.Filtered).Data.Text);
    });

    [Fact]
    public Task OnlyFilteredEvictionsMoveTheScrollPositionAndBothRingsResizeIndependently() => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(3, All with { Pattern = new Regex("^a") });
        worker.Enqueue("a0\na1\na2\nb0\nb1\nb2");
        worker.Drain(log);
        Assert.Equal(0, log.NewRolledLines);
        log.Resize(2);
        Assert.Equal(["b1", "b2"], log.Raw.Select(row => row.Data.Text));
        Assert.Equal(["a1", "a2"], log.Filtered.Select(row => row.Data.Text));
        log.Resize(4);
        worker.Enqueue("a3\na4\nb3\na5");
        worker.Drain(log);
        Assert.Equal(1, log.NewRolledLines);
        Assert.Equal(["a2", "a3", "a4", "a5"], log.Filtered.Select(row => row.Data.Text));
        log.Update();
        Assert.Equal(0, log.NewRolledLines);
    });

    [Fact]
    public Task ResizePreservesTheAdmissionDecisionsAboveTheOriginalCutoff() => OnOwner(() =>
    {
        var worker = new Worker();
        var limit = (2 * Processor.HistoryChunk) + 10;
        using var log = worker.Create(limit);
        worker.Enqueue("pass before" + new string('\n', limit - 1));
        worker.Drain(log);
        log.SetFilter(All with { Revision = 2, Pattern = new Regex("^pass") });
        log.Update();
        worker.Complete(log.Pending!);
        log.Update();
        log.SetFilter(All with { Revision = 3, Invalid = true }, refilter: false);
        worker.Enqueue("pass after");
        worker.Complete(log.Pending!);
        log.Update();
        worker.Complete(log.Pending!);
        log.Update();
        Assert.Equal("pass after", log.Raw[^1].Data.Text);
        Assert.NotNull(log.Pending);
        log.Resize(limit * 2);
        worker.Drain(log);
        Assert.Empty(log.Filtered);
        Assert.Equal("pass after", log.Raw[^1].Data.Text);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RegexTimeoutLeavesRawIntakeRunningAndAnEditOrClearRestoresMatching(bool history) => OnOwner(() =>
    {
        const string pattern = "^(a+)+$";
        var trouble = new string('a', 64) + "!";
        var worker = new Worker();
        using var log = worker.Create(10);
        var plugin = new LogEvent(default, LogEventLevel.Information, null, MessageTemplate.Empty, []);
        plugin.AddOrUpdateProperty(new LogEventProperty("Dalamud.PluginName", new ScalarValue("Plugin")));
        worker.Enqueue("previous", plugin);
        if (history)
            worker.Enqueue(trouble, plugin);
        worker.Drain(log);

        var previous = log.Filtered.ToArray();
        var rules = All with { Revision = 2, Rules = [new("Plugin", LogEventLevel.Debug, Compile(pattern))] };
        log.SetFilter(rules);
        if (history)
        {
            log.Update();
            log.SetFilter(rules with { Revision = 3, ShowUncaughtExceptions = true }, refilter: false);
        }

        if (!history)
            worker.Enqueue(trouble, plugin);
        worker.Enqueue("after", plugin);
        worker.Drain(log);
        Assert.Equal(pattern, log.TimedOutPattern);
        Assert.Equal(previous, log.Filtered.ToArray());
        Assert.Equal(["previous", trouble, "after"], log.Raw.Select(row => row.Data.Text));

        log.SetFilter(rules with { Revision = 4, ShowUncaughtExceptions = !history }, refilter: false);
        worker.Enqueue("aaa", plugin);
        worker.Drain(log);
        Assert.Equal(pattern, log.TimedOutPattern);
        Assert.Equal(previous, log.Filtered.ToArray());
        Assert.Equal("aaa", log.Raw[^1].Data.Text);

        if (history)
        {
            log.SetFilter(All with { Revision = 5 });
            worker.Drain(log);
            Assert.Equal(log.Raw.ToArray(), log.Filtered.ToArray());
        }
        else
        {
            log.Clear();
            worker.Enqueue("aaa", plugin);
            worker.Drain(log);
            Assert.Equal("aaa", Assert.Single(log.Filtered).Data.Text);
        }

        Assert.Null(log.TimedOutPattern);
    });

    [Fact]
    public Task ResizeDropsStaleHistoryMatchesButKeepsUnpublishedInput() => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(6);
        worker.Enqueue("a0\nb0\na1\nb1\nb2\nb3");
        worker.Drain(log);
        log.SetFilter(All with { Revision = 2, Pattern = new Regex("^a") });
        worker.Enqueue("a2");
        log.Update();
        log.Resize(3);
        worker.Drain(log);
        Assert.Equal(["b2", "b3", "a2"], log.Raw.Select(row => row.Data.Text));
        Assert.Same(log.Raw[^1], Assert.Single(log.Filtered));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClearDropsHistoryInFlightAndQueuedEventsButKeepsLaterInput(bool fail) => OnOwner(() =>
    {
        var worker = new Worker();
        using var log = worker.Create(8);
        worker.Enqueue("previous");
        worker.Drain(log);
        log.SetFilter(All with { Revision = 2, Pattern = new Regex("^p") });
        worker.Enqueue("pending");
        log.Update();
        var pending = log.Pending!;
        worker.Enqueue("prior");
        log.Clear();
        worker.Enqueue("post");
        Assert.Empty(log.Raw);
        Assert.Empty(log.Filtered);
        worker.Complete(pending, fail);
        worker.Drain(log);
        Assert.Equal("post", Assert.Single(log.Raw).Data.Text);
        Assert.Same(log.Raw[0], Assert.Single(log.Filtered));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DisposalDoesNotWaitForCompletionOrRequireAnotherTick(bool fail) => OnOwner(() =>
    {
        var worker = new Worker();
        var log = worker.Create(8);
        worker.Enqueue("unpublished");
        log.Update();
        var pending = log.Pending!;
        log.Dispose();
        worker.Complete(pending, fail);
        Assert.Empty(log.Raw);
        Assert.Empty(log.Filtered);
        worker.Enqueue("later");
        log.Update();
        Assert.Equal(1, worker.Input.Count);
        Assert.Equal(1, worker.Submissions);
    });

    private static Task OnOwner(Action run)
        => Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
               .WaitAsync(TimeSpan.FromSeconds(30));

    private sealed class Worker
    {
        private TaskCompletionSource<bool>? gate;

        public InputQueue Input { get; } = new();

        public int ThreadId { get; private set; }

        public int Submissions { get; private set; }

        public Processor Create(int limit, Filter? filter = null) => new(limit, this.Input, filter ?? All, this.Run);

        public void Enqueue(string line, LogEvent? logEvent = null)
            => this.Input.Enqueue((line, logEvent ?? new LogEvent(default, LogEventLevel.Information, null, MessageTemplate.Empty, [])));

        public void Complete(Task pending, bool fail = false)
        {
            Assert.InRange(this.Submissions, 1, 256);
            var current = this.gate;
            Assert.NotNull(current);
            this.gate = null;
            current.SetResult(fail);
            pending.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }

        public void Drain(Processor log)
        {
            log.Update();
            while (log.Pending is { } pending)
            {
                var count = log.Raw.Count;
                this.Complete(pending);
                log.Update();
                Assert.InRange(log.Raw.Count - count, 0, Processor.MaxRows);
            }

            Assert.Equal(0, this.Input.Count);
        }

        private Task Run(Action action)
        {
            this.Submissions++;
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Null(this.gate);
            this.gate = release;
            return Task.Run(async () =>
            {
                if (await release.Task)
                    throw new InvalidOperationException("Injected console worker failure");

                this.ThreadId = Environment.CurrentManagedThreadId;
                action();
            });
        }
    }
}
