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

    /// <summary>The outcome of moving the selected plugin back to the default profile.</summary>
    internal enum Result
    {
        /// <summary>The edits and apply operation completed.</summary>
        Success,

        /// <summary>Another operation already held the profile manager's reservation.</summary>
        Busy,

        /// <summary>The request failed before the default profile update completed.</summary>
        EditFailed,

        /// <summary>The default profile was updated, but the remaining edits failed.</summary>
        Partial,

        /// <summary>The edits completed, but applying the new states failed.</summary>
        ApplyFailed,
    }

    /// <summary>Gets the exact plugin instance selected in the installer.</summary>
    internal LocalPlugin Plugin { get; } = plugin;

    /// <summary>Gets the working plugin ID at selection time.</summary>
    internal Guid Id { get; } = plugin.EffectiveWorkingPluginId;

    /// <summary>Gets the internal name at selection time.</summary>
    internal string InternalName { get; } = plugin.InternalName;

    /// <summary>Gets a value indicating whether the plugin was loaded at selection time.</summary>
    internal bool IsLoaded { get; } = plugin.IsLoaded;

    /// <summary>Gets the task reporting the removal outcome, or null before the request starts.</summary>
    internal Task<Result>? Completion { get; private set; }

    private bool IsCurrentInstance => !this.invalidated && this.Id != Guid.Empty &&
                                      this.Plugin.EffectiveWorkingPluginId == this.Id && this.Plugin.InternalName == this.InternalName;

    /// <summary>Checks the selection against the installed plugins.</summary>
    /// <param name="installed">The current plugin instances.</param>
    /// <returns>Whether the selected instance is still installed with the same identity.</returns>
    internal bool IsCurrent(IEnumerable<LocalPlugin> installed)
        => this.IsCurrentInstance && installed.Contains(this.Plugin);

    /// <summary>Prevents further edits when the selected plugin is replaced.</summary>
    /// <remarks>Replacement takes the edit lock under the plugin list lock.</remarks>
    internal void Invalidate()
    {
        using (this.editLock.EnterScope())
            this.invalidated = true;
    }

    /// <summary>Checks the selection and guards one profile edit against plugin replacement.</summary>
    /// <returns>A scope to acquire under the profile lock and release before calling other services.</returns>
    /// <exception cref="InvalidOperationException">The selection is no longer valid.</exception>
    internal Lock.Scope EnterEdit()
    {
        var scope = this.editLock.EnterScope();
        if (this.IsCurrentInstance)
            return scope;

        scope.Dispose();
        throw new InvalidOperationException("The selected plugin was replaced.");
    }

    /// <summary>Starts the removal if this request has not already run.</summary>
    internal void Start()
    {
        using (ExecutionContext.SuppressFlow())
            this.Completion ??= manager.RemoveFromAllProfilesAsync(this);
    }
}
