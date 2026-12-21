using System.Collections.Generic;

using Dalamud.Plugin.Internal.Types;
using Dalamud.Utility;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>Filters one published changelog list in its existing date order.</summary>
internal sealed class ChangelogFilter
{
    private readonly IReadOnlyList<IChangelogEntry> source;
    private readonly (string Query, bool Dalamud, bool Plugins) selection;
    private readonly Dictionary<LocalPlugin, (string Title, bool Matched)>? pluginTitles;

    private ChangelogFilter(IReadOnlyList<IChangelogEntry> source, string query, bool displayDalamud, bool displayPlugins)
    {
        this.source = source;
        this.selection = (query, displayDalamud, displayPlugins);
        var search = !string.IsNullOrWhiteSpace(query);
        if (!search && displayDalamud && displayPlugins)
        {
            this.Matches = source;
            return;
        }

        var matcher = search ? new FuzzyMatcher(query.ToLowerInvariant(), MatchMode.FuzzyParts) : default;
        var matches = new List<IChangelogEntry>();
        bool? coreMatched = null;
        foreach (var entry in source)
        {
            if (entry is PluginChangelogEntry plugin && displayPlugins)
            {
                if (!search)
                {
                    matches.Add(entry);
                    continue;
                }

                // Every version of a plugin reads the same live name from its manifest.
                this.pluginTitles ??= new(ReferenceEqualityComparer.Instance);
                if (!this.pluginTitles.TryGetValue(plugin.Plugin, out var result))
                {
                    var title = plugin.Title;
                    result = (title, matcher.Matches(title.ToLowerInvariant()) > 0);
                    this.pluginTitles.Add(plugin.Plugin, result);
                }

                if (result.Matched)
                    matches.Add(entry);
            }
            else if (entry is DalamudChangelogEntry && displayDalamud)
            {
                // All core releases have the same constant title.
                coreMatched ??= !search || matcher.Matches(entry.Title.ToLowerInvariant()) > 0;
                if (coreMatched.Value)
                    matches.Add(entry);
            }
        }

        this.Matches = matches;
    }

    /// <summary>Gets matching entries in publication order.</summary>
    internal IReadOnlyList<IChangelogEntry> Matches { get; }

    /// <summary>Reuses the result while the list, selection and searchable titles are unchanged.</summary>
    /// <param name="current">The previous result, if any.</param>
    /// <param name="source">The list published by the changelog manager.</param>
    /// <param name="query">The installer search text.</param>
    /// <param name="displayDalamud">Whether to include core releases.</param>
    /// <param name="displayPlugins">Whether to include plugin releases.</param>
    /// <returns>The current filter result.</returns>
    internal static ChangelogFilter GetOrCreate(
        ChangelogFilter? current, IReadOnlyList<IChangelogEntry> source, string query, bool displayDalamud, bool displayPlugins)
        => current != null && ReferenceEquals(current.source, source) &&
           current.selection == (query, displayDalamud, displayPlugins) && current.TitlesUnchanged()
               ? current
               : new(source, query, displayDalamud, displayPlugins);

    private bool TitlesUnchanged()
    {
        if (this.pluginTitles != null)
        {
            foreach (var (plugin, result) in this.pluginTitles)
            {
                if (plugin.Manifest.Name != result.Title)
                    return false;
            }
        }

        return true;
    }
}
