using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Console;
using Dalamud.Game;
using Dalamud.Game.Command;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.ImGuiNotification.Internal;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Services;
using Dalamud.Utility;

using Serilog;
using Serilog.Events;

namespace Dalamud.Interface.Internal.Windows;

/// <summary>
/// The window that displays the Dalamud log file in-game.
/// </summary>
internal class ConsoleWindow : Window, IDisposable
{
    private const int LogLinesMinimum = 100;
    private const int LogLinesMaximum = 1000000;
    private const int HistorySize = 50;

    // Fields below should be touched only from the main thread.
    private readonly ConsoleLogProcessor logs;
    private readonly HighlightCache highlights = new();
    private readonly Framework framework;

    private readonly List<PluginFilterEntry> pluginFilters = [];

    private readonly DalamudConfiguration configuration;

    private LogEventLevel minimumLevel;
    private long filterRevision;
    private bool disposed;
    private bool filterChanged;
    private bool pendingRefilter;
    private bool pendingClearLog;

    private bool? lastCmdSuccess;

    private ImGuiListClipperPtr clipperPtr;
    private string commandText = string.Empty;
    private string textFilter = string.Empty;
    private string textHighlight = string.Empty;
    private string selectedSource = "DalamudInternal";
    private string pluginFilter = string.Empty;

    private Regex? compiledLogFilter;
    private Regex? compiledLogHighlight;
    private Exception? exceptionLogFilter;
    private Exception? exceptionLogHighlight;

    private bool filterShowUncaughtExceptions;
    private bool settingsPopupWasOpen;
    private bool showFilterToolbar;
    private bool copyMode;
    private bool killGameArmed;
    private bool autoScroll;
    private int logLinesLimit;
    private bool autoOpen;

    private int historyPos;
    private int copyStart = -1;

    private string? completionZipText = null;
    private int completionTabIdx = 0;

    private IActiveNotification? prevCopyNotification;

    /// <summary>Initializes a new instance of the <see cref="ConsoleWindow"/> class.</summary>
    /// <param name="configuration">An instance of <see cref="DalamudConfiguration"/>.</param>
    public ConsoleWindow(DalamudConfiguration configuration)
        : base("Dalamud Console", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.configuration = configuration;

        this.autoScroll = configuration.LogAutoScroll;
        this.autoOpen = configuration.LogOpenAtStartup;

        var cm = Service<ConsoleManager>.Get();
        cm.AddCommand("clear", "Clear the console log", () =>
        {
            this.QueueClear();
            return true;
        });
        cm.AddAlias("clear", "cls");

        this.Size = new Vector2(500, 400);
        this.SizeCondition = ImGuiCond.FirstUseEver;

        this.RespectCloseHotkey = false;

        this.logLinesLimit = configuration.LogLinesLimit;

        var limit = Math.Max(LogLinesMinimum, this.logLinesLimit);
        this.logs = new(limit, NewLogEntries, this.CaptureFilter());

        this.configuration.DalamudConfigurationSaved += this.OnDalamudConfigurationSaved;

        this.clipperPtr = ImGui.ImGuiListClipper();
        this.framework = Service<Framework>.Get();
        this.framework.Update += this.FrameworkOnUpdate;
    }

    /// <summary>Gets the queue where log entries that are not processed yet are stored.</summary>
    public static ConsoleLog.InputQueue NewLogEntries { get; } = new();

    /// <summary>
    /// Gets or sets the current text filter.
    /// </summary>
    public string TextFilter
    {
        get => this.textFilter;
        set
        {
            this.textFilter = value;
            this.RecompileLogFilter();
        }
    }

    /// <inheritdoc/>
    public override void OnOpen()
    {
        this.killGameArmed = false;
        base.OnOpen();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        this.configuration.DalamudConfigurationSaved -= this.OnDalamudConfigurationSaved;
        this.framework.Update -= this.FrameworkOnUpdate;
        this.logs.Dispose();
        this.highlights.Clear();

        this.clipperPtr.Destroy();
        this.clipperPtr = default;
    }

