using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;

using static Dalamud.Interface.Internal.Windows.PluginInstaller.PluginSearchRequest;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>Coordinates one running search and the latest input under the installer's list lock.</summary>
internal sealed class PluginSearch(Func<Action, Task>? run = null) : IDisposable
{
    private readonly ConditionalWeakTable<IPluginManifest, Fields> entries = new();
    private readonly Catalog<RemotePluginManifest> available = new(static manifest => manifest);
    private readonly Catalog<LocalPlugin> installed = new(static plugin => plugin.Manifest);
    private Dictionary<Fields, int>? scores;
    private Key? key;
    private Task<Result?>? pending;
    private CancellationTokenSource? cancellation;
    private bool disposed;

    internal string AppliedQuery { get; private set; } = string.Empty;

    internal bool HasView { get; private set; } = true;

    internal bool IsSearching => this.key != null && this.pending != null;

    internal Task? Pending => this.pending;

    public void Dispose()
    {
        this.disposed = true;
        this.Clear();
        this.pending = null;
        this.entries.Clear();
    }

    internal void Clear()
    {
        this.InvalidateCatalog();
        this.HasView = true;
    }

    internal void InvalidateCatalog()
    {
        this.InvalidateOrder();
        this.HasView = false;
        this.AppliedQuery = string.Empty;
        this.scores = null;
        this.available.Clear();
        this.installed.Clear();
    }

    internal void InvalidateOrder()
    {
        // The token belongs to exactly one window lifetime, catalog and input order.
        // A replacement drops ownership but keeps the slot occupied until the task exits.
        this.key = null;
        this.cancellation?.Cancel();
        this.cancellation?.Dispose();
        this.cancellation = null;
        if (this.pending is { IsCompleted: true })
            this.pending = null;
    }

    /// <summary>Polls once after input handling. Only the UI owner may consume a completed result.</summary>
    internal Result? Refresh(
        string text, PluginInstallerWindow.PluginSortKind sort, List<RemotePluginManifest> remotes, List<LocalPlugin> locals, bool checkAvailable)
    {
        if (this.disposed || text.Length == 0)
            return null;

        // A development reload or an in-place tag edit need not raise a catalog event.
        // Validate both lists before accepting a completion, even on the installed tab.
        var completed = this.pending is { IsCompleted: true } ? this.pending : null;
        var next = new Key(text, sort, CultureInfo.CurrentCulture);
        var changed = !this.installed.IsCurrent(locals) ||
                      ((checkAvailable || completed != null || this.key != next) && !this.available.IsCurrent(remotes));
        if (changed || this.key != next)
        {
            this.InvalidateOrder();
            this.key = next;
            if (changed)
                this.HasView = false;
            if (changed || !this.available.Captured)
                this.CaptureOrder(remotes, locals);

            this.Start(next);
            return null;
        }

        if (completed == null)
            return null;

        this.pending = null;
        if (this.cancellation == null)
        {
            // A superseded task occupied the slot. Start just the newest request.
            this.Start(next);
            return null;
        }

        this.cancellation.Dispose();
        this.cancellation = null;
        var result = completed.GetAwaiter().GetResult() ?? this.CreateRequest(next).Calculate(CancellationToken.None);
        this.scores = result.Scores;
        this.AppliedQuery = text;
        this.HasView = true;
        return result;
    }

    /// <summary>Records the new input order, rejecting a late reload during publication.</summary>
    internal bool CaptureOrder(List<RemotePluginManifest> remotes, List<LocalPlugin> locals, Result? result = null)
    {
        // After publication we can reuse both buffers. A canceled calculation can
        // still be reading its field arrays, so detach those on a concurrent change.
        if (this.available.Capture(remotes, this.entries, this.pending == null, result) &&
            this.installed.Capture(locals, this.entries, this.pending == null, result))
            return true;

        this.InvalidateCatalog();
        return false;
    }

    internal bool Matches(IPluginManifest manifest) =>
        string.IsNullOrWhiteSpace(this.AppliedQuery) ||
        (this.entries.TryGetValue(manifest, out var entry) && this.scores!.GetValueOrDefault(entry) > 0);

    private static async Task<Result?> RunAsync(Func<Action, Task> execute, PluginSearchRequest request, CancellationToken token)
    {
        try
        {
            Result? result = null;
            await execute(() =>
            {
                if (!token.IsCancellationRequested)
                    result = request.Calculate(token);
            }).ConfigureAwait(false);
            return token.IsCancellationRequested ? null : result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            // Observe failures even after the window has closed. Only the owner can decide to retry.
            Debug.WriteLine(ex);
            return null;
        }
    }

    private PluginSearchRequest CreateRequest(Key input) =>
        new(input.Query, input.Sort, input.Culture, this.available.Values, this.installed.Values,
            input.Query == this.AppliedQuery ? this.scores : null);

    private void Start(Key input)
    {
        if (this.pending != null)
            return;

        this.cancellation = new();
        using (ExecutionContext.SuppressFlow())
            this.pending = RunAsync(run ?? Task.Run, this.CreateRequest(input), this.cancellation.Token);
    }

    private readonly record struct Key(string Query, PluginInstallerWindow.PluginSortKind Sort, CultureInfo Culture);

    // The manifest references stay on the owner. Each worker gets only the immutable field arrays.
    private sealed class Catalog<T>(Func<T, IPluginManifest> getManifest)
    {
        private IPluginManifest[]? identities;

        internal Fields[] Values { get; private set; } = [];

        internal bool Captured => this.identities != null;

        internal void Clear()
        {
            this.identities = null;
            this.Values = [];
        }

        internal bool IsCurrent(List<T> rows)
        {
            if (this.identities == null)
                return true;

            if (rows.Count != this.identities.Length)
                return false;

            for (var i = 0; i < rows.Count; i++)
            {
                var manifest = getManifest(rows[i]);
                if (!ReferenceEquals(this.identities[i], manifest) || !this.Values[i].IsCurrent(manifest))
                    return false;
            }

            return true;
        }

        internal bool Capture(List<T> rows, ConditionalWeakTable<IPluginManifest, Fields> entries, bool reuse, Result? result)
        {
            if (this.identities?.Length != rows.Count)
                this.identities = new IPluginManifest[rows.Count];
            if (!reuse || this.Values.Length != rows.Count)
                this.Values = new Fields[rows.Count];

            for (var i = 0; i < rows.Count; i++)
            {
                var manifest = getManifest(rows[i]);
                entries.TryGetValue(manifest, out var entry);
                if (result != null)
                {
                    // A development plugin may change its manifest while the UI is applying pins.
                    // Only bind fields from this result. Keep their original values for the next check.
                    if (entry == null || !result.Scores.ContainsKey(entry))
                        return false;
                }
                else if (entry == null || !entry.IsCurrent(manifest))
                {
                    entry = new(manifest);
                    entries.AddOrUpdate(manifest, entry);
                }

                this.identities[i] = manifest;
                this.Values[i] = entry;
            }

            return true;
        }
    }
}
