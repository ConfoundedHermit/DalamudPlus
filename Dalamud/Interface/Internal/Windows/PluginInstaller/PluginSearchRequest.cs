using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Utility;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>One search over copied fields in the two catalogs' input order.</summary>
internal sealed record PluginSearchRequest(
    string Query, PluginInstallerWindow.PluginSortKind Sort, CultureInfo Culture, PluginSearchRequest.Fields[] Available,
    PluginSearchRequest.Fields[] Installed, IReadOnlyDictionary<PluginSearchRequest.Fields, int>? PreviousScores)
{
    internal Result Calculate(CancellationToken token)
    {
        var matcher = new FuzzyMatcher(this.Query.ToLowerInvariant(), MatchMode.FuzzyParts);
        var scores = new Dictionary<Fields, int>(this.Available.Length + this.Installed.Length);
        var comparer = this.Sort == PluginInstallerWindow.PluginSortKind.SearchScore ? StringComparer.Create(this.Culture, false) : null;
        var available = this.Search(this.Available, matcher, scores, comparer, token);
        var installed = this.Search(this.Installed, matcher, scores, comparer, token);
        token.ThrowIfCancellationRequested();
        return new(available, installed, scores);
    }

    private Rows Search(Fields[] fields, FuzzyMatcher matcher, Dictionary<Fields, int> scores, StringComparer? comparer, CancellationToken token)
    {
        foreach (var entry in fields)
        {
            token.ThrowIfCancellationRequested();
            if (!scores.ContainsKey(entry))
                scores.Add(entry, this.PreviousScores?.TryGetValue(entry, out var score) == true ? score : entry.Score(matcher));
        }

        int[]? order = null;
        if (comparer != null)
        {
            token.ThrowIfCancellationRequested();
            // LINQ's stable sort keeps the incoming position for equal scores and names.
            order = Enumerable.Range(0, fields.Length)
                              .OrderByDescending(i => scores[fields[i]])
                              .ThenBy(i => fields[i].Name, comparer).ToArray();
        }

        // Category positions refer to the output order, including any intervening misses.
        var matches = new List<int>();
        var filter = !string.IsNullOrWhiteSpace(this.Query);
        for (var i = 0; i < fields.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!filter || scores[fields[order?[i] ?? i]] > 0)
                matches.Add(i);
        }

        return new(order, matches);
    }

    internal sealed record Result(Rows Available, Rows Installed, Dictionary<Fields, int> Scores);

    internal sealed record Rows(int[]? Order, List<int> Matches);

    internal sealed class Fields
    {
        private readonly string internalName;
        private readonly string? author;
        private readonly string? punchline;
        private readonly string[] tags;
        private readonly string normalizedName;
        private readonly string normalizedInternalName;
        private readonly string normalizedAuthor;
        private readonly string normalizedPunchline;
        private readonly string[] normalizedTags;

        internal Fields(IPluginManifest manifest)
        {
            this.Name = manifest.Name;
            this.internalName = manifest.InternalName;
            this.author = manifest.Author;
            this.punchline = manifest.Punchline;
            this.tags = manifest.Tags?.ToArray() ?? [];
            this.normalizedName = Normalize(this.Name);
            this.normalizedInternalName = Normalize(this.internalName);
            this.normalizedAuthor = Normalize(this.author);
            this.normalizedPunchline = Normalize(this.punchline);
            this.normalizedTags = Array.ConvertAll(this.tags, Normalize);
        }

        internal string Name { get; }

        internal bool IsCurrent(IPluginManifest current) =>
            this.Name == current.Name && this.internalName == current.InternalName &&
            this.author == current.Author && this.punchline == current.Punchline &&
            CollectionsMarshal.AsSpan(current.Tags).SequenceEqual(this.tags);

        internal int Score(FuzzyMatcher matcher)
        {
            var score = Math.Max(0, matcher.Matches(this.normalizedName) * 110);
            score = Math.Max(score, matcher.Matches(this.normalizedInternalName) * 105);
            score = Math.Max(score, matcher.Matches(this.normalizedAuthor) * 100);
            score = Math.Max(score, matcher.Matches(this.normalizedPunchline) * 100);
            return Math.Max(score, matcher.MatchesAny(this.normalizedTags) * 100);
        }

        private static string Normalize(string? value) => value?.ToLowerInvariant() ?? string.Empty;
    }
}
