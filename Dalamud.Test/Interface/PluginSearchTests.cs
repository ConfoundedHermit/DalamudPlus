using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using Dalamud.Configuration.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.Windows.PluginInstaller;
using Dalamud.IoC.Internal;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Utility;

using Xunit;

using static Dalamud.Interface.Internal.Windows.PluginInstaller.PluginInstallerWindow;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class PluginSearchTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void InstallerPrefillUpdatesHighlightsAndHonorsLivePinsUntilClear()
    {
        using var ui = new Installer();
        var alpha = ui.Available[0];
        var beta = ui.Available[1];
        ui.Window.SetSearchText("BETA");
        Assert.Null(ui.Search.Pending);
        ui.Draw();
        ui.Worker.Build();
        ui.Configuration.PinnedPluginInternalName.Add("A");
        Assert.Equal(string.Empty, ui.Search.AppliedQuery);
        Assert.Equal(2, ui.Gather().Count);
        ui.Finish();

        Assert.True(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
        Assert.False(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Ui));
        Assert.Same(beta, ui.Available[0]);
        Assert.Equal("Alpha", ui.Installed[0].Name);
        Assert.Same(beta, ui.Associations.FindRemote("B", null));
        Assert.Same(beta, Assert.Single(ui.Gather()).Remote);
        Assert.Equal("Beta", Assert.Single(ui.Gather()).Local!.Name);

        ui.Edit("no matches");
        Assert.True(ui.Search.IsSearching);
        Assert.Equal("BETA", ui.Search.AppliedQuery);
        Assert.Same(beta, Assert.Single(ui.Gather()).Remote);
        Assert.True(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
        ui.Finish();
        Assert.Empty(ui.Gather());
        Assert.False(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));

        ui.Configuration.PinnedPluginInternalName.Clear();
        ui.Edit("BETA");
        ui.Finish();
        Assert.Equal("Beta", ui.Installed[0].Name);
        Assert.Equal("Beta", Assert.Single(ui.Gather()).Local!.Name);
        ui.Window.SetSearchText(string.Empty);
        Assert.False(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
        Assert.Same(alpha, ui.Available[0]);
        Assert.Equal("Alpha", ui.Installed[0].Name);
        Assert.Same(alpha, ui.Associations.FindRemote("A", null));
        Assert.Equal(2, ui.Gather().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearingDropsBothTheRunningSearchAndTheQueuedEdit(bool fail)
    {
        using var ui = new Installer();
        ui.Edit("Alpha");
        ui.Worker.Build();
        ui.Edit("Beta");
        ui.Edit(string.Empty);
        Assert.False(ui.Search.IsSearching);
        Assert.Equal(2, ui.Gather().Count);
        ui.Finish(fail);
        Assert.Equal(string.Empty, ui.Search.AppliedQuery);
        Assert.Equal(1, ui.Worker.Submissions);
        Assert.Equal("Alpha", ui.Available[0].Name);
        Assert.Equal(2, ui.Gather().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheNewestEditAndManualSortCanReplaceTheDisplayedSearch(bool fail)
    {
        using var ui = new Installer();
        ui.Edit("Alpha");
        ui.Worker.Build();
        ui.Edit("Beta");
        ui.Edit("no match");
        ui.Sort(PluginSortKind.Alphabetical);
        ui.Edit("Beta");
        for (var draw = 0; draw < 32; draw++)
            ui.Draw();
        Assert.Equal(1, ui.Worker.Submissions);
        ui.Finish(fail);
        Assert.Equal(string.Empty, ui.Search.AppliedQuery);
        Assert.Equal(2, ui.Worker.Submissions);
        ui.Finish();
        Assert.Equal("Beta", ui.Search.AppliedQuery);
        Assert.Equal("Alpha", ui.Available[0].Name);
        Assert.Equal("Beta", Assert.Single(ui.Gather()).Remote!.Name);
        ui.Draw();
        Assert.Equal(2, ui.Worker.Submissions);
    }

    [Theory]
    [InlineData(true, "Beta")]
    [InlineData(false, "Abacus")]
    public void KeyboardClearPreservesTheChosenOrderingForTheNextQuery(bool byScore, string expectedFirst)
    {
        using var ui = new Installer();
        ui.Available[0].Name = "Abacus";
        ui.Edit("a");
        ui.Sort(byScore ? PluginSortKind.SearchScore : PluginSortKind.Alphabetical);
        ui.Edit(string.Empty);
        Assert.Equal("Abacus", ui.Available[0].Name);
        ui.Edit("b");
        ui.Finish();
        ui.Finish();
        Assert.Equal(expectedFirst, ui.Available[0].Name);
    }

    [Fact]
    public void KeyboardClearKeepsTheExistingManualOrderAndAssociationKeys()
    {
        using var ui = new Installer();
        ui.Configuration.SeenPluginInternalName.Add("B");
        ui.Sort(PluginSortKind.NewOrNot);
        ui.Edit("Beta");
        ui.Finish();
        Assert.Equal("Beta", Assert.Single(ui.Gather()).Remote!.Name);
        var keys = ui.Associations.GetType().GetField("keys", PrivateInstance)!;
        var before = keys.GetValue(ui.Associations);
        Assert.NotNull(before);

        // A fresh sort would now reverse the two rows.
        ui.Configuration.SeenPluginInternalName.Clear();
        ui.Configuration.SeenPluginInternalName.Add("A");
        ui.Edit(string.Empty);
        Assert.Equal(new[] { "Alpha", "Beta" }, ui.Gather().Select(row => row.Remote!.Name));
        Assert.Equal("Alpha", ui.Installed[0].Name);
        Assert.Same(before, keys.GetValue(ui.Associations));
        Assert.False(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
        Assert.Equal(1, ui.Worker.Submissions);
    }

    [Fact]
    public void CatalogReplacementHidesOldRowsAndRejectsACompletedSearch()
    {
        using var ui = new Installer();
        ui.Edit("Beta");
        ui.Finish();
        ui.Edit("Alpha");
        ui.Worker.Complete(ui.Search.Pending!);
        var replacement = ui.Available[0] with { Name = "Alpha Replacement", InternalName = "New" };
        ui.Available[0] = replacement;
        ui.RefreshCatalog();
        Assert.False(ui.Associations.HasCatalog);
        ui.Draw();
        Assert.False(ui.Search.HasView);
        Assert.False(ui.Associations.HasCatalog);
        Assert.False(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
        ui.Finish();
        Assert.True(ui.Search.HasView);
        Assert.True(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
        Assert.True(ui.Associations.HasCatalog);
        Assert.Null(ui.Associations.FindRemote("B", null));
        Assert.Same(replacement, ui.Associations.FindRemote("New", null));
        Assert.Contains(ui.Gather(), pair => ReferenceEquals(pair.Remote, replacement));
    }

    [Fact]
    public void ClearingDuringManualSortRestoresTheLatestCatalogWithoutWaiting()
    {
        using var ui = new Installer();
        ui.Sort(PluginSortKind.Alphabetical);
        ui.Edit("Beta");
        ui.Worker.Build();
        var replacement = ui.Available[0] with { Name = "New", InternalName = "New" };
        ui.Available[0] = replacement;
        ui.RefreshCatalog();
        ui.Draw();
        Assert.False(ui.Associations.HasCatalog);
        ui.Edit(string.Empty);
        Assert.True(ui.Search.HasView);
        Assert.Same(replacement, ui.Associations.FindRemote("New", null));
        ui.Finish();
        Assert.Equal(1, ui.Worker.Submissions);
        Assert.Null(ui.Associations.FindRemote("A", null));
        Assert.Contains(ui.Gather(), pair => ReferenceEquals(pair.Remote, replacement));
    }

    [Fact]
    public void SortingOnInstalledDoesNotHideATagEditFromAvailableHighlights()
    {
        using var ui = new Installer();
        var manifest = ui.Available[0];
        ui.Window.SetSearchText("blue");
        ui.Draw();
        ui.Worker.Build();
        ui.Categories.CurrentGroupKind = PluginCategoryManager.GroupKind.Installed;
        manifest.Tags![0] = "blue";
        ui.Finish();
        Assert.False(ui.Search.HasView);
        Assert.False(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Ui));
        ui.Categories.CurrentGroupKind = PluginCategoryManager.GroupKind.Available;
        ui.Finish();
        Assert.True(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Ui));
        Assert.Same(manifest, Assert.Single(ui.Gather()).Remote);
    }

    [Fact]
    public void ExpandedRowsFollowTheVisibleSlotAndBothPluginIdentities()
    {
        using var ui = new Installer();
        var first = ui.Installed[0];
        var second = ui.Installed[1];
        var expanded = ui.Read<PluginExpansions>("openPluginCollapsibles");
        ui.Categories.CurrentGroupKind = PluginCategoryManager.GroupKind.Installed;
        SetManifest(first, "Red A", "A");
        SetManifest(second, "Red B", "B");
        ui.Edit("red");
        ui.Finish();
        expanded.Add(0, first, null);
        Assert.True(expanded.IsOpen(0, ui.Installed[0], null));
        SetManifest(first, "Red Z", "A");
        ui.Draw();
        ui.Finish();
        Assert.True(ReferenceEquals(second, ui.Installed[0]));
        Assert.False(expanded.IsOpen(0, second, null));
        Assert.False(expanded.IsOpen(0, first, null));

        var remote = ui.Available[0];
        expanded.Add(0, second, remote);
        Assert.False(expanded.IsOpen(0, second, remote with { }));
        expanded.Add(1, first, null);
        expanded.Trim(1);
        Assert.False(expanded.IsOpen(1, first, null));
    }

    [Fact]
    public void ReloadBetweenValidationAndPinningCannotHideAnUnscoredManifest()
    {
        var worker = new InstallerWorker();
        using var search = new PluginSearch(worker.Run);
        var plugin = CreateLocal("Red", "Local");
        List<LocalPlugin> installed = [plugin];
        var result = RunSearch(search, worker, "red", PluginSortKind.SearchScore, [], installed);
        Assert.Single(result.Installed.Matches);

        SetManifest(plugin, "Blue", "Local");
        Assert.False(search.CaptureOrder([], installed, result));
        Assert.False(search.HasView);
        var corrected = RunSearch(search, worker, "red", PluginSortKind.SearchScore, [], installed);
        Assert.Empty(corrected.Installed.Matches);
        Assert.True(search.HasView);
    }

    [Fact]
    public void FailedCurrentSearchFallsBackOnceAndCanBeReplaced()
    {
        using var ui = new Installer();
        ui.Edit("Beta");
        ui.Finish(fail: true);
        Assert.Equal("Beta", ui.Available[0].Name);
        Assert.Equal("Beta", Assert.Single(ui.Gather()).Local!.Name);
        Assert.True(ui.Categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
        for (var draw = 0; draw < 32; draw++)
            ui.Draw();
        Assert.False(ui.Search.IsSearching);
        Assert.Equal(1, ui.Worker.Submissions);
        ui.Edit("Alpha");
        ui.Finish();
        Assert.Equal("Alpha", Assert.Single(ui.Gather()).Local!.Name);
        Assert.Equal(2, ui.Worker.Submissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateCompletionsCannotCrossCloseReopenOrDisposal(bool fail)
    {
        using var ui = new Installer();
        ui.Window.SetSearchText("Beta");
        ui.Draw();
        ui.Worker.Build();
        ui.Window.OnClose();
        Assert.False(ui.Associations.HasCatalog);
        ui.Window.SetSearchText("Alpha");
        Assert.False(ui.Associations.HasCatalog);
        ui.Draw();
        Assert.Equal(1, ui.Worker.Submissions);
        ui.Finish(fail);
        Assert.Equal(string.Empty, ui.Search.AppliedQuery);
        ui.Finish();
        Assert.Equal("Alpha", ui.Search.AppliedQuery);

        ui.Edit("Beta");
        var pending = ui.Search.Pending!;
        ui.Window.Dispose();
        ui.Worker.Complete(pending, fail);
        Assert.Null(ui.Search.Pending);
        Assert.Equal(string.Empty, ui.Search.AppliedQuery);
        Assert.False(ui.Associations.HasCatalog);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("sv-SE")]
    public void PrefilledAndEditedQueriesMatchTheOriginalWeightsAndStableOrder(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        var comparer = StringComparer.Create(culture, false);
        List<RemotePluginManifest> available =
        [
            new() { Name = "Zulu", InternalName = "First", Author = "Dark Moon" },
            new() { Name = "Alpha", InternalName = "Second", Tags = ["Day", "Dark Moon"] },
            new() { Name = "Dark Moon", InternalName = "Third" },
            new() { Name = "Alpha", InternalName = "Fourth", Punchline = "Dark Moon" },
            new() { Name = "Beta", InternalName = "Dark Moon" },
            new() { Name = "Day", InternalName = "Sixth" },
            new() { Name = "Åbo", InternalName = "Seventh", Author = "Dark Moon" },
        ];

        var fields = available.Select(m => new PluginSearchRequest.Fields(m)).ToArray();
        foreach (var query in new[] { "MOON\u3000DaRk", "dAy", "missing", "moon", " " })
        {
            var request = new PluginSearchRequest(query, PluginSortKind.SearchScore, culture, fields, [], null);
            var result = request.Calculate(CancellationToken.None);
            var scores = available.Select(m => ReferenceScore(m, query)).ToArray();
            Assert.Equal(scores, fields.Select(f => result.Scores[f]));

            var expected = Enumerable.Range(0, fields.Length).OrderByDescending(i => scores[i]).ThenBy(i => available[i].Name, comparer);
            Assert.Equal(expected, result.Available.Order);
            Assert.Equal(
                expected.Where(i => string.IsNullOrWhiteSpace(query) || scores[i] > 0),
                result.Available.Matches.Select(i => result.Available.Order![i]));
        }
    }

    [Fact]
    public void HighlightsAndCategoryRowsFollowTagEditsRenamesAndCatalogReplacement()
    {
        var worker = new InstallerWorker();
        using var search = new PluginSearch(worker.Run);
        var categories = new PluginCategoryManager();
        var tagged = new RemotePluginManifest { Name = "One", InternalName = "One", Tags = ["red"], CategoryTags = ["ui"] };
        var other = new RemotePluginManifest { Name = "Two", InternalName = "Two", CategoryTags = ["jobs"] };
        List<RemotePluginManifest> available = [tagged, other];
        categories.BuildCategories(available);
        categories.CurrentCategoryKind = PluginCategoryManager.CategoryKind.Ui;
        PluginSearchRequest.Fields[] previous = [];
        Check(2, false, false);

        tagged.Tags![0] = "BLUE";
        Check(1, true, false);
        Assert.Null(search.Refresh("blue", PluginSortKind.Alphabetical, available, [], true));
        Assert.Equal(2, worker.Submissions);
        other.Name = "Blue";
        Check(1, true, true);
        tagged.Tags.Clear();
        Check(1, false, true);

        available[1] = other with { Name = "Two" };
        categories.BuildCategories(available);
        Check(1, false, false);
        available[1].InternalName = "Blue";
        Check(1, false, true);

        void Check(int changed, bool ui, bool jobs)
        {
            var result = RunSearch(search, worker, "blue", PluginSortKind.Alphabetical, available, []);
            Assert.Equal(changed, result.Scores.Keys.Except(previous).Count());
            previous = result.Scores.Keys.ToArray();
            Assert.Null(result.Available.Order);
            var positions = result.Available.Matches;
            Assert.Equal(available.Where(search.Matches), positions.Select(i => available[i]));
            categories.SetCategoryHighlightsForPlugins(positions.Select(i => available[i]));
            Assert.Equal(ui, categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Ui));
            Assert.Equal(jobs, categories.IsCategoryHighlighted(PluginCategoryManager.CategoryKind.Jobs));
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
        var worker = new InstallerWorker();
        using var search = new PluginSearch(worker.Run);
        var available = Enumerable.Range(0, 1000).Select(i => new RemotePluginManifest
        {
            Name = $"Remote {i}",
            InternalName = $"Remote{i}",
            Tags = [i % 2 == 0 ? "red" : "blue"],
        }).ToList();
        var installed = Enumerable.Range(0, 200).Select(i =>
            CreateLocal(i % 2 == 0 ? $"Red {i}" : $"Blue {i}", $"Local{i}")).ToList();

        var result = RunSearch(search, worker, "red", PluginSortKind.SearchScore, available, installed);
        Assert.Equal(1200, result.Scores.Count);
        Assert.Equal(600, result.Scores.Values.Count(score => score == 0));
        var remotes = result.Available.Order!.Select(i => available[i]).ToList();
        var locals = result.Installed.Order!.Select(i => installed[i]).ToList();
        var matchingInstalled = result.Installed.Matches.Select(i => locals[i]).ToList();
        Assert.True(search.CaptureOrder(remotes, locals, result));
        using var index = new PluginAssociationIndex<LocalPlugin, RemotePluginManifest, object>(
            p => new(p.InternalName, p.Manifest.InstalledFromUrl, false),
            m => new(m.InternalName, m.RepoUrl, false, null, false, false),
            _ => throw new InvalidOperationException());
        index.Replace(locals, remotes, []);

        for (var draw = 0; draw < 2; draw++)
        {
            Assert.Null(search.Refresh("red", PluginSortKind.SearchScore, remotes, locals, true));
            index.Apply();
            var rows = index.ProjectAvailable(result.Available.Matches, matchingInstalled);
            Assert.Equal(600, rows.Count);
            Assert.Equal(available.Where(m => m.Tags![0] == "red").OrderBy(m => m.Name), rows.Take(500).Select(r => r.RemoteManifest));
            Assert.Equal(
                installed.Where(p => p.Name.StartsWith("Red", StringComparison.Ordinal)).OrderBy(p => p.Name),
                rows.Skip(500).Select(r => r.LocalPlugin));
        }

        Assert.Equal(1, worker.Submissions);
        Assert.Equal(1, worker.Builds);
        var edited = RunSearch(search, worker, "blue", PluginSortKind.SearchScore, remotes, locals);
        Assert.True(result.Scores.Keys.ToHashSet().SetEquals(edited.Scores.Keys));
        Assert.All(result.Scores, pair => Assert.Equal(pair.Value == 0, edited.Scores[pair.Key] > 0));
        Assert.Equal(500, edited.Available.Matches.Count);
        Assert.Equal(100, edited.Installed.Matches.Count);
    }

    [Fact]
    public void EqualRecordsAndLateDevelopmentReloadsHaveIndependentScores()
    {
        var worker = new InstallerWorker();
        using var search = new PluginSearch(worker.Run);
        var original = CreateLocal("Example", "Local");
        var copy = CreateLocal("Example", "Local");
        List<LocalPlugin> installed = [original, copy, original];
        Assert.True(search.Matches(copy.Manifest));
        var initial = RunSearch(search, worker, "example", PluginSortKind.SearchScore, [], installed);
        Assert.Equal(2, initial.Scores.Count);
        Assert.Equal(new[] { 0, 1, 2 }, initial.Installed.Order);

        ((LocalPluginManifest)copy.Manifest).Name = "Different";
        var changed = RunSearch(search, worker, "example", PluginSortKind.SearchScore, [], installed);
        Assert.Single(changed.Scores.Keys.Except(initial.Scores.Keys));
        Assert.Equal(new[] { 0, 2, 1 }, changed.Installed.Order);
        Assert.Equal(new[] { 0, 1 }, changed.Installed.Matches);
        Assert.True(search.Matches(original.Manifest));
        Assert.False(search.Matches(copy.Manifest));

        SetManifest(copy, "Reloaded", "Local");
        Assert.False(search.Matches(copy.Manifest));
        var reloaded = RunSearch(search, worker, "example", PluginSortKind.SearchScore, [], installed);
        Assert.Single(reloaded.Scores.Keys.Except(changed.Scores.Keys));
        Assert.Null(search.Refresh("example", PluginSortKind.SearchScore, [], installed, true));
        Assert.Equal(3, worker.Submissions);
        search.Clear();
        Assert.True(search.Matches(copy.Manifest));
        Assert.Equal(2, RunSearch(search, worker, "example", PluginSortKind.SearchScore, [], installed).Scores.Count);
    }

    private static PluginSearchRequest.Result RunSearch(
        PluginSearch search, InstallerWorker worker, string query, PluginSortKind sort,
        List<RemotePluginManifest> available, List<LocalPlugin> installed)
    {
        Assert.Null(search.Refresh(query, sort, available, installed, true));
        worker.Complete(search.Pending!);
        Assert.NotEqual(Environment.CurrentManagedThreadId, worker.ThreadId);
        return Assert.IsType<PluginSearchRequest.Result>(search.Refresh(query, sort, available, installed, true));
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

    private sealed class Installer : IDisposable
    {
        private readonly SceneService<ServiceContainer> services = new(new ServiceContainer());
        private readonly SceneService<PluginManager> manager = new();
        private readonly SceneService<DalamudConfiguration> settings;

        public Installer()
        {
            this.settings = new(this.Configuration);
            this.Window = new(null!, this.Configuration, this.Worker.Run);
            this.Search = this.Read<PluginSearch>("search");
            this.Categories = this.Read<PluginCategoryManager>("categoryManager");
            this.Associations = this.Read<PluginAssociationIndex<LocalPlugin, RemotePluginManifest, AvailablePluginUpdate>>("associations");
            this.Gather = typeof(PluginInstallerWindow).GetMethod("GatherProxies", PrivateInstance)!
                .CreateDelegate<Func<List<(RemotePluginManifest? Remote, LocalPlugin? Local)>>>(this.Window);
            var repo = (PluginRepository)RuntimeHelpers.GetUninitializedObject(typeof(PluginRepository));
            this.Available.AddRange([
                new() { Name = "Alpha", InternalName = "A", Tags = ["red"], CategoryTags = ["ui"], SourceRepo = repo },
                new() { Name = "Beta", InternalName = "B", CategoryTags = ["jobs"], SourceRepo = repo },
            ]);
            foreach (var manifest in this.Available)
                this.Installed.Add(CreateLocal(manifest.Name, manifest.InternalName));

            this.RefreshCatalog();
        }

        internal DalamudConfiguration Configuration { get; } = new();
        internal InstallerWorker Worker { get; } = new();
        internal PluginInstallerWindow Window { get; }
        internal PluginCategoryManager Categories { get; }
        internal PluginSearch Search { get; }
        internal PluginAssociationIndex<LocalPlugin, RemotePluginManifest, AvailablePluginUpdate> Associations { get; }
        internal Func<List<(RemotePluginManifest? Remote, LocalPlugin? Local)>> Gather { get; }

        internal List<RemotePluginManifest> Available => this.Read<List<RemotePluginManifest>>("pluginListAvailable");
        internal List<LocalPlugin> Installed => this.Read<List<LocalPlugin>>("pluginListInstalled");

        public void Dispose()
        {
            this.Window.Dispose();
            this.settings.Dispose();
            this.manager.Dispose();
            this.services.Dispose();
        }

        internal void Edit(string text)
        {
            this.Set("searchText", text);
            this.Invoke("OnSearchTextEdited");
            this.Draw();
        }

        internal void Sort(PluginSortKind kind)
        {
            this.Set("adaptiveSort", false);
            this.Set("sortKind", kind);
            this.Invoke("ResortPlugins");
            this.Draw();
        }

        internal void Draw() => this.Invoke("RefreshVisiblePlugins");

        internal void Finish(bool fail = false)
        {
            this.Worker.Complete(this.Search.Pending!, fail);
            this.Draw();
        }

        internal void RefreshCatalog() => this.Invoke("RefreshPluginLists");

        internal T Read<T>(string field) => (T)typeof(PluginInstallerWindow).GetField(field, PrivateInstance)!.GetValue(this.Window)!;

        private void Set(string field, object value) => typeof(PluginInstallerWindow).GetField(field, PrivateInstance)!.SetValue(this.Window, value);

        private void Invoke(string method) => typeof(PluginInstallerWindow).GetMethod(method, PrivateInstance)!.Invoke(this.Window, null);
    }
}
