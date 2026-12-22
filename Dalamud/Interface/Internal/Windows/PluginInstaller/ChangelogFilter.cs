using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Plugin.Internal.Types;
using Dalamud.Utility;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>Filters one published changelog list under the installer's list lock.</summary>
internal sealed class ChangelogFilter(Func<Action, Task>? run = null) : IDisposable
{
    private readonly List<PluginChangelogEntry> plugins = [];
    private IReadOnlyList<IChangelogEntry>? source;
    private Snapshot? snapshot;
    private Selection? selection;
    private List<int>? positions;
    private Task<List<int>?>? pending;
    private CancellationTokenSource? cancellation;
    private bool disposed;

    /// <summary>Readiness of the changelog view for the current selection.</summary>
    internal enum State
    {
        /// <summary>The source list is unavailable or still loading.</summary>
        Loading,

        /// <summary>The reload failed or was canceled.</summary>
        Failed,

        /// <summary>The filter is waiting for a worker to finish.</summary>
        Searching,

        /// <summary>The selected entries are ready to draw.</summary>
        Ready,
    }

    /// <summary>Gets the task occupying the filter worker slot, if any.</summary>
    internal Task? Pending => this.pending;

    /// <summary>Gets the number of visible entries when the view is ready.</summary>
    internal int Count => this.positions?.Count ?? this.source?.Count ?? 0;

    /// <summary>Gets an entry from the ready view.</summary>
    /// <param name="index">The zero-based position in display order.</param>
    internal IChangelogEntry this[int index] => this.source![this.positions?[index] ?? index];

    /// <inheritdoc/>
    public void Dispose()
    {
        this.disposed = true;
        this.Close();
        this.pending = null;
    }

    /// <summary>Cancels filtering and releases the source list and cached titles.</summary>
    internal void Close()
    {
        this.Invalidate();
        this.source = null;
        this.snapshot = null;
        this.plugins.Clear();
    }

    /// <summary>Discards the current selection and its results while keeping the source list.</summary>
    internal void Invalidate()
    {
        if (this.selection == null)
            return;

        // A token belongs to one selection, title revision and window lifetime.
        // Drop its result immediately but keep the worker slot until the task exits.
        this.selection = null;
        this.positions = null;
        this.cancellation?.Cancel();
        this.cancellation?.Dispose();
        this.cancellation = null;
        if (this.pending is { IsCompleted: true })
            this.pending = null;
    }

    /// <summary>Polls the download and worker on the owner. Only a ready view can be drawn.</summary>
    /// <param name="source">The published changelog entries, if available.</param>
    /// <param name="reload">The task refreshing the source list, if any.</param>
    /// <param name="query">The title search text.</param>
    /// <param name="displayDalamud">Whether to include Dalamud releases.</param>
    /// <param name="displayPlugins">Whether to include plugin releases.</param>
    /// <returns>The state of the requested view.</returns>
    internal State Refresh(
        IReadOnlyList<IChangelogEntry>? source, Task? reload, string query, bool displayDalamud, bool displayPlugins)
    {
        if (this.disposed || source == null || reload is { IsCompletedSuccessfully: false })
        {
            this.Close();
            return reload is { IsFaulted: true } or { IsCanceled: true } ? State.Failed : State.Loading;
        }

        if (!ReferenceEquals(this.source, source))
        {
            this.Close();
            this.source = source;
        }

        var next = new Selection(query, displayDalamud, displayPlugins);
        var renamed = next.Search && displayPlugins && this.snapshot != null && this.RefreshTitles();
        if (renamed || this.selection != next)
        {
            this.Invalidate();
            this.selection = next;
        }

        if (this.positions != null || source.Count == 0 || (!next.Search && displayDalamud && displayPlugins))
            return State.Ready;

        this.snapshot ??= this.Capture(source);
        if (this.pending != null)
        {
            if (!this.pending.IsCompleted)
                return State.Searching;

            var completed = this.pending;
            this.pending = null;
            if (this.cancellation != null)
            {
                this.cancellation.Dispose();
                this.cancellation = null;
                this.positions = completed.GetAwaiter().GetResult() ?? this.snapshot.Filter(next, CancellationToken.None);
                return State.Ready;
            }
        }

        this.cancellation = new();
        using (ExecutionContext.SuppressFlow())
            this.pending = RunAsync(run ?? Task.Run, this.snapshot, next, this.cancellation.Token);
        return State.Searching;
    }

    private static async Task<List<int>?> RunAsync(
        Func<Action, Task> execute, Snapshot snapshot, Selection selection, CancellationToken token)
    {
        try
        {
            List<int>? result = null;
            await execute(() =>
            {
                if (!token.IsCancellationRequested)
                    result = snapshot.Filter(selection, token);
            }).ConfigureAwait(false);
            return token.IsCancellationRequested ? null : result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            // Observe late failures even after close. Only a current request can retry on the owner.
            Debug.WriteLine(ex);
            return null;
        }
    }

    private Snapshot Capture(IReadOnlyList<IChangelogEntry> entries)
    {
        // Slot zero is the constant core title. Each plugin shares one slot across its releases.
        var ids = new Dictionary<LocalPlugin, int>(ReferenceEqualityComparer.Instance);
        var slots = new int[entries.Count];
        string? core = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry is PluginChangelogEntry plugin)
            {
                if (!ids.TryGetValue(plugin.Plugin, out var id))
                {
                    this.plugins.Add(plugin);
                    id = this.plugins.Count;
                    ids.Add(plugin.Plugin, id);
                }

                slots[i] = id;
            }
            else if (entry is DalamudChangelogEntry)
            {
                core ??= entry.Title;
            }
            else
            {
                slots[i] = -1;
            }
        }

        var titles = new string[this.plugins.Count + 1];
        titles[0] = core ?? string.Empty;
        for (var i = 0; i < this.plugins.Count; i++)
            titles[i + 1] = this.plugins[i].Title;

        return new(slots, titles);
    }

    private bool RefreshTitles()
    {
        // Development reloads can replace a manifest without replacing the published list.
        var titles = this.snapshot!.Titles;
        string[]? updated = null;
        for (var i = 0; i < this.plugins.Count; i++)
        {
            var title = this.plugins[i].Title;
            if (titles[i + 1] != title)
            {
                updated ??= (string[])titles.Clone();
                updated[i + 1] = title;
            }
        }

        if (updated == null)
            return false;

        this.snapshot = new(this.snapshot.Slots, updated);
        return true;
    }

    private readonly record struct Selection(string Query, bool Dalamud, bool Plugins)
    {
        internal bool Search => !string.IsNullOrWhiteSpace(this.Query);
    }

    private sealed record Snapshot(int[] Slots, string[] Titles)
    {
        internal List<int> Filter(Selection selection, CancellationToken token)
        {
            var search = selection.Search;
            var matcher = search ? new FuzzyMatcher(selection.Query.ToLowerInvariant(), MatchMode.FuzzyParts) : default;
            var include = new bool[this.Titles.Length];
            for (var i = 0; i < include.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                include[i] = (i == 0 ? selection.Dalamud : selection.Plugins) &&
                             (!search || matcher.Matches(this.Titles[i]?.ToLowerInvariant() ?? string.Empty) > 0);
            }

            var matches = new List<int>();
            for (var i = 0; i < this.Slots.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var slot = this.Slots[i];
                if (slot >= 0 && include[slot])
                    matches.Add(i);
            }

            return matches;
        }
    }
}
