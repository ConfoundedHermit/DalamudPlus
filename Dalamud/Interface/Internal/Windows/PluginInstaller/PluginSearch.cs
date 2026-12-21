using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Utility;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>Shares one query's scores between the installer's sort, highlights and row filters.</summary>
internal sealed class PluginSearch
{
    // Development plugins can replace their manifest without a catalog notification.
    private readonly ConditionalWeakTable<IPluginManifest, Entry> entries = new();
    private string query = string.Empty;
    private long revision;
    private int pendingScores;

    /// <summary>Gets a value indicating whether the query excludes nonmatching rows.</summary>
    internal bool IsFiltering { get; private set; }

    /// <summary>Releases the normalized fields and scores when the installer is disposed.</summary>
    internal void Clear()
    {
        this.entries.Clear();
        this.pendingScores = 0;
        this.SetQuery(string.Empty);
    }

    /// <summary>Invalidates scores on a query change while keeping the normalized fields.</summary>
    /// <param name="text">The search box contents.</param>
    internal void SetQuery(string text)
    {
        var normalized = text.ToLowerInvariant();
        if (this.query == normalized)
            return;

        this.query = normalized;
        this.IsFiltering = !string.IsNullOrWhiteSpace(text);
        this.pendingScores = 0;
        this.revision++;
    }

    /// <summary>Scores new or changed manifests with a single matcher for the pass.</summary>
    /// <typeparam name="T">The catalog row type.</typeparam>
    /// <param name="rows">Available or installed rows.</param>
    /// <param name="getManifest">The searchable manifest for a row.</param>
    /// <returns>The number of scores computed since the previous refresh, including late reloads.</returns>
    internal int Refresh<T>(List<T> rows, Func<T, IPluginManifest> getManifest)
    {
        var count = 0;
        FuzzyMatcher matcher = default;
        foreach (var row in rows)
        {
            var manifest = getManifest(row);
            if (!this.entries.TryGetValue(manifest, out var entry) || !entry.IsCurrent(manifest))
            {
                entry = new Entry(manifest);
                this.entries.AddOrUpdate(manifest, entry);
            }

            if (entry.Revision == this.revision)
                continue;

            if (count == 0)
                matcher = new FuzzyMatcher(this.query, MatchMode.FuzzyParts);

            entry.UpdateScore(matcher, this.revision);
            count++;
        }

        count += this.pendingScores;
        this.pendingScores = 0;
        return count;
    }

    /// <summary>Checks the current filter after refreshing the catalog.</summary>
    /// <param name="manifest">The manifest to display.</param>
    /// <returns>True for a blank search or a positive score.</returns>
    internal bool Matches(IPluginManifest manifest) => !this.IsFiltering || this.GetScore(manifest) > 0;

    /// <summary>Sorts by descending score and original name, preserving input order for ties.</summary>
    /// <typeparam name="T">The catalog row type.</typeparam>
    /// <param name="rows">All rows, including nonmatches.</param>
    /// <param name="getManifest">The searchable manifest for a row.</param>
    /// <returns>The sorted catalog before pinning.</returns>
    internal List<T> OrderByScore<T>(List<T> rows, Func<T, IPluginManifest> getManifest) =>
        rows.OrderByDescending(row => this.GetScore(getManifest(row))).ThenBy(row => getManifest(row).Name).ToList();

    /// <summary>Gets the sort key for a refreshed manifest.</summary>
    /// <param name="manifest">The manifest to sort.</param>
    /// <returns>The highest weighted match, or zero for a miss.</returns>
    internal int GetScore(IPluginManifest manifest)
    {
        if (this.entries.TryGetValue(manifest, out var entry) && entry.Revision == this.revision)
            return entry.Score;

        // A development plugin may have reloaded between refresh and display. Reuse its
        // score immediately and let the next refresh update the sort order.
        entry = new Entry(manifest);
        entry.UpdateScore(new FuzzyMatcher(this.query, MatchMode.FuzzyParts), this.revision);
        this.entries.AddOrUpdate(manifest, entry);
        this.pendingScores++;
        return entry.Score;
    }

    private sealed class Entry
    {
        private readonly string name;
        private readonly string internalName;
        private readonly string? author;
        private readonly string? punchline;
        private readonly string[] tags;
        private readonly string normalizedName;
        private readonly string normalizedInternalName;
        private readonly string normalizedAuthor;
        private readonly string normalizedPunchline;
        private readonly string[] normalizedTags;

        public Entry(IPluginManifest manifest)
        {
            this.name = manifest.Name;
            this.internalName = manifest.InternalName;
            this.author = manifest.Author;
            this.punchline = manifest.Punchline;
            this.tags = manifest.Tags?.ToArray() ?? [];
            this.normalizedName = Normalize(this.name);
            this.normalizedInternalName = Normalize(this.internalName);
            this.normalizedAuthor = Normalize(this.author);
            this.normalizedPunchline = Normalize(this.punchline);
            this.normalizedTags = Array.ConvertAll(this.tags, Normalize);
        }

        public long Revision { get; private set; } = -1;

        public int Score { get; private set; }

        public bool IsCurrent(IPluginManifest current) =>
            this.name == current.Name && this.internalName == current.InternalName &&
            this.author == current.Author && this.punchline == current.Punchline &&
            CollectionsMarshal.AsSpan(current.Tags).SequenceEqual(this.tags);

        public void UpdateScore(FuzzyMatcher matcher, long revision)
        {
            var score = Math.Max(0, matcher.Matches(this.normalizedName) * 110);
            score = Math.Max(score, matcher.Matches(this.normalizedInternalName) * 105);
            score = Math.Max(score, matcher.Matches(this.normalizedAuthor) * 100);
            score = Math.Max(score, matcher.Matches(this.normalizedPunchline) * 100);
            this.Score = Math.Max(score, matcher.MatchesAny(this.normalizedTags) * 100);
            this.Revision = revision;
        }

        private static string Normalize(string? value) => value?.ToLowerInvariant() ?? string.Empty;
    }
}
