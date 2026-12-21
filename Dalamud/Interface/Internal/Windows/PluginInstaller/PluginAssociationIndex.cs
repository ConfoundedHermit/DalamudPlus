using System.Collections.Generic;
using System.Linq;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>Matches installer rows in catalog order using the keys supplied for each entry.</summary>
/// <typeparam name="TLocal">Installed plugin identity.</typeparam>
/// <typeparam name="TRemote">Available manifest identity.</typeparam>
/// <typeparam name="TUpdate">Available update identity.</typeparam>
internal sealed class PluginAssociationIndex<TLocal, TRemote, TUpdate>
    where TLocal : class
    where TRemote : class
    where TUpdate : class
{
    private readonly Dictionary<(string? InternalName, bool MatchSource, string? SourceUrl), TLocal> locals = [];
    private readonly Dictionary<(string? InternalName, string? RepoUrl), TRemote> remotes = [];
    private readonly Dictionary<TLocal, TUpdate> updates = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string?> testing = new(StringComparer.Ordinal);
    private readonly HashSet<string?> feedback = new(StringComparer.Ordinal);
    private readonly HashSet<TLocal> consumed = new(ReferenceEqualityComparer.Instance);

    /// <summary>Replaces all associations after sorting and pinning the lists.</summary>
    /// <param name="installed">Local identities and installation sources in display order.</param>
    /// <param name="available">Remote identities, project URLs and capabilities in display order.</param>
    /// <param name="updates">Updates in the order supplied by the plugin manager.</param>
    internal void Rebuild(
        IEnumerable<(TLocal Plugin, string? InternalName, string? InstalledFromUrl, bool IsDev)> installed,
        IEnumerable<(TRemote Manifest, string? InternalName, string? RepoUrl, bool IsAvailableForTesting, bool AcceptsFeedback)> available,
        IEnumerable<(TLocal Plugin, TUpdate Update)> updates)
    {
        this.consumed.Clear();
        this.locals.Clear();
        this.remotes.Clear();
        this.testing.Clear();
        this.feedback.Clear();
        this.updates.Clear();

        foreach (var (plugin, name, source, isDev) in installed)
        {
            if (isDev)
                continue;

            // An official manifest accepts any source. A third-party manifest must match even a null source exactly.
            this.locals.TryAdd((name, false, null), plugin);
            this.locals.TryAdd((name, true, source), plugin);
        }

        foreach (var (manifest, name, repoUrl, hasTesting, acceptsFeedback) in available)
        {
            this.remotes.TryAdd((name, repoUrl), manifest);

            // Any repository with this name can supply the testing and feedback flags.
            if (hasTesting)
                this.testing.Add(name);
            if (acceptsFeedback)
                this.feedback.Add(name);
        }

        foreach (var (plugin, update) in updates)
            this.updates.TryAdd(plugin, update);
    }

    /// <summary>Pairs category entries with locals, then appends the remaining locals in display order.</summary>
    /// <param name="category">Remote entries that passed search and category selection.</param>
    /// <param name="installed">All installed plugins in display order.</param>
    /// <param name="isFiltered">Whether search excludes a leftover local.</param>
    /// <returns>The rows before applying visibility filters.</returns>
    internal List<(TRemote? RemoteManifest, TLocal? LocalPlugin)> ProjectAvailable(
        IEnumerable<(TRemote Manifest, string? InternalName, bool IsThirdParty, string? PluginMasterUrl)> category,
        IReadOnlyList<TLocal> installed,
        Func<TLocal, bool> isFiltered)
    {
        category.TryGetNonEnumeratedCount(out var categoryCount);
        var rows = new List<(TRemote?, TLocal?)>(categoryCount + installed.Count);
        this.consumed.Clear();
        foreach (var (manifest, name, isThirdParty, source) in category)
        {
            var plugin = this.locals.GetValueOrDefault((name, isThirdParty, isThirdParty ? source : null));
            rows.Add((manifest, plugin));

            // Duplicate manifests can all match the same first local.
            if (plugin != null)
                this.consumed.Add(plugin);
        }

        foreach (var plugin in installed)
        {
            if (!this.consumed.Contains(plugin) && !isFiltered(plugin))
                rows.Add((null, plugin));
        }

        return rows;
    }

    /// <summary>Finds the installed tab's first remote with the same name and project URL.</summary>
    /// <param name="internalName">The installed plugin name.</param>
    /// <param name="repoUrl">The project URL on the local manifest.</param>
    /// <returns>The matching manifest, if any.</returns>
    internal TRemote? FindRemote(string? internalName, string? repoUrl) =>
        this.remotes.GetValueOrDefault((internalName, repoUrl));

    /// <summary>Finds the first update for this installation.</summary>
    /// <param name="plugin">The installed plugin instance.</param>
    /// <returns>The matching update, if any.</returns>
    internal TUpdate? FindUpdate(TLocal plugin) => this.updates.GetValueOrDefault(plugin);

    /// <summary>Checks all repositories for a testing version.</summary>
    /// <param name="internalName">The installed plugin name.</param>
    /// <returns>Whether a testing version is available.</returns>
    internal bool HasTesting(string? internalName) => this.testing.Contains(internalName);

    /// <summary>Checks all repositories for feedback support.</summary>
    /// <param name="internalName">The installed plugin name.</param>
    /// <returns>Whether any matching manifest accepts feedback.</returns>
    internal bool AcceptsFeedback(string? internalName) => this.feedback.Contains(internalName);
}
