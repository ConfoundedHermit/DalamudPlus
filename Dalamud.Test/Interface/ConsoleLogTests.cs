using System;
using System.Linq;
using System.Text.RegularExpressions;

using Dalamud.Interface.Internal.Windows;
using Dalamud.Utility;

using Serilog.Events;

using Xunit;

using static Dalamud.Interface.Internal.Windows.ConsoleLog;

namespace Dalamud.Test.Interface;

public class ConsoleLogTests
{
    [Fact]
    public void EmptyPatternNeedsNoMatchingOrHighlightCollection()
    {
        Assert.Null(Compile(string.Empty));
        var regex = Compile("Ab");
        Assert.NotNull(regex);
        Assert.True(regex.IsMatch("ab"));
        Assert.NotEqual(Regex.InfiniteMatchTimeout, regex.MatchTimeout);
    }

    [Fact]
    public void AHighlightTimeoutStopsMatchingUntilTheNextPattern()
    {
        const string pattern = "^(a+)+$";
        var line = new Line(1, 0, new string('a', 64) + "!", default, default, false, null);
        var cache = new ConsoleWindow.HighlightCache();
        var regex = Compile(pattern);
        cache.BeginFrame(regex);
        Assert.Null(cache.Get(new ConsoleWindow.LogEntry(line, true)));
        Assert.Equal(pattern, cache.TimedOutPattern);
        var next = new ConsoleWindow.LogEntry(line with { Text = "aaa" }, true);
        cache.BeginFrame(regex);
        Assert.Null(cache.Get(next));
        cache.BeginFrame(Compile("aaa"));
        Assert.Null(cache.TimedOutPattern);
        Assert.Single(cache.Get(next)!);
    }

    [Fact]
    public void PagedHistoryKeepsRollingListOrderAcrossWrapResizeAndClear()
    {
        var actual = new ConsoleLogHistory(513);
        var expected = new RollingList<ConsoleWindow.LogEntry>(513);
        foreach (var limit in new[] { 1000, 512, 1100, 100, 2000 })
        {
            for (var i = 0; i < 1234; i++)
            {
                var entry = new ConsoleWindow.LogEntry(new Line(i, 0, "", default, default, false, null), true);
                actual.Add(entry);
                expected.Add(entry);
            }

            Assert.Equal(expected.ToArray(), actual.ToArray());
            expected.Size = limit;
            actual = actual.Resize(limit);
            Assert.Equal(expected.ToArray(), actual.ToArray());
        }

        actual.Clear();
        Assert.Empty(actual);
        actual.Add(expected[0]);
        Assert.Same(expected[0], Assert.Single(actual));
    }

    [Fact]
    public void CaptureTakesOnlyTheSourceAndEventValuesAtIntake()
    {
        var timestamp = DateTimeOffset.UnixEpoch.AddMinutes(10);
        var logEvent = new LogEvent(timestamp, LogEventLevel.Error, new Exception(), MessageTemplate.Empty, []);
        logEvent.AddOrUpdateProperty(new LogEventProperty("Dalamud.PluginName", new ScalarValue(42)));
        Assert.Null(Input.Capture(1, "value", logEvent).Source);

        logEvent.AddOrUpdateProperty(new LogEventProperty("Dalamud.PluginName", new ScalarValue("Plugin")));
        var plugin = Input.Capture(2, "plugin", logEvent);
        logEvent.AddOrUpdateProperty(new LogEventProperty("Dalamud.ModuleName", new ScalarValue("Module")));
        var module = Input.Capture(3, "module", logEvent);

        Assert.Equal(new Input(2, "plugin", timestamp, LogEventLevel.Error, true, "Plugin"), plugin);
        Assert.Equal(new Input(3, "module", timestamp, LogEventLevel.Error, true, "DalamudInternal"), module);
    }

    [Theory]
    [InlineData("TROUBLESHOOTING:\nmore", true)]
    [InlineData("LASTEXCEPTION:details", true)]
    [InlineData("lastException:details", false)]
    [InlineData("text\nTROUBLESHOOTING:", false)]
    public void FileOnlyPrefixesApplyToTheWholeEvent(string text, bool ignored)
    {
        var input = new Input(1, text, default, LogEventLevel.Debug, false, null);
        Assert.Equal(ignored, input.IsIgnored);
    }

    [Fact]
    public void MixedBreaksPreserveEmptyLinesMetadataAndOffsets()
    {
        var timestamp = DateTimeOffset.UnixEpoch;
        var input = new Input(7, "\rfirst\r\n\nend\n", timestamp, LogEventLevel.Warning, true, "Plugin");
        var offset = 0;
        foreach (var (start, text) in new[] { (0, ""), (1, "first"), (8, ""), (9, "end"), (13, "") })
        {
            var row = input.ReadLine(ref offset);
            Assert.Equal(new Line(7, start, text, timestamp, LogEventLevel.Warning, true, "Plugin"), row);
            Assert.Equal(start != 0, row.IsMultiline);
        }

        Assert.Equal(-1, offset);
    }

    [Theory]
    [InlineData("")]
    [InlineData("help")]
    public void UnsplitCommandEchoReusesTheOriginalText(string text)
    {
        var logEvent = new LogEvent(default, LogEventLevel.Information, null, MessageTemplate.Empty, []);
        var input = Input.Capture(1, text, logEvent);
        var offset = 0;
        var row = input.ReadLine(ref offset);
        Assert.Same(text, row.Text);
        Assert.Null(row.Source);
        Assert.False(row.HasException);
        Assert.Equal(-1, offset);
    }

    [Fact]
    public void UncaughtExceptionsBypassPatternsOnlyAfterValidityAndLevelChecks()
    {
        var filter = new Filter(1, LogEventLevel.Error, true, new Regex("other"), false, [new("Plugin", LogEventLevel.Debug, null)]);
        var error = new Line(1, 0, "failure", default, LogEventLevel.Error, true, null);
        Assert.True(filter.Matches(error));
        Assert.False((filter with { Invalid = true }).Matches(error));
        Assert.False((filter with { ShowUncaughtExceptions = false }).Matches(error));
        Assert.False(filter.Matches(error with { Level = LogEventLevel.Warning }));
        Assert.False(filter.Matches(error with { Source = "Plugin" }));
        Assert.False(filter.Matches(error with { HasException = false }));
    }

    [Fact]
    public void GlobalSourceOrContentMatchStillRequiresAnEligiblePluginRule()
    {
        var filter = new Filter(
            1, LogEventLevel.Debug, false, new Regex("alpha", RegexOptions.IgnoreCase), false,
            [new("ALPHA", LogEventLevel.Error, new Regex("^ok$")), new("Beta", LogEventLevel.Warning, null)]);
        var line = new Line(1, 0, "ok", default, LogEventLevel.Error, false, "Alpha");
        Assert.True(filter.Matches(line));
        Assert.False(filter.Matches(line with { Text = "OK" }));
        Assert.False(filter.Matches(line with { Level = LogEventLevel.Warning }));
        Assert.False(filter.Matches(line with { Source = "Beta" }));
        Assert.True(filter.Matches(line with { Source = "Beta", Text = "Alpha" }));
        Assert.False(filter.Matches(line with { Source = "other", Text = "Alpha" }));
    }
}
