using System.Linq;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Game.Tooltip;
using Dalamud.Interface.Internal.Windows.Settings.Tabs;
using Dalamud.Test.Game.Tooltip;

using Newtonsoft.Json;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class TooltipSettingsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SaveOrDiscardPreservesPluginChoicesAndInactivePositions(bool save)
    {
        using var fixture = new TooltipFixture();
        var config = fixture.Config;
        config.TooltipOrder = ["A", "Inactive", "B"];
        var plugin = new TooltipPluginScoped(null);
        using var tab = new SettingsTabTooltips();
        tab.Load();

        config.PreviewTooltipSwap(["A", "B"], 0, 1);
        config.SetTooltipHidden("A", true, preview: true);
        config.SetTooltipHidden(TooltipPluginScoped.InternalSourceName, true, preview: true);
        Assert.True(plugin.UserHidden);
        plugin.UserHidden = false;
        Assert.False(plugin.UserHidden);
        plugin.UserHidden = true;
        config.EnsureTooltipOrder("New");

        Assert.True(config.IsTooltipHidden("A"));
        Assert.Equal(["B", "Inactive", "A", "New"], config.EffectiveTooltipOrder);
        var persisted = JsonConvert.DeserializeObject<DalamudConfiguration>(JsonConvert.SerializeObject(config))!;
        Assert.Equal(["A", "Inactive", "B", "New"], persisted.TooltipOrder);
        Assert.Equal([TooltipPluginScoped.InternalSourceName], persisted.TooltipIgnore);

        if (save)
            tab.Save();
        tab.OnClose();

        Assert.True(plugin.UserHidden);
        Assert.Equal(save, config.IsTooltipHidden("A"));
        Assert.Equal([save ? "B" : "A", "Inactive", save ? "A" : "B", "New"], config.TooltipOrder);
        Assert.Same(config.TooltipOrder, config.EffectiveTooltipOrder);
        plugin.DisposeService();
    }

    [Fact]
    public void ConcurrentPluginChangesDoNotOverwriteOtherPluginsOrSaveTheDraft()
    {
        var config = new DalamudConfiguration();
        config.SetTooltipHidden("Draft", true, preview: true);
        var names = Enumerable.Range(0, 64).Select(i => i.ToString()).ToArray();
        Parallel.ForEach(names, name => config.SetTooltipHidden(name, true, preview: false));

        Assert.True(config.IsTooltipHidden("Draft"));
        Assert.All(names, name => Assert.True(config.IsTooltipHidden(name)));
        config.FinishTooltipPreview(save: false);
        Assert.False(config.IsTooltipHidden("Draft"));
        Assert.All(names, name => Assert.True(config.IsTooltipHidden(name)));
    }

    [Fact]
    public void SavingAReorderDoesNotRestoreAnExpiredSelfTestOrMutateExistingSnapshots()
    {
        var config = new DalamudConfiguration { TooltipOrder = ["A", "Test"] };
        var previous = config.TooltipOrder;
        config.PreviewTooltipSwap(["A", "Test", "B"], 0, 1);
        config.RemoveTooltipOrder("Test");
        config.FinishTooltipPreview(save: true);

        Assert.Equal(["A", "B"], config.TooltipOrder);
        Assert.Equal(["A", "Test"], previous);
    }
}
