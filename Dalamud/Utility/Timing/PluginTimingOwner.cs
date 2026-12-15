using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>A single plugin load's identity shared by its Draw and Update registrations.</summary>
internal sealed class PluginTimingOwner
{
    private static long nextGeneration;
    private readonly DetailOwner identity;
    private volatile bool unloaded;

    /// <summary>Initializes a new instance of the <see cref="PluginTimingOwner"/> class.</summary>
    /// <param name="name">The internal plugin name at registration.</param>
    internal PluginTimingOwner(string? name)
    {
        this.identity = name is { Length: <= DetailOwner.MaxLabelLength } && !string.IsNullOrWhiteSpace(name)
                            ? new(name, Interlocked.Increment(ref nextGeneration))
                            : new(string.Empty, -2);
    }

    /// <summary>Gets the value to record, including callbacks invoked from an obsolete dispatch list.</summary>
    internal DetailOwner Identity => this.unloaded ? new(string.Empty, -3) : this.identity;

    /// <summary>Marks the old registration as unloaded before a new plugin load can take its place.</summary>
    internal void Unload() => this.unloaded = true;
}
