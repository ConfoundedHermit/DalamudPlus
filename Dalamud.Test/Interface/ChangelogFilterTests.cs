using System.Reflection;
using System.Runtime.CompilerServices;

using Dalamud.Interface.Internal.Windows.PluginInstaller;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;

using Xunit;

namespace Dalamud.Test.Interface;

public class ChangelogFilterTests
{
    [Fact]
    public void QueryAndTabChangesPreservePublishedOrderAcrossEqualDates()
    {
        var plugin = CreatePlugin("Dream Core");
        IChangelogEntry[] entries =
        [
            Release(plugin), new DalamudChangelogEntry(new() { Changes = [] }),
            Release(CreatePlugin("Dream Theme")), Release(plugin),
        ];

        var all = ChangelogFilter.GetOrCreate(null, entries, string.Empty, true, true);
        Assert.Same(entries, all.Matches);

        const string query = "CoRe\u3000dm";
        var filtered = ChangelogFilter.GetOrCreate(all, entries, query, true, true);
        Assert.Equal<IChangelogEntry>([entries[0], entries[1], entries[3]], filtered.Matches);
        Assert.Same(filtered, ChangelogFilter.GetOrCreate(filtered, entries, query, true, true));

        var core = ChangelogFilter.GetOrCreate(filtered, entries, query, true, false);
        Assert.Same(entries[1], Assert.Single(core.Matches));
        var plugins = ChangelogFilter.GetOrCreate(core, entries, query, false, true);
        Assert.Equal<IChangelogEntry>([entries[0], entries[3]], plugins.Matches);
        var cleared = ChangelogFilter.GetOrCreate(plugins, entries, " ", false, true);
        Assert.Equal<IChangelogEntry>([entries[0], entries[2], entries[3]], cleared.Matches);
        Assert.Same(entries, ChangelogFilter.GetOrCreate(cleared, entries, " ", true, true).Matches);
    }

    [Fact]
    public void LiveNamesInvalidateBothMissingAndMatchingReleases()
    {
        var plugin = CreatePlugin("Red");
        IChangelogEntry[] entries = [Release(plugin), Release(plugin)];
        var missing = ChangelogFilter.GetOrCreate(null, entries, "blue", false, true);
        Assert.Empty(missing.Matches);
        Assert.Same(missing, ChangelogFilter.GetOrCreate(missing, entries, "blue", false, true));

        Rename(plugin, "BLUE");
        var found = ChangelogFilter.GetOrCreate(missing, entries, "blue", false, true);
        Assert.Equal(entries, found.Matches);
        Rename(plugin, "Green");
        Assert.Empty(ChangelogFilter.GetOrCreate(found, entries, "blue", false, true).Matches);
    }

    [Fact]
    public void ReplacementListWithTheSameTitleUsesTheNewEntry()
    {
        IChangelogEntry[] entries = [Release(CreatePlugin("Red"))];
        IChangelogEntry[] replacement = [Release(CreatePlugin("Red"))];
        var original = ChangelogFilter.GetOrCreate(null, entries, "red", true, true);
        var current = ChangelogFilter.GetOrCreate(original, replacement, "red", true, true);
        Assert.Same(replacement[0], Assert.Single(current.Matches));
        Assert.Empty(ChangelogFilter.GetOrCreate(current, [], "red", true, true).Matches);
    }

    private static LocalPlugin CreatePlugin(string name)
    {
        var plugin = (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));
        Rename(plugin, name);
        return plugin;
    }

    private static void Rename(LocalPlugin plugin, string name) =>
        typeof(LocalPlugin).GetField("manifest", BindingFlags.Instance | BindingFlags.NonPublic)!
                           .SetValue(plugin, new LocalPluginManifest { Name = name });

    private static PluginChangelogEntry Release(LocalPlugin plugin) =>
        new(plugin, new() { Version = "1", Changelog = "Release notes" });
}
