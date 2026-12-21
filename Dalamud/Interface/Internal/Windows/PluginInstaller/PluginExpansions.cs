using System.Collections.Generic;

using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>Checks expanded slots after category filters, local associations and live pins have selected the actual row.</summary>
internal sealed class PluginExpansions
{
    private readonly Dictionary<int, (LocalPlugin? Local, RemotePluginManifest? Remote)> rows = [];

    internal void Add(int index, LocalPlugin? local, RemotePluginManifest? remote) => this.rows[index] = (local, remote);

    internal void Remove(int index) => this.rows.Remove(index);

    internal void Clear() => this.rows.Clear();

    internal bool IsOpen(int index, LocalPlugin? local, RemotePluginManifest? remote)
    {
        if (!this.rows.TryGetValue(index, out var previous))
            return false;

        if (ReferenceEquals(previous.Local, local) && ReferenceEquals(previous.Remote, remote))
            return true;

        this.rows.Remove(index);
        return false;
    }

    internal void Trim(int count)
    {
        foreach (var index in this.rows.Keys)
        {
            if (index >= count)
                this.rows.Remove(index);
        }
    }
}
