using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using Dalamud.Configuration.Internal;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;

using Newtonsoft.Json;

using Xunit;

namespace Dalamud.Test.Plugin;

public class InstalledPluginChangelogTests
{
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    [Fact]
    public void OnlyTheCurrentInstallCanUpdateItsChangelog()
    {
        var id = Guid.NewGuid();
        var previous = CreatePlugin(id, new Version(1, 0));
        var current = CreatePlugin(id, new Version(2, 0));
        var config = JsonConvert.DeserializeObject<DalamudConfiguration>("""{"InstalledPluginChangelogs":null}""")!;
        var manager = (PluginManager)RuntimeHelpers.GetUninitializedObject(typeof(PluginManager));
        Set("configuration", config);
        Set("pluginListLock", new Lock());
        Set("installedPluginsList", new List<LocalPlugin> { current });
        var store = typeof(PluginManager).GetMethod("StoreChangelog", PrivateInstance)!;

        config.InstalledPluginChangelogs[Guid.NewGuid()] = new(previous.EffectiveVersion, "Removed");
        store.Invoke(manager, [current, "Current"]);
        store.Invoke(manager, [previous, "Late completion"]);
        Assert.Single(config.InstalledPluginChangelogs);
        Assert.Equal("Current", manager.GetInstalledChangelog(current));
        Assert.Equal("Manifest", manager.GetInstalledChangelog(previous));

        store.Invoke(manager, [current, " "]);
        Assert.Empty(config.InstalledPluginChangelogs);
        Assert.Equal("Manifest", manager.GetInstalledChangelog(current));

        void Set<T>(string field, T value) => typeof(PluginManager).GetField(field, PrivateInstance)!.SetValue(manager, value);
    }

    private static LocalPlugin CreatePlugin(Guid id, Version version)
    {
        var plugin = (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));
        typeof(LocalPlugin).GetField("manifest", PrivateInstance)!.SetValue(
            plugin, new LocalPluginManifest { WorkingPluginId = id, AssemblyVersion = version, Changelog = "Manifest" });
        return plugin;
    }
}