    /// <inheritdoc/>
    public override void Draw()
    {
        this.DrawOptionsToolbar();

        this.DrawFilterToolbar();

        if (this.logs.TimedOutPattern is { } filter)
            ImGui.TextColored(ImGuiColors.ErrorForeground, $"Regex filter timed out. Edit or clear to resume matching: {filter}");

        this.highlights.BeginFrame(this.compiledLogHighlight ?? (this.logs.TimedOutPattern == null ? this.compiledLogFilter : null));
        if (this.highlights.TimedOutPattern is { } highlight)
            ImGui.TextColored(ImGuiColors.ErrorForeground, $"Regex highlight timed out: {highlight}");

        if (this.exceptionLogFilter is not null)
        {
            ImGui.TextColored(
                ImGuiColors.ErrorForeground,
                $"Regex Filter Error: {this.exceptionLogFilter.GetType().Name}");
            ImGui.Text(this.exceptionLogFilter.Message);
        }

        if (this.exceptionLogHighlight is not null)
        {
            ImGui.TextColored(
                ImGuiColors.ErrorForeground,
                $"Regex Highlight Error: {this.exceptionLogHighlight.GetType().Name}");
            ImGui.Text(this.exceptionLogHighlight.Message);
        }

        var sendButtonSize = ImGui.CalcTextSize("Send"u8) +
                             ((new Vector2(16, 0) + (ImGui.GetStyle().FramePadding * 2)) * ImGuiHelpers.GlobalScale);
        var scrollingHeight = ImGui.GetContentRegionAvail().Y - sendButtonSize.Y;
        ImGui.BeginChild(
            "scrolling"u8,
            new Vector2(0, scrollingHeight),
            false,
            ImGuiWindowFlags.AlwaysHorizontalScrollbar | ImGuiWindowFlags.AlwaysVerticalScrollbar);

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);

        ImGui.PushFont(InterfaceManager.MonoFont);

        var childPos = ImGui.GetWindowPos();
        var childDrawList = ImGui.GetWindowDrawList();
        var childSize = ImGui.GetWindowSize();

        var timestampWidth = ImGui.CalcTextSize("00:00:00.000"u8).X;
        var levelWidth = ImGui.CalcTextSize("AAA"u8).X;
        var separatorWidth = ImGui.CalcTextSize(" | "u8).X;
        var cursorLogLevel = timestampWidth + separatorWidth;
        var cursorLogLine = cursorLogLevel + levelWidth + separatorWidth;

        var lastLinePosY = 0.0f;
        var logLineHeight = 0.0f;

        this.clipperPtr.Begin(this.logs.Filtered.Count);
        while (this.clipperPtr.Step())
        {
            for (var i = this.clipperPtr.DisplayStart; i < this.clipperPtr.DisplayEnd; i++)
            {
                var index = Math.Max(
                    i - this.logs.NewRolledLines,
                    0); // Prevents flicker effect. Also workaround to avoid negative indexes.
                var line = this.logs.Filtered[index];

                if (!line.IsMultiline)
                    ImGui.Separator();

                if (line.SelectedForCopy)
                {
                    ImGui.PushStyleColor(ImGuiCol.Header, ImGuiColors.ParsedGrey);
                    ImGui.PushStyleColor(ImGuiCol.HeaderActive, ImGuiColors.ParsedGrey);
                    ImGui.PushStyleColor(ImGuiCol.HeaderHovered, ImGuiColors.ParsedGrey);
                }
                else
                {
                    ImGui.PushStyleColor(ImGuiCol.Header, GetColorForLogEventLevel(line.Level));
                    ImGui.PushStyleColor(ImGuiCol.HeaderActive, GetColorForLogEventLevel(line.Level));
                    ImGui.PushStyleColor(ImGuiCol.HeaderHovered, GetColorForLogEventLevel(line.Level));
                }

                ImGui.Selectable(
                    "###console_null"u8,
                    true,
                    ImGuiSelectableFlags.AllowItemOverlap | ImGuiSelectableFlags.SpanAllColumns);

                // This must be after ImGui.Selectable, it uses ImGui.IsItem... functions
                this.HandleCopyMode(index, line);

                ImGui.SameLine();

                ImGui.PopStyleColor(3);

                if (!line.IsMultiline)
                {
                    ImGui.Text(line.TimestampString);
                    ImGui.SameLine();

                    ImGui.SetCursorPosX(cursorLogLevel);
                    ImGui.Text(GetTextForLogEventLevel(line.Level));
                    ImGui.SameLine();
                }

                ImGui.SetCursorPosX(cursorLogLine);
                if (this.highlights.Get(line) is { Count: > 0 } matches)
                {
                    this.DrawHighlighted(
                        line.Line,
                        matches,
                        ImGui.GetColorU32(ImGuiCol.Text),
                        ImGui.GetColorU32(ImGuiColors.HealerGreen));
                }
                else
                {
                    ImGui.Text(line.Line);
                }

                var currentLinePosY = ImGui.GetCursorPosY();
                logLineHeight = currentLinePosY - lastLinePosY;
                lastLinePosY = currentLinePosY;
            }
        }

