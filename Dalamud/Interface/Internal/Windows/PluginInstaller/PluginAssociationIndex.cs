using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using static Dalamud.Interface.Internal.Windows.PluginInstaller.PluginAssociationTables;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>Owns the live row mapping under the installer's list lock.</summary>
/// <typeparam name="TLocal">Installed plugin identity.</typeparam>
/// <typeparam name="TRemote">Available manifest identity.</typeparam>
/// <typeparam name="TUpdate">Available update identity.</typeparam>
internal sealed class PluginAssociationIndex<TLocal, TRemote, TUpdate>(
    Func<TLocal, Local> localKey,
    Func<TRemote, Remote> remoteKey,
    Func<TUpdate, TLocal> updatePlugin,
    Func<Action, Task>? run = null) : IDisposable
    where TLocal : class
    where TRemote : class
    where TUpdate : class
{
    private readonly Dictionary<TLocal, int> installedIds = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TLocal> consumed = new(ReferenceEqualityComparer.Instance);
    private IReadOnlyList<TLocal> installed = [];
    private IReadOnlyList<TRemote> available = [];
    private IReadOnlyList<TUpdate> updates = [];
    private Keys? keys;
    private PluginAssociationTables? tables;
    private Task<PluginAssociationTables?>? pending;
    private CancellationTokenSource? cancellation;
    private bool disposed;

    /// <summary>Gets a value indicating whether a catalog is available for lookups.</summary>
    internal bool HasCatalog => this.keys != null;

    /// <summary>Gets the task occupying the index worker slot, if any.</summary>
    internal Task? Pending => this.pending;

    /// <summary>Gets the number of lookup passes made by the active index.</summary>
    internal int LookupPasses => this.tables?.LookupPasses ?? 0;

    /// <inheritdoc/>
    public void Dispose()
    {
        this.disposed = true;
        this.Close();
        this.pending = null;
    }

    /// <summary>Cancels indexing and releases the current catalog and its mappings.</summary>
    internal void Close()
    {
        this.cancellation?.Cancel();
        this.cancellation?.Dispose();
        this.cancellation = null;
        if (this.pending is { IsCompleted: true })
            this.pending = null;

        this.keys = null;
        this.tables = null;
        this.installed = [];
        this.available = [];
        this.updates = [];
        this.installedIds.Clear();
        this.consumed.Clear();
    }

    /// <summary>Captures a new revision after sorting and pinning, including same-size replacements.</summary>
    /// <param name="installed">Installed plugins in display order.</param>
    /// <param name="available">Available manifests in display order.</param>
    /// <param name="updates">Updates in lookup priority order.</param>
    internal void Replace(IReadOnlyList<TLocal> installed, IReadOnlyList<TRemote> available, IReadOnlyList<TUpdate> updates)
    {
        if (this.disposed)
            return;

        this.Close();
        var locals = new Local[installed.Count];
        var remotes = new Remote[available.Count];
        var updateIds = new int[updates.Count];
        if (updates.Count != 0)
            this.installedIds.EnsureCapacity(installed.Count);

        for (var i = 0; i < locals.Length; i++)
        {
            var plugin = installed[i];
            locals[i] = localKey(plugin);
            if (updates.Count != 0)
                this.installedIds.TryAdd(plugin, i);
        }

        for (var i = 0; i < remotes.Length; i++)
            remotes[i] = remoteKey(available[i]);

        for (var i = 0; i < updateIds.Length; i++)
            updateIds[i] = this.installedIds.GetValueOrDefault(updatePlugin(updates[i]), -1);

        this.installed = installed;
        this.available = available;
        this.updates = updates;
        this.keys = new(locals, remotes, updateIds);
        this.tables = new(this.keys);
        this.StartBuild();
    }

    /// <summary>Accepts a completed build on the UI thread, or starts the latest replacement.</summary>
    internal void Apply()
    {
        if (this.pending is not { IsCompleted: true } completed)
            return;

        this.pending = null;

        // Only the exact revision that submitted the job still owns its cancellation source.
        // A close or replacement drops that source but keeps the slot until the job finishes.
        if (this.cancellation == null)
        {
            this.StartBuild();
            return;
        }

        this.cancellation.Dispose();
        this.cancellation = null;
        if (completed.GetAwaiter().GetResult() is { } result)
            this.tables = result;
        else
            this.tables!.Build(CancellationToken.None);
    }

    /// <summary>Pairs selected remote positions with locals, then appends remaining locals in display order.</summary>
    /// <param name="category">Positions in the available catalog for the selected category.</param>
    /// <param name="matchingInstalled">Installed search matches to append, or null to consider all installed plugins.</param>
    /// <returns>The available rows followed by any unpaired installed matches.</returns>
    internal List<(TRemote? RemoteManifest, TLocal? LocalPlugin)> ProjectAvailable(
        IReadOnlyList<int> category, IReadOnlyList<TLocal>? matchingInstalled)
    {
        matchingInstalled ??= this.installed;
        var rows = new List<(TRemote?, TLocal?)>(category.Count + matchingInstalled.Count);
        this.consumed.Clear();
        for (var i = 0; i < category.Count; i++)
        {
            var position = category[i];
            var id = this.tables!.FindLocal(position);
            var plugin = id >= 0 ? this.installed[id] : null;
            rows.Add((this.available[position], plugin));

            // Duplicate manifests can all match the same first local.
            if (plugin != null)
                this.consumed.Add(plugin);
        }

        for (var i = 0; i < matchingInstalled.Count; i++)
        {
            var plugin = matchingInstalled[i];
            if (!this.consumed.Contains(plugin))
                rows.Add((null, plugin));
        }

        return rows;
    }

    /// <summary>Looks up a manifest in the current catalog.</summary>
    /// <param name="internalName">The plugin's internal name.</param>
    /// <param name="repoUrl">The manifest's repository URL.</param>
    /// <returns>The first match for both keys, or null.</returns>
    internal TRemote? FindRemote(string? internalName, string? repoUrl)
    {
        var position = this.tables!.FindRemote(internalName, repoUrl);
        return position >= 0 ? this.available[position] : null;
    }

    /// <summary>Looks up an update by installed plugin identity.</summary>
    /// <param name="plugin">The installed plugin instance.</param>
    /// <returns>The first matching update, or null.</returns>
    internal TUpdate? FindUpdate(TLocal plugin)
    {
        if (!this.installedIds.TryGetValue(plugin, out var id))
            return null;

        var position = this.tables!.FindUpdate(id);
        return position >= 0 ? this.updates[position] : null;
    }

    /// <summary>Checks for a testing release across repositories.</summary>
    /// <param name="internalName">The plugin's internal name.</param>
    /// <returns>Whether any matching manifest offers testing.</returns>
    internal bool HasTesting(string? internalName) => this.tables!.HasTesting(internalName);

    /// <summary>Checks feedback support across repositories.</summary>
    /// <param name="internalName">The plugin's internal name.</param>
    /// <returns>Whether any matching manifest accepts feedback.</returns>
    internal bool AcceptsFeedback(string? internalName) => this.tables!.AcceptsFeedback(internalName);

    private static async Task<PluginAssociationTables?> BuildAsync(Func<Action, Task> execute, Keys keys, CancellationToken token)
    {
        try
        {
            var result = new PluginAssociationTables(keys);
            await execute(() => result.Build(token)).ConfigureAwait(false);
            return token.IsCancellationRequested ? null : result;
        }
        catch (Exception ex)
        {
            // Observe late failures even if the installer has been disposed.
            Debug.WriteLine(ex);
            return null;
        }
    }

    private void StartBuild()
    {
        if (this.pending != null || this.keys == null)
            return;

        this.cancellation = new();
        using (ExecutionContext.SuppressFlow())
            this.pending = BuildAsync(run ?? Task.Run, this.keys, this.cancellation.Token);
    }
}
