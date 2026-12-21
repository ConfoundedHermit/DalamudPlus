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

    // While the worker is busy, the owner has a separate instance. Only populate the
    // lookups the visible rows actually need, at most once for this revision.
    internal int LookupPasses { get; private set; }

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

    internal int FindLocal(int position)
    {
        if (this.matches != null)
            return this.matches[position];

        this.BuildLocals();
        var remote = keys.Available[position];
        return this.locals!.GetValueOrDefault((remote.Name, remote.IsThirdParty, remote.IsThirdParty ? remote.Source : null), -1);
    }

    internal int FindRemote(string? name, string? repoUrl)
    {
        this.BuildRemotes();
        return this.remotes!.GetValueOrDefault((name, repoUrl), -1);
    }

    internal int FindUpdate(int installedId)
    {
        this.BuildUpdates();
        return this.updates![installedId];
    }

    internal bool HasTesting(string? name)
    {
        this.BuildCapabilities();
        return this.testing!.Contains(name);
    }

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

    internal readonly record struct Local(string? Name, string? Source, bool IsDev);

    internal readonly record struct Remote(
        string? Name, string? RepoUrl, bool IsThirdParty, string? Source, bool HasTesting, bool AcceptsFeedback);

    internal sealed record Keys(Local[] Installed, Remote[] Available, int[] UpdateIds);
}