        this.clipperPtr.End();

        ImGui.PopFont();

        ImGui.PopStyleVar();

        if (!this.autoScroll || ImGui.GetScrollY() < ImGui.GetScrollMaxY())
        {
            ImGui.SetScrollY(ImGui.GetScrollY() - (logLineHeight * this.logs.NewRolledLines));
        }

        if (this.autoScroll && ImGui.GetScrollY() >= ImGui.GetScrollMaxY())
        {
            ImGui.SetScrollHereY(1.0f);
        }

        // Draw dividing lines
        var div1Offset = MathF.Round((timestampWidth + (separatorWidth / 2)) - ImGui.GetScrollX());
        var div2Offset = MathF.Round((cursorLogLevel + levelWidth + (separatorWidth / 2)) - ImGui.GetScrollX());
        childDrawList.AddLine(
            new(childPos.X + div1Offset, childPos.Y),
            new(childPos.X + div1Offset, childPos.Y + childSize.Y),
            0x4FFFFFFF,
            1.0f);
        childDrawList.AddLine(
            new(childPos.X + div2Offset, childPos.Y),
            new(childPos.X + div2Offset, childPos.Y + childSize.Y),
            0x4FFFFFFF,
            1.0f);

        ImGui.EndChild();

        var hadColor = false;
        if (this.lastCmdSuccess.HasValue)
        {
            hadColor = true;
            ImGui.PushStyleColor(ImGuiCol.FrameBg, this.lastCmdSuccess.Value ? ImGuiColors.SuccessBackground : ImGuiColors.ErrorBackground);
        }

        ImGui.SetNextItemWidth(
            ImGui.GetContentRegionAvail().X - sendButtonSize.X -
            (ImGui.GetStyle().ItemSpacing.X * ImGuiHelpers.GlobalScale));

        var getFocus = false;
        unsafe
        {
            if (ImGui.InputText(
                    "##command_box"u8,
                    ref this.commandText,
                    255,
                    ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.CallbackCompletion |
                    ImGuiInputTextFlags.CallbackHistory | ImGuiInputTextFlags.CallbackEdit,
                    this.CommandInputCallback))
            {
                NewLogEntries.Enqueue((this.commandText, new LogEvent(DateTimeOffset.Now, LogEventLevel.Information, null, new MessageTemplate(string.Empty, []), [])));
                this.ProcessCommand();
                getFocus = true;
            }

            ImGui.SameLine();
        }

        ImGui.SetItemDefaultFocus();
        if (getFocus) ImGui.SetKeyboardFocusHere(-1); // Auto focus previous widget

        if (hadColor) ImGui.PopStyleColor();

