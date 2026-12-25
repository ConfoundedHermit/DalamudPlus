using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Interface.Internal.Windows.Settings.Tabs;
using Dalamud.Interface.Internal.Windows.Settings.Widgets;
using Dalamud.IoC.Internal;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class SettingsIntegrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void PluginVisibilityChangesSurviveSavingOrDiscardingThePreview(bool save)
    {
        var config = new DalamudConfiguration { DtrIgnore = ["Other"] };
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var settings = new SceneService<DalamudConfiguration>(config);
        using var tab = new SettingsTabDtr();
        tab.Load();
        var entry = new DtrBarEntry(config, "Plugin", null);
        config.SetDtrHidden("Other", false, preview: true);
        config.SetDtrHidden("Plugin", true, preview: true);
        Assert.True(entry.UserHidden);
        Assert.Equal(["Other"], config.DtrIgnore);

        entry.UserHidden = false;
        Assert.False(entry.UserHidden);
        entry.UserHidden = true;
        Assert.Equal(["Other", "Plugin"], config.DtrIgnore);
        if (save)
            tab.Save();
        tab.OnClose();

        Assert.Null(config.DtrIgnorePreview);
        Assert.True(entry.UserHidden);
        Assert.Equal(!save, config.DtrIgnore!.Contains("Other"));
    }

    [Fact]
    public unsafe void ConcurrentPluginChangesPreserveOtherEntriesAndPendingEdits()
    {
        var config = new DalamudConfiguration();
        config.SetDtrHidden("Draft", true, preview: true);
        var entries = Enumerable.Range(0, 64).Select(i => new DtrBarEntry(config, i.ToString(), null)).ToArray();
        Parallel.ForEach(entries, entry => entry.UserHidden = true);

        Assert.All(entries, entry => Assert.True(entry.UserHidden));
        Assert.Contains("Draft", config.DtrIgnorePreview!);
        config.FinishDtrVisibilityPreview(save: false);
        Assert.Equal(entries.Length, config.DtrIgnore!.Count);
        Assert.All(entries, entry => Assert.True(entry.UserHidden));
    }

    [Fact]
    public void AddingAnotherDeveloperPluginPreservesAnExplicitStartupChoice()
    {
        var config = new DalamudConfiguration();
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var settings = new SceneService<DalamudConfiguration>(config);
        using var tab = new SettingsTabExperimental();
        var locations = tab.Entries.OfType<DevPluginsSettingsEntry>().Single();
        var added = (Action)typeof(DevPluginsSettingsEntry)
            .GetField("locationAdded", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(locations)!;
        var startup = tab.Entries.OfType<SettingsEntry<bool>>().Single(x => x.Name.Key == "DalamudSettingEnableImGuiAssertsAtStartup");
        startup.Load();
        added();
        Assert.True(startup.Value);
        Assert.Null(config.ImGuiAssertsEnabledAtStartup);

        startup.Value = false;
        added();
        startup.Save();
        Assert.False(config.ImGuiAssertsEnabledAtStartup);
    }
}
