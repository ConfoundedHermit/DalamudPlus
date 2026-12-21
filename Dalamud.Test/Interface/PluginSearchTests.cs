using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using Dalamud.Configuration.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.Windows.PluginInstaller;
using Dalamud.IoC.Internal;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Utility;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class PluginSearchTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly PluginSearch search = new();

    [Fact]
    public void InstallerPrefillUpdatesHighlightsAndHonorsLivePinsUntilClear()
    {
        var configuration = new DalamudConfiguration { PinnedPluginInternalName = ["A"] };
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var settings = new SceneService<DalamudConfiguration>(configuration);
        using var manager = new SceneService<PluginManager>();
        using var window = new PluginInstallerWindow(null!, configuration);
        var categories = Read<PluginCategoryManager>("categoryManager");
        var associations = Read<PluginAssociationIndex<LocalPlugin, RemotePluginManifest, AvailablePluginUpdate>>("associations");
        var available = Read<List<RemotePluginManifest>>("pluginListAvailable");
        var repo = (PluginRepository)RuntimeHelpers.GetUninitializedObject(typeof(PluginRepository));
        var alpha = new RemotePluginManifest { Name = "Alpha", InternalName = "A", CategoryTags = ["ui"], SourceRepo = repo };
        var beta = new RemotePluginManifest { Name = "Beta", InternalName = "B", CategoryTags = ["jobs"], SourceRepo = repo };
        available.AddRange([alpha, beta]);
        categories.BuildCategories(available);
        var installed = Read<List<LocalPlugin>>("pluginListInstalled");
        foreach (var manifest in available)
            installed.Add(CreateLocal(manifest.Name, manifest.InternalName));

        window.SetSearchText("BETA");
        Assert.True(categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
        Assert.False(categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Ui));
        Assert.Same(beta, Read<List<RemotePluginManifest>>("pluginListAvailable")[0]);
        Assert.Equal("Alpha", Read<List<LocalPlugin>>("pluginListInstalled")[0].Name);
        Assert.False(associations.HasCatalog);
        typeof(PluginInstallerWindow).GetMethod("RefreshAssociations", PrivateInstance)!.Invoke(window, null);
        Assert.Same(beta, associations.FindRemote("B", null));
        var gather = typeof(PluginInstallerWindow).GetMethod("GatherProxies", PrivateInstance)!
                                                  .CreateDelegate<Func<List<(RemotePluginManifest? Remote, LocalPlugin? Local)>>>(window);
        Assert.Same(beta, Assert.Single(gather()).Remote);
        Assert.Same(beta, Assert.Single(gather()).Remote);
        window.SetSearchText("no matches");
        Assert.Empty(gather());
        Assert.Empty(gather());

        configuration.PinnedPluginInternalName.Clear();
        window.SetSearchText("BETA");
        Assert.Equal("Beta", Read<List<LocalPlugin>>("pluginListInstalled")[0].Name);
        Assert.Equal("Beta", Assert.Single(gather()).Local!.Name);
        window.SetSearchText(string.Empty);
        Assert.False(categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
        Assert.Same(alpha, Read<List<RemotePluginManifest>>("pluginListAvailable")[0]);
        Assert.Equal("Alpha", Read<List<LocalPlugin>>("pluginListInstalled")[0].Name);
        Assert.Same(alpha, associations.FindRemote("A", null));
        window.SetSearchText("beta");
        window.OnClose();
        Assert.False(associations.HasCatalog);
        window.SetSearchText("alpha");
        Assert.False(associations.HasCatalog);

        T Read<T>(string field) => (T)typeof(PluginInstallerWindow).GetField(field, PrivateInstance)!.GetValue(window)!;
    }

    [Fact]
    public void SortingOnInstalledDoesNotHideATagEditFromAvailableHighlights()
    {
        var configuration = new DalamudConfiguration();
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var settings = new SceneService<DalamudConfiguration>(configuration);
        using var manager = new SceneService<PluginManager>();
        using var window = new PluginInstallerWindow(null!, configuration);
        var categories = Read<PluginCategoryManager>("categoryManager");
        var available = Read<List<RemotePluginManifest>>("pluginListAvailable");
        var manifest = new RemotePluginManifest { Name = "One", InternalName = "One", Tags = ["red"], CategoryTags = ["ui"] };
        available.Add(manifest);
        categories.BuildCategories(available);
        window.SetSearchText("blue");
        Assert.False(categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Ui));

        categories.CurrentGroupKind = PluginCategoryManager.GroupKind.Installed;
        manifest.Tags![0] = "blue";
        typeof(PluginInstallerWindow).GetMethod("ResortPlugins", PrivateInstance)!.Invoke(window, null);
        categories.CurrentGroupKind = PluginCategoryManager.GroupKind.Available;
        typeof(PluginInstallerWindow).GetMethod("RefreshVisibleSearch", PrivateInstance)!.Invoke(window, null);
        Assert.True(categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Ui));

        T Read<T>(string field) => (T)typeof(PluginInstallerWindow).GetField(field, PrivateInstance)!.GetValue(window)!;
    }

    [Fact]
    public void ReloadingAnInstalledManifestDoesNotExpandAnotherPluginAtTheSamePosition()
    {
        var configuration = new DalamudConfiguration();
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var settings = new SceneService<DalamudConfiguration>(configuration);
        using var manager = new SceneService<PluginManager>();
        using var window = new PluginInstallerWindow(null!, configuration);
        var refresh = typeof(PluginInstallerWindow).GetMethod("RefreshVisibleSearch", PrivateInstance)!.CreateDelegate<Action>(window);
        Read<PluginCategoryManager>("categoryManager").CurrentGroupKind = PluginCategoryManager.GroupKind.Installed;
        var first = CreateLocal("Red A", "A");
        var second = CreateLocal("Red B", "B");
        Read<List<LocalPlugin>>("pluginListInstalled").AddRange([first, second]);
        window.SetSearchText("red");
        var expanded = Read<List<int>>("openPluginCollapsibles");
        expanded.Add(0);
        refresh();
        Assert.Same(first, Read<List<LocalPlugin>>("pluginListInstalled")[0]);
        Assert.Single(expanded);

        SetManifest(first, "Red Z", "A");
        refresh();
        Assert.Same(second, Read<List<LocalPlugin>>("pluginListInstalled")[0]);
        Assert.Empty(expanded);

        T Read<T>(string field) => (T)typeof(PluginInstallerWindow).GetField(field, PrivateInstance)!.GetValue(window)!;
    }

    [Fact]
    public void PrefilledAndEditedQueriesMatchTheOriginalWeightsAndStableOrder()
    {
        List<RemotePluginManifest> available =
        [
            new() { Name = "Zulu", InternalName = "First", Author = "Dark Moon" },
            new() { Name = "Alpha", InternalName = "Second", Tags = ["Day", "Dark Moon"] },
            new() { Name = "Dark Moon", InternalName = "Third" },
            new() { Name = "Alpha", InternalName = "Fourth", Punchline = "Dark Moon" },
            new() { Name = "Beta", InternalName = "Dark Moon" },
            new() { Name = "Day", InternalName = "Sixth" },
        ];

        Assert.All(available, manifest => Assert.True(this.search.Matches(manifest)));
        foreach (var query in new[] { "MOON\u3000DaRk", "dAy", "missing", "moon" })
        {
            this.search.SetQuery(query);
            Assert.Equal(available.Count, this.search.Refresh(available, m => m));
            foreach (var manifest in available)
                Assert.Equal(ReferenceScore(manifest, query), this.search.GetScore(manifest));

            var expected = available.OrderByDescending(m => ReferenceScore(m, query)).ThenBy(m => m.Name);
            var ordered = this.search.OrderByScore(available, m => m);
            Assert.Equal(expected, ordered);
            Assert.Equal(expected.Where(m => ReferenceScore(m, query) > 0), ordered.Where(this.search.Matches));
            Assert.Equal(0, this.search.Refresh(ordered, m => m));
        }

        this.search.SetQuery(" ");
        Assert.All(available, manifest => Assert.True(this.search.Matches(manifest)));
        this.search.SetQuery(string.Empty);
        Assert.All(available, manifest => Assert.True(this.search.Matches(manifest)));
    }

    [Fact]
    public void HighlightsAndCategoryRowsFollowTagEditsRenamesAndCatalogReplacement()
    {
        var categories = new PluginCategoryManager();
        var tagged = new RemotePluginManifest { Name = "One", InternalName = "One", Tags = ["red"], CategoryTags = ["ui"] };
        var other = new RemotePluginManifest { Name = "Two", InternalName = "Two", CategoryTags = ["jobs"] };
        List<RemotePluginManifest> available = [tagged, other];
        categories.BuildCategories(available);
        categories.CurrentCategoryKind = PluginCategoryManager.CategoryKind.Ui;
        this.search.SetQuery("blue");
        Check(2, false, false);

        tagged.Tags![0] = "BLUE";
        Check(1, true, false);
        Check(0, true, false);
        other.Name = "Blue";
        Check(1, true, true);
        tagged.Tags.Clear();
        Check(1, false, true);

        available[1] = other with { Name = "Two" };
        categories.BuildCategories(available);
        Check(1, false, false);
        available[1].InternalName = "Blue";
        Check(1, false, true);

        void Check(int scores, bool ui, bool jobs)
        {
            Assert.Equal(scores, this.search.Refresh(available, m => m));
            var matches = available.Where(this.search.Matches).ToList();
            categories.SetCategoryHighlightsForPlugins(matches);
            Assert.Equal(ui, categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Ui));
            Assert.Equal(jobs, categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
            var positions = Enumerable.Range(0, available.Count).Where(i => this.search.Matches(available[i])).ToList();
            var visible = categories.GetCurrentCategoryContent(available, positions);
            if (ui)
                Assert.Same(tagged, available[Assert.Single(visible)]);
            else
                Assert.Empty(visible);
        }
    }

    [Fact]
    public void RepeatedDrawsShareMissesAndMatchesWithSortingAndLocalLeftovers()
    {
        var available = Enumerable.Range(0, 1000).Select(i => new RemotePluginManifest
        {
            Name = $"Remote {i}",
            InternalName = $"Remote{i}",
            Tags = [i % 2 == 0 ? "red" : "blue"],
        }).ToList();
        var installed = Enumerable.Range(0, 200).Select(i => new LocalPluginManifest
        {
            Name = $"Local {i}",
            InternalName = $"Local{i}",
            Author = i % 2 == 0 ? "Red" : "Blue",
        }).ToList();

        this.search.SetQuery("red");
        Assert.Equal(1000, this.search.Refresh(available, m => m));
        Assert.Equal(200, this.search.Refresh(installed, p => p));
        var remotes = this.search.OrderByScore(available, m => m);
        var locals = this.search.OrderByScore(installed, p => p);
        using var index = new PluginAssociationIndex<LocalPluginManifest, RemotePluginManifest, object>(
            p => new(p.InternalName, p.InstalledFromUrl, false),
            m => new(m.InternalName, m.RepoUrl, false, null, false, false),
            _ => throw new InvalidOperationException());
        index.Replace(locals, remotes, []);

        for (var draw = 0; draw < 2; draw++)
        {
            Assert.Equal(0, this.search.Refresh(remotes, m => m));
            Assert.Equal(0, this.search.Refresh(locals, p => p));
            index.Apply();
            var matches = Enumerable.Range(0, remotes.Count).Where(i => this.search.Matches(remotes[i])).ToList();
            var rows = index.ProjectAvailable(matches, p => !this.search.Matches(p));
            Assert.Equal(600, rows.Count);
            Assert.Equal(remotes.Where(m => m.Tags![0] == "red"), rows.Take(500).Select(r => r.RemoteManifest));
            Assert.Equal(locals.Where(p => p.Author == "Red"), rows.Skip(500).Select(r => r.LocalPlugin));
        }

        Assert.Equal(0, this.search.Refresh(remotes, m => m));
    }

    [Fact]
    public void EqualRecordsAndLateDevelopmentReloadsHaveIndependentScores()
    {
        var original = new LocalPluginManifest { Name = "Example", InternalName = "Local" };
        List<LocalPluginManifest> installed = [original, original with { }, original];
        this.search.SetQuery("example");
        Assert.Equal(2, this.search.Refresh(installed, p => p));
        installed[1].Name = "Different";
        Assert.Equal(1, this.search.Refresh(installed, p => p));
        Assert.True(this.search.Matches(original));
        Assert.False(this.search.Matches(installed[1]));

        installed[1] = original with { Name = "Reloaded" };
        Assert.False(this.search.Matches(installed[1]));
        Assert.False(this.search.Matches(installed[1]));
        Assert.Equal(1, this.search.Refresh(installed, p => p));
        Assert.Equal(0, this.search.Refresh(installed, p => p));
        this.search.Clear();
        Assert.True(this.search.Matches(installed[1]));
        this.search.SetQuery("example");
        Assert.Equal(2, this.search.Refresh(installed, p => p));
    }

    private static LocalPlugin CreateLocal(string name, string internalName)
    {
        var plugin = (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));
        SetManifest(plugin, name, internalName);
        return plugin;
    }

    private static void SetManifest(LocalPlugin plugin, string name, string internalName) =>
        typeof(LocalPlugin).GetField("manifest", PrivateInstance)!
                           .SetValue(plugin, new LocalPluginManifest { Name = name, InternalName = internalName });

    private static int ReferenceScore(IPluginManifest manifest, string query)
    {
        var matcher = new FuzzyMatcher(query.ToLowerInvariant(), MatchMode.FuzzyParts);
        var scores = new List<int> { 0 };
        if (!string.IsNullOrEmpty(manifest.Name))
            scores.Add(matcher.Matches(manifest.Name.ToLowerInvariant()) * 110);
        if (!string.IsNullOrEmpty(manifest.InternalName))
            scores.Add(matcher.Matches(manifest.InternalName.ToLowerInvariant()) * 105);
        if (!string.IsNullOrEmpty(manifest.Author))
            scores.Add(matcher.Matches(manifest.Author.ToLowerInvariant()) * 100);
        if (!string.IsNullOrEmpty(manifest.Punchline))
            scores.Add(matcher.Matches(manifest.Punchline.ToLowerInvariant()) * 100);
        if (manifest.Tags != null)
            scores.Add(matcher.MatchesAny(manifest.Tags.Select(tag => tag.ToLowerInvariant()).ToArray()) * 100);

        return scores.Max();
    }
}
