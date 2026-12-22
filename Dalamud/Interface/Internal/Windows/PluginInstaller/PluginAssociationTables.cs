using System.Collections.Generic;
using System.Threading;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>First matches for one catalog. Only copied keys and row positions cross the worker boundary.</summary>
internal sealed class PluginAssociationTables(PluginAssociationTables.Keys keys)
{
    private Dictionary<(string? Name, bool MatchSource, string? Source), int>? locals;
    private Dictionary<(string? Name, string? RepoUrl), int>? remotes;
    private HashSet<string?>? testing;
    private HashSet<string?>? feedback;
    private int[]? updates;
    private int[]? matches;

    /// <summary>Gets the number of passes used to populate lookups for this revision.</summary>
    /// <remarks>The owner uses a separate instance while the worker is busy, building each lookup once as visible rows need it.</remarks>
    internal int LookupPasses { get; private set; }

    /// <summary>Prepares all lookups for the captured catalog.</summary>
    /// <param name="token">Cancellation checked between passes.</param>
    internal void Build(CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return;

        this.BuildLocals();
        if (token.IsCancellationRequested)
            return;

        var positions = new int[keys.Available.Length];
        for (var i = 0; i < positions.Length; i++)
            positions[i] = this.FindLocal(i);

        this.matches = positions;
        this.locals = null;
        if (token.IsCancellationRequested)
            return;

        this.BuildRemotes();
        if (token.IsCancellationRequested)
            return;

        this.BuildCapabilities();
        if (!token.IsCancellationRequested)
            this.BuildUpdates();
    }

    /// <summary>Matches a manifest to an installed plugin, checking the source for third-party manifests.</summary>
    /// <param name="position">The manifest's position in the available catalog.</param>
    /// <returns>The first matching non-development plugin's position, or -1.</returns>
    internal int FindLocal(int position)
    {
        if (this.matches != null)
            return this.matches[position];

        this.BuildLocals();
        var remote = keys.Available[position];
        return this.locals!.GetValueOrDefault((remote.Name, remote.IsThirdParty, remote.IsThirdParty ? remote.Source : null), -1);
    }

    /// <summary>Looks up a manifest by name and repository.</summary>
    /// <param name="name">The plugin's internal name.</param>
    /// <param name="repoUrl">The manifest's repository URL.</param>
    /// <returns>The first matching position in the available catalog, or -1.</returns>
    internal int FindRemote(string? name, string? repoUrl)
    {
        this.BuildRemotes();
        return this.remotes!.GetValueOrDefault((name, repoUrl), -1);
    }

    /// <summary>Looks up an installed plugin's update.</summary>
    /// <param name="installedId">The plugin's position in the installed catalog.</param>
    /// <returns>The first matching position in the update list, or -1.</returns>
    internal int FindUpdate(int installedId)
    {
        this.BuildUpdates();
        return this.updates![installedId];
    }

    /// <summary>Checks the testing flags for a plugin.</summary>
    /// <param name="name">The plugin's internal name.</param>
    /// <returns>Whether any matching manifest offers testing.</returns>
    internal bool HasTesting(string? name)
    {
        this.BuildCapabilities();
        return this.testing!.Contains(name);
    }

    /// <summary>Checks the feedback flags for a plugin.</summary>
    /// <param name="name">The plugin's internal name.</param>
    /// <returns>Whether any matching manifest accepts feedback.</returns>
    internal bool AcceptsFeedback(string? name)
    {
        this.BuildCapabilities();
        return this.feedback!.Contains(name);
    }

    private void BuildLocals()
    {
        if (this.locals != null)
            return;

        this.LookupPasses++;
        this.locals = new(keys.Installed.Length * 2);
        for (var i = 0; i < keys.Installed.Length; i++)
        {
            var local = keys.Installed[i];
            if (local.IsDev)
                continue;

            // Official manifests accept any source. Third-party ones match even a null source exactly.
            this.locals.TryAdd((local.Name, false, null), i);
            this.locals.TryAdd((local.Name, true, local.Source), i);
        }
    }

    private void BuildRemotes()
    {
        if (this.remotes != null)
            return;

        this.LookupPasses++;
        this.remotes = new(keys.Available.Length);
        for (var i = 0; i < keys.Available.Length; i++)
        {
            var remote = keys.Available[i];
            this.remotes.TryAdd((remote.Name, remote.RepoUrl), i);
        }
    }

    private void BuildCapabilities()
    {
        if (this.testing != null)
            return;

        this.LookupPasses++;
        this.testing = new(StringComparer.Ordinal);
        this.feedback = new(StringComparer.Ordinal);
        foreach (var remote in keys.Available)
        {
            if (remote.HasTesting)
                this.testing.Add(remote.Name);
            if (remote.AcceptsFeedback)
                this.feedback.Add(remote.Name);
        }
    }

    private void BuildUpdates()
    {
        if (this.updates != null)
            return;

        this.LookupPasses++;
        this.updates = new int[keys.Installed.Length];
        Array.Fill(this.updates, -1);
        for (var i = 0; i < keys.UpdateIds.Length; i++)
        {
            var id = keys.UpdateIds[i];
            if (id >= 0 && this.updates[id] < 0)
                this.updates[id] = i;
        }
    }

    /// <summary>Installed plugin keys used to match an available manifest.</summary>
    internal readonly record struct Local(string? Name, string? Source, bool IsDev);

    /// <summary>Available manifest keys and capabilities used by the installer.</summary>
    internal readonly record struct Remote(
        string? Name, string? RepoUrl, bool IsThirdParty, string? Source, bool HasTesting, bool AcceptsFeedback);

    /// <summary>Catalog keys in display order and the installed position for each update.</summary>
    internal sealed record Keys(Local[] Installed, Remote[] Available, int[] UpdateIds);
}
