using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Plugin.Internal.Types;

namespace Dalamud.Plugin.Internal.Profiles;

/// <summary>One installer selection. A replacement plugin can reuse the same working ID.</summary>
internal sealed class ProfileRemoval(ProfileManager manager, LocalPlugin plugin)
{
    private readonly Lock editLock = new();
    private volatile bool invalidated;

    internal enum Result
    {
        Success,
        Busy,
        EditFailed,
        Partial,
        ApplyFailed,
    }

    internal LocalPlugin Plugin { get; } = plugin;

    internal Guid Id { get; } = plugin.EffectiveWorkingPluginId;

    internal string InternalName { get; } = plugin.InternalName;

    internal bool IsLoaded { get; } = plugin.IsLoaded;

    internal Task<Result>? Completion { get; private set; }

    internal bool IsCurrent(IEnumerable<LocalPlugin> installed)
        => this.IsCurrentInstance && installed.Contains(this.Plugin);

    // Replacement takes this lock under the plugin list lock. Each edit takes it only
    // after acquiring the profile lock and releases it before calling other services.
    internal void Invalidate()
    {
        using (this.editLock.EnterScope())
            this.invalidated = true;
    }

    internal Lock.Scope EnterEdit()
    {
        var scope = this.editLock.EnterScope();
        if (this.IsCurrentInstance)
            return scope;

        scope.Dispose();
        throw new InvalidOperationException("The selected plugin was replaced.");
    }

    internal void Start()
    {
        using (ExecutionContext.SuppressFlow())
            this.Completion ??= manager.RemoveFromAllProfilesAsync(this);
    }

    private bool IsCurrentInstance => !this.invalidated && this.Id != Guid.Empty &&
                                      this.Plugin.EffectiveWorkingPluginId == this.Id && this.Plugin.InternalName == this.InternalName;
}