        if (ImGui.Button("Send"u8, sendButtonSize))
        {
            this.ProcessCommand();
        }
    }

    private static string GetTextForLogEventLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Error => "ERR",
        LogEventLevel.Verbose => "VRB",
        LogEventLevel.Debug => "DBG",
        LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN",
        LogEventLevel.Fatal => "FTL",
        _ => "???",
    };

    private static uint GetColorForLogEventLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Error => 0x800000EE,
        LogEventLevel.Verbose => 0x00000000,
        LogEventLevel.Debug => 0x00000000,
        LogEventLevel.Information => 0x00000000,
        LogEventLevel.Warning => 0x8A0070EE,
        LogEventLevel.Fatal => 0x800000EE,
        _ => 0x30FFFFFF,
    };

    private ConsoleLog.Filter CaptureFilter()
    {
        this.minimumLevel = EntryPoint.LogLevelSwitch.MinimumLevel;
        return new(
            ++this.filterRevision,
            this.minimumLevel,
            this.filterShowUncaughtExceptions,
            this.compiledLogFilter,
            this.exceptionLogFilter != null,
            [.. this.pluginFilters.Select(entry => new ConsoleLog.Rule(entry.Source, entry.Level, entry.FilterRegex))]);
    }

    private void FrameworkOnUpdate(IFramework framework)
    {
        if (this.disposed)
            return;

        if (this.pendingClearLog)
        {
            this.pendingClearLog = false;
            this.copyStart = -1;
            this.highlights.Clear();
            this.logs.Clear();
        }

        // An invalid expression changes admission of future lines but leaves the displayed history intact.
        if (this.pendingRefilter || this.filterChanged || this.minimumLevel != EntryPoint.LogLevelSwitch.MinimumLevel)
        {
            this.logs.SetFilter(this.CaptureFilter(), this.pendingRefilter);
            this.filterChanged = false;
            this.pendingRefilter = false;
        }

        var previous = this.logs.Filtered;
        this.logs.Update();
        if (previous != this.logs.Filtered || this.copyStart < this.logs.NewRolledLines)
            this.copyStart = -1;
        else
            this.copyStart -= this.logs.NewRolledLines;
    }

    private void HandleCopyMode(int i, LogEntry line)
    {
        var selectionChanged = false;

        // If copyStart is -1, it means a drag has not been started yet, let's start one, and select the starting spot.
        if (this.copyMode && this.copyStart == -1 && ImGui.IsItemClicked())
        {
            this.copyStart = i;
            line.SelectedForCopy = !line.SelectedForCopy;

            selectionChanged = true;
        }

        // Update the selected range when dragging over entries
        if (this.copyMode && this.copyStart != -1 && ImGui.IsItemHovered() &&
            ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            if (!line.SelectedForCopy)
            {
                foreach (var index in Enumerable.Range(0, this.logs.Filtered.Count))
                {
                    if (this.copyStart < i)
                    {
                        this.logs.Filtered[index].SelectedForCopy = index >= this.copyStart && index <= i;
                    }
                    else
                    {
                        this.logs.Filtered[index].SelectedForCopy = index >= i && index <= this.copyStart;
                    }
                }

                selectionChanged = true;
            }
        }

        // Finish the drag, we should have already marked all dragged entries as selected by now.
        if (this.copyMode && this.copyStart != -1 && ImGui.IsItemHovered() &&
            ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            this.copyStart = -1;
        }

        if (selectionChanged)
            this.CopyFilteredLogEntries(true);
    }

    private void CopyFilteredLogEntries(bool selectedOnly)
    {
        var sb = new StringBuilder();
        var n = 0;
        foreach (var entry in this.logs.Filtered)
        {
            if (selectedOnly && !entry.SelectedForCopy)
                continue;

            n++;
            sb.AppendLine(entry.ToString());
        }

        if (n == 0)
            return;

        ImGui.SetClipboardText(sb.ToString());
        this.prevCopyNotification?.DismissNow();
        this.prevCopyNotification = Service<NotificationManager>.Get().AddNotification(
            new()
            {
                Title = this.WindowName,
                Content = $"{n:n0} line(s) copied.",
                Type = NotificationType.Success,
            });
    }

    private void DrawOptionsToolbar()
    {
        ImGui.PushItemWidth(150.0f * ImGuiHelpers.GlobalScale);
        if (ImGui.BeginCombo("##log_level"u8, $"{EntryPoint.LogLevelSwitch.MinimumLevel}+"))
        {
            foreach (var value in Enum.GetValues<LogEventLevel>())
            {
                if (ImGui.Selectable(value.ToString(), value == EntryPoint.LogLevelSwitch.MinimumLevel))
                {
                    EntryPoint.LogLevelSwitch.MinimumLevel = value;
                    this.configuration.LogLevel = value;
                    this.configuration.QueueSave();
                    this.QueueRefilter();
                }
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();

        var settingsPopup = ImGui.BeginPopup("##console_settings"u8);
        if (settingsPopup)
        {
            this.DrawSettingsPopup();
            ImGui.EndPopup();
        }
        else if (this.settingsPopupWasOpen)
        {
            // Prevent side effects in case Apply wasn't clicked
            this.logLinesLimit = this.configuration.LogLinesLimit;
        }

        this.settingsPopupWasOpen = settingsPopup;

        if (this.DrawToggleButtonWithTooltip("show_settings", "Show settings", FontAwesomeIcon.List, ref settingsPopup))
            ImGui.OpenPopup("##console_settings"u8);

        ImGui.SameLine();

        if (this.DrawToggleButtonWithTooltip(
                "show_filters",
                "Show filter toolbar",
                FontAwesomeIcon.Search,
                ref this.showFilterToolbar))
        {
            this.showFilterToolbar = !this.showFilterToolbar;
        }

        ImGui.SameLine();

        if (this.DrawToggleButtonWithTooltip(
                "show_uncaught_exceptions",
                "Show uncaught exception while filtering",
                FontAwesomeIcon.Bug,
                ref this.filterShowUncaughtExceptions))
        {
            this.filterShowUncaughtExceptions = !this.filterShowUncaughtExceptions;
            this.filterChanged = true;
        }

        ImGui.SameLine();

        if (ImGuiComponents.IconButton("clear_log", FontAwesomeIcon.Trash))
        {
            this.QueueClear();
        }

        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Clear Log"u8);

        ImGui.SameLine();

        if (this.DrawToggleButtonWithTooltip(
                "copy_mode",
                "Enable Copy Mode\nRight-click to copy entire log",
                FontAwesomeIcon.Copy,
                ref this.copyMode))
        {
            this.copyMode = !this.copyMode;

            if (!this.copyMode)
            {
                foreach (var entry in this.logs.Filtered)
                {
                    entry.SelectedForCopy = false;
                }
            }
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            this.CopyFilteredLogEntries(false);

        ImGui.SameLine();
        if (this.killGameArmed)
        {
            if (ImGuiComponents.IconButton(FontAwesomeIcon.ExclamationTriangle))
                Process.GetCurrentProcess().Kill();
        }
        else
        {
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Stop))
                this.killGameArmed = true;
        }

        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Kill game"u8);

        ImGui.SameLine();

        var inputWidth = 200.0f * ImGuiHelpers.GlobalScale;
        var nextCursorPosX = ImGui.GetContentRegionMax().X - (2 * inputWidth) - ImGui.GetStyle().ItemSpacing.X;
        var breakInputLines = nextCursorPosX < 0;
        if (ImGui.GetCursorPosX() > nextCursorPosX)
        {
            ImGui.NewLine();
            inputWidth = ImGui.GetWindowWidth() - (ImGui.GetStyle().WindowPadding.X * 2);

            if (!breakInputLines)
                inputWidth = (inputWidth - ImGui.GetStyle().ItemSpacing.X) / 2;
        }
        else
        {
            ImGui.SetCursorPosX(nextCursorPosX);
        }

        ImGui.PushItemWidth(inputWidth);
        if (ImGui.InputTextWithHint(
                "##textHighlight"u8,
                "regex highlight"u8,
                ref this.textHighlight,
                2048,
                ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll)
            || ImGui.IsItemDeactivatedAfterEdit())
        {
            this.compiledLogHighlight = null;
            this.exceptionLogHighlight = null;
            try
            {
                this.compiledLogHighlight = ConsoleLog.Compile(this.textHighlight);
            }
            catch (Exception e)
            {
                this.exceptionLogHighlight = e;
            }
        }

        if (!breakInputLines)
            ImGui.SameLine();

        ImGui.PushItemWidth(inputWidth);
        if (ImGui.InputTextWithHint(
                "##textFilter"u8,
                "regex global filter"u8,
                ref this.textFilter,
                2048,
                ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll)
            || ImGui.IsItemDeactivatedAfterEdit())
        {
            this.RecompileLogFilter();
        }
    }

    private void RecompileLogFilter()
    {
        this.compiledLogFilter = null;
        this.exceptionLogFilter = null;
        try
        {
            this.compiledLogFilter = ConsoleLog.Compile(this.textFilter);

            this.QueueRefilter();
        }
        catch (Exception e)
        {
            this.exceptionLogFilter = e;
            this.filterChanged = true;
        }
    }

    private void DrawSettingsPopup()
    {
        if (ImGui.Checkbox("Open at startup"u8, ref this.autoOpen))
        {
            this.configuration.LogOpenAtStartup = this.autoOpen;
            this.configuration.QueueSave();
        }

        if (ImGui.Checkbox("Auto-scroll"u8, ref this.autoScroll))
        {
            this.configuration.LogAutoScroll = this.autoScroll;
            this.configuration.QueueSave();
        }

        ImGui.Text("Logs buffer"u8);
        ImGui.SliderInt("lines"u8, ref this.logLinesLimit, LogLinesMinimum, LogLinesMaximum);
        if (ImGui.Button("Apply"u8))
        {
            this.logLinesLimit = Math.Max(LogLinesMinimum, this.logLinesLimit);

            this.configuration.LogLinesLimit = this.logLinesLimit;
            this.configuration.QueueSave();

            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawFilterToolbar()
    {
        if (!this.showFilterToolbar) return;

        PluginFilterEntry? removalEntry = null;
        using var table = ImRaii.Table(
            "plugin_filter_entries"u8,
            4,
            ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV);
        if (!table) return;

        ImGui.TableSetupColumn("##remove_button"u8, ImGuiTableColumnFlags.WidthFixed, 25.0f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("##source_name"u8, ImGuiTableColumnFlags.WidthFixed, 150.0f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("##log_level"u8, ImGuiTableColumnFlags.WidthFixed, 150.0f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("##filter_text"u8, ImGuiTableColumnFlags.WidthStretch);

        ImGui.TableNextColumn();
        if (ImGuiComponents.IconButton("add_entry", FontAwesomeIcon.Plus))
        {
            if (this.pluginFilters.All(entry => entry.Source != this.selectedSource))
            {
                this.pluginFilters.Add(
                    new PluginFilterEntry
                    {
                        Source = this.selectedSource,
                        Filter = string.Empty,
                        Level = LogEventLevel.Debug,
                    });
            }

            this.QueueRefilter();
        }

        ImGui.TableNextColumn();
        ImGui.PushItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.BeginCombo("##Sources"u8, this.selectedSource, ImGuiComboFlags.HeightLarge))
        {
            var sourceNames = Service<PluginManager>.Get().InstalledPlugins
                                                    .Select(p => p.Manifest.InternalName)
                                                    .OrderBy(s => s)
                                                    .Prepend("DalamudInternal")
                                                    .Where(
                                                        name => this.pluginFilter is "" || new FuzzyMatcher(
                                                                    this.pluginFilter.ToLowerInvariant(),
                                                                    MatchMode.Fuzzy).Matches(name.ToLowerInvariant()) !=
                                                                0)
                                                    .ToList();

            ImGui.PushItemWidth(ImGui.GetContentRegionAvail().X);
            ImGui.InputTextWithHint("##PluginSearchFilter"u8, "Filter Plugin List"u8, ref this.pluginFilter, 2048);
            ImGui.Separator();

            if (sourceNames.Count == 0)
            {
                ImGui.TextColored(ImGuiColors.AttentionForeground, "No Results"u8);
            }

            foreach (var selectable in sourceNames)
            {
                if (ImGui.Selectable(selectable, this.selectedSource == selectable))
                {
                    this.selectedSource = selectable;
                }
            }

            ImGui.EndCombo();
        }

        ImGui.TableNextColumn();
        ImGui.TableNextColumn();

        foreach (var entry in this.pluginFilters)
        {
            ImGui.PushID(entry.Source);

            ImGui.TableNextColumn();
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Trash))
            {
                removalEntry = entry;
            }

            ImGui.TableNextColumn();
            ImGui.Text(entry.Source);

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            if (ImGui.BeginCombo("##levels"u8, $"{entry.Level}+"))
            {
                foreach (var value in Enum.GetValues<LogEventLevel>())
                {
                    if (ImGui.Selectable(value.ToString(), value == entry.Level))
                    {
                        entry.Level = value;
                        this.QueueRefilter();
                    }
                }

                ImGui.EndCombo();
            }

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            var entryFilter = entry.Filter;
            if (ImGui.InputTextWithHint(
                    "##filter"u8,
                    $"{entry.Source} regex filter",
                    ref entryFilter,
                    2048,
                    ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll)
                || ImGui.IsItemDeactivatedAfterEdit())
            {
                entry.Filter = entryFilter;
                if (entry.FilterException is null)
                    this.QueueRefilter();
                else
                    this.filterChanged = true;
            }

            ImGui.PopID();
        }

        if (removalEntry is { } toRemove)
        {
            this.pluginFilters.Remove(toRemove);
            this.QueueRefilter();
        }
    }

    private void ProcessCommand()
    {
        try
        {
            if (string.IsNullOrEmpty(this.commandText))
                return;

            this.historyPos = -1;

            if (this.commandText != this.configuration.LogCommandHistory.LastOrDefault())
                this.configuration.LogCommandHistory.Add(this.commandText);

            if (this.configuration.LogCommandHistory.Count > HistorySize)
                this.configuration.LogCommandHistory.RemoveAt(0);

            this.configuration.QueueSave();

            this.lastCmdSuccess = Service<ConsoleManager>.Get().ProcessCommand(this.commandText);
            this.commandText = string.Empty;

            // TODO: Force scroll to bottom
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during command dispatch");
            this.lastCmdSuccess = false;
        }
    }

    private int CommandInputCallback(ref ImGuiInputTextCallbackData data)
    {
        switch (data.EventFlag)
        {
            case ImGuiInputTextFlags.CallbackEdit:
                this.completionZipText = null;
                this.completionTabIdx = 0;
                break;

            case ImGuiInputTextFlags.CallbackCompletion:
                var text = Encoding.UTF8.GetString(data.BufTextSpan);

                var words = text.Split();

                // We can't do any completion for parameters at the moment since it just calls into CommandHandler
                if (words.Length > 1)
                    return 0;

                var wordToComplete = words[0];
                if (wordToComplete.IsNullOrWhitespace())
                    return 0;

                if (this.completionZipText is not null)
                    wordToComplete = this.completionZipText;

                // TODO: Improve this, add partial completion, arguments, description, etc.
                // https://github.com/ocornut/imgui/blob/master/imgui_demo.cpp#L6443-L6484
                var candidates = Service<ConsoleManager>.Get().Entries
                                                        .Where(x => x.Key.StartsWith(wordToComplete))
                                                        .Select(x => x.Key);

                candidates = candidates.Union(
                    Service<CommandManager>.Get().Commands
                                           .Where(x => x.Key.StartsWith(wordToComplete)).Select(x => x.Key))
                                       .ToArray();

                if (candidates.Any())
                {
                    string? toComplete = null;
                    if (this.completionZipText == null)
                    {
                        // Find the "common" prefix of all matches
                        toComplete = candidates.Aggregate(
                            (prefix, candidate) => string.Concat(prefix.Zip(candidate, (a, b) => a == b ? a : '\0')));

                        this.completionZipText = toComplete;
                    }
                    else
                    {
                        toComplete = candidates.ElementAt(this.completionTabIdx);
                        this.completionTabIdx = (this.completionTabIdx + 1) % candidates.Count();
                    }

                    if (toComplete != null)
                    {
                        data.DeleteChars(0, data.BufTextLen);
                        data.InsertChars(0, toComplete);
                    }
                }

                break;

            case ImGuiInputTextFlags.CallbackHistory:
                var prevPos = this.historyPos;

                if (data.EventKey == ImGuiKey.UpArrow)
                {
                    if (this.historyPos == -1)
                        this.historyPos = this.configuration.LogCommandHistory.Count - 1;
                    else if (this.historyPos > 0)
                        this.historyPos--;
                }
                else if (data.EventKey == ImGuiKey.DownArrow)
                {
                    if (this.historyPos != -1)
                    {
                        if (++this.historyPos >= this.configuration.LogCommandHistory.Count)
                        {
                            this.historyPos = -1;
                        }
                    }
                }

                if (prevPos != this.historyPos)
                {
                    var historyStr = this.historyPos >= 0 ? this.configuration.LogCommandHistory[this.historyPos] : string.Empty;

                    data.DeleteChars(0, data.BufTextLen);
                    data.InsertChars(0, historyStr);
                }

                break;
        }

        return 0;
    }

    /// <summary>Queues clearing the window of all log entries, before next call to <see cref="Draw"/>.</summary>
    private void QueueClear() => this.pendingClearLog = true;

    /// <summary>Requests a replacement view on the next framework update.</summary>
    private void QueueRefilter() => this.pendingRefilter = true;

    private bool DrawToggleButtonWithTooltip(
        string buttonId, string tooltip, FontAwesomeIcon icon, ref bool enabledState)
    {
        var result = false;

        var buttonEnabled = enabledState;
        if (buttonEnabled) ImGui.PushStyleColor(ImGuiCol.Button, ImGuiColors.SuccessBackground with { W = 0.25f });
        if (ImGuiComponents.IconButton(buttonId, icon))
        {
            result = true;
        }

        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);

        if (buttonEnabled) ImGui.PopStyleColor();

        return result;
    }

    private void OnDalamudConfigurationSaved(DalamudConfiguration dalamudConfiguration)
    {
        this.logLinesLimit = dalamudConfiguration.LogLinesLimit;
        var limit = Math.Max(LogLinesMinimum, this.logLinesLimit);
        if (limit != this.logs.Raw.Size)
        {
            this.copyStart = -1;
            this.logs.Resize(limit);
        }
    }

    private unsafe void DrawHighlighted(
        ReadOnlySpan<char> line,
        MatchCollection matches,
        uint col,
        uint highlightCol)
    {
        var screenPos = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList().Handle;
        var font = ImGui.GetFont();
        var size = ImGui.GetFontSize();
        var scale = size / font.FontSize;
        var hotData = font.IndexedHotDataWrapped();
        var lookup = font.IndexLookupWrapped();
        var kern = (ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.NoKerning) == 0;
        var lastc = '\0';
        // Draw each plain prefix and its match together, then the remaining suffix.
        var position = 0;
        for (var i = 0; i <= matches.Count; i++)
        {
            var match = i < matches.Count ? matches[i] : null;
            var start = match?.Index ?? line.Length;
            var end = start + (match?.Length ?? 0);
            for (; position < end; position++)
            {
                var currc = line[position];
                if (currc >= lookup.Length || lookup[currc] == ushort.MaxValue)
                    currc = (char)font.FallbackChar;

                if (kern)
                    screenPos.X += scale * ImGui.GetFont().GetDistanceAdjustmentForPair(lastc, currc);
                font.RenderChar(drawList, size, screenPos, position >= start ? highlightCol : col, currc);

                screenPos.X += scale * hotData[currc].AdvanceX;
                lastc = currc;
            }
        }

        ImGui.Dummy(screenPos - ImGui.GetCursorScreenPos());
    }

    /// <summary>One history row with its original filter decision and copy selection.</summary>
    internal sealed class LogEntry(ConsoleLog.Line data, bool matched)
    {
        /// <summary>Gets the row shared with the filter worker.</summary>
        public ConsoleLog.Line Data { get; } = data;

        /// <summary>Gets a value indicating whether the row passed the filter on arrival.</summary>
        public bool Matched { get; } = matched;

        /// <summary>Gets the message text without the line break.</summary>
        public string Line => this.Data.Text;

        /// <summary>Gets the event's severity.</summary>
        public LogEventLevel Level => this.Data.Level;

        /// <summary>Gets a value indicating whether this row continues a preceding row of the same event.</summary>
        public bool IsMultiline => this.Data.IsMultiline;

        /// <summary>Gets or sets a value indicating whether to include this row when copying.</summary>
        public bool SelectedForCopy { get; set; }

        /// <summary>Gets the event time formatted for the console.</summary>
        public string TimestampString => this.Data.Timestamp.ToString("HH:mm:ss.fff");

        /// <inheritdoc/>
        public override string ToString() =>
            this.IsMultiline
                ? $"\t{this.Line}"
                : $"{this.TimestampString} | {GetTextForLogEventLevel(this.Level)} | {this.Line}";
    }

    /// <summary>Cache highlights for the current and previous visible rows only.</summary>
    internal sealed class HighlightCache
    {
        private Dictionary<LogEntry, MatchCollection> previous = [];
        private Dictionary<LogEntry, MatchCollection> visible = [];
        private Regex? pattern;

        /// <summary>Gets the expression that timed out and disabled highlighting, if any.</summary>
        internal string? TimedOutPattern { get; private set; }

        /// <summary>Discards both frames' matches and clears the timeout.</summary>
        internal void Clear()
        {
            this.pattern = null;
            this.TimedOutPattern = null;
            this.previous.Clear();
            this.visible.Clear();
        }

        /// <summary>Retains the previous frame's matches while the expression stays the same.</summary>
        /// <param name="regex">The current highlight expression, or null to disable highlighting.</param>
        internal void BeginFrame(Regex? regex)
        {
            // Each edit creates a new regex. Its identity is the highlight revision.
            if (this.pattern != regex)
            {
                this.Clear();
                this.pattern = regex;
            }

            (this.previous, this.visible) = (this.visible, this.previous);
            this.visible.Clear();
        }

        /// <summary>Reuses or evaluates the matches for a visible row.</summary>
        /// <param name="entry">The row being drawn.</param>
        /// <returns>The matches, or null if highlighting is disabled or timed out.</returns>
        internal MatchCollection? Get(LogEntry entry)
        {
            if (this.pattern == null || this.TimedOutPattern != null)
                return null;

            if (this.visible.TryGetValue(entry, out var matches))
                return matches;

            if (!this.previous.TryGetValue(entry, out matches))
            {
                try
                {
                    matches = this.pattern.Matches(entry.Line);
                    // Matches is lazy. Resolve it under the timeout handler before drawing.
                    _ = matches.Count;
                }
                catch (RegexMatchTimeoutException ex)
                {
                    this.TimedOutPattern = ex.Pattern;
                    return null;
                }
            }

            this.visible.Add(entry, matches);
            return matches;
        }
    }

    private class PluginFilterEntry
    {
        private string filter = string.Empty;

        public string Source { get; init; } = string.Empty;

        public string Filter
        {
            get => this.filter;
            set
            {
                this.filter = value;
                this.FilterRegex = null;
                this.FilterException = null;
                if (value == string.Empty)
                    return;

                try
                {
                    this.FilterRegex = ConsoleLog.Compile(value);
                }
                catch (Exception e)
                {
                    this.FilterException = e;
                }
            }
        }

        public LogEventLevel Level { get; set; }

        public Regex? FilterRegex { get; private set; }

        public Exception? FilterException { get; private set; }
    }
}
