using System.Collections.Generic;

using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>Checks expanded slots after category filters, local associations and live pins have selected the actual row.</summary>
internal sealed class PluginExpansions
{
    private readonly Dictionary<int, (LocalPlugin? Local, RemotePluginManifest? Remote)> rows = [];

    /// <summary>Records the plugin identities occupying an expanded row.</summary>
    /// <param name="index">The displayed row index.</param>
    /// <param name="local">The installed plugin, if any.</param>
    /// <param name="remote">The available manifest, if any.</param>
    internal void Add(int index, LocalPlugin? local, RemotePluginManifest? remote) => this.rows[index] = (local, remote);

    /// <summary>Forgets a collapsed row.</summary>
    /// <param name="index">The displayed row index.</param>
    internal void Remove(int index) => this.rows.Remove(index);

    /// <summary>Discards all expanded rows.</summary>
    internal void Clear() => this.rows.Clear();

    /// <summary>Checks an expanded row and drops it if its contents changed.</summary>
    /// <param name="index">The displayed row index.</param>
    /// <param name="local">The installed plugin now shown, if any.</param>
    /// <param name="remote">The available manifest now shown, if any.</param>
    /// <returns>Whether the same plugin identities are still expanded at this index.</returns>
    internal bool IsOpen(int index, LocalPlugin? local, RemotePluginManifest? remote)
    {
        if (!this.rows.TryGetValue(index, out var previous))
            return false;

        if (ReferenceEquals(previous.Local, local) && ReferenceEquals(previous.Remote, remote))
            return true;

        this.rows.Remove(index);
        return false;
    }

    /// <summary>Forgets expanded rows beyond the end of the list.</summary>
    /// <param name="count">The current row count.</param>
    internal void Trim(int count)
    {
        foreach (var index in this.rows.Keys)
        {
            if (index >= count)
                this.rows.Remove(index);
        }
    }
}
