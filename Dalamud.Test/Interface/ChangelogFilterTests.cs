using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.Windows.PluginInstaller;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;

using Xunit;

using static Dalamud.Interface.Internal.Windows.PluginInstaller.ChangelogFilter;

namespace Dalamud.Test.Interface;

public class ChangelogFilterTests : IDisposable
{
    private readonly InstallerWorker worker = new();
    private readonly ChangelogFilter filter;

    public ChangelogFilterTests() => this.filter = new(this.worker.Run);

    public void Dispose() => this.filter.Dispose();

    [Fact]
    public void QueryAndTabChangesPreservePublishedOrderAcrossEqualDates()
    {
        var plugin = CreatePlugin("Dream Core");
        IChangelogEntry[] entries =
        [
            Release(plugin), new DalamudChangelogEntry(new() { Changes = [] }),
            Release(CreatePlugin("Dream Theme")), Release(plugin), Release(CreatePlugin("Dream Core")),
        ];

        Assert.Equal(State.Ready, this.Draw(entries, string.Empty));
        Assert.Equal(entries, this.Rows());
        Assert.Equal(0, this.worker.Submissions);

        const string query = "CoRe\u3000dm";
        Assert.Equal<IChangelogEntry>([entries[0], entries[1], entries[3], entries[4]], this.Search(entries, query));
        Assert.Same(entries[1], Assert.Single(this.Search(entries, query, plugins: false)));
        Assert.Equal<IChangelogEntry>([entries[0], entries[3], entries[4]], this.Search(entries, query, core: false));
        Assert.Equal<IChangelogEntry>([entries[0], entries[2], entries[3], entries[4]], this.Search(entries, " ", core: false));
        Assert.Same(entries[1], Assert.Single(this.Search(entries, string.Empty, plugins: false)));
        Assert.Equal(State.Ready, this.Draw(entries, " "));
        Assert.Equal(entries, this.Rows());
        Assert.Equal(5, this.worker.Submissions);
    }

    [Fact]
    public void LiveNamesInvalidateBothMissingAndMatchingReleases()
    {
        var plugin = CreatePlugin("Red");
        IChangelogEntry[] entries = [Release(plugin), Release(plugin)];
        Assert.Empty(this.Search(entries, "blue", core: false));
        Assert.Equal(State.Ready, this.Draw(entries, "blue", core: false));
        Assert.Equal(1, this.worker.Submissions);

        Rename(plugin, "BLUE");
        Assert.Equal(entries, this.Search(entries, "blue", core: false));
        Rename(plugin, "Green");
        Assert.Empty(this.Search(entries, "blue", core: false));
    }

    [Fact]
    public void WorkerReadsCopiedTitlesAndOwnerRejectsARenameBeforePublication()
    {
        var plugin = CreatePlugin("Red");
        IChangelogEntry[] entries = [Release(plugin), Release(CreatePlugin("Red"))];
        Assert.Equal(State.Searching, this.Draw(entries, "red"));
        Rename(plugin, "Blue");
        this.worker.Build();
        Assert.NotEqual(Environment.CurrentManagedThreadId, this.worker.ThreadId);
        Rename(plugin, "Red");
        this.worker.Complete(this.filter.Pending!);
        Assert.Equal(State.Ready, this.Draw(entries, "red"));
        Assert.Equal(entries, this.Rows());

        Assert.Equal(State.Searching, this.Draw(entries, "blue"));
        this.worker.Complete(this.filter.Pending!);
        Rename(plugin, "Blue");
        Assert.Same(entries[0], Assert.Single(this.Search(entries, "blue")));
        Assert.Equal(3, this.worker.Submissions);
    }

    [Fact]
    public void LongHistoryIsCopiedOnceAndOnlyTheLatestPendingEditRuns()
    {
        var blue = CreatePlugin("Blue");
        var red = CreatePlugin("Red");
        var entries = new History(Enumerable.Range(0, 2000).Select(i => Release(i % 2 == 0 ? blue : red)).ToArray());
        Assert.Equal(State.Searching, this.Draw(entries, "b"));
        this.worker.Build();
        for (var i = 0; i < 32; i++)
            Assert.Equal(State.Searching, this.Draw(entries, "b"));

        Assert.Equal(State.Searching, this.Draw(entries, "bl"));
        Assert.Equal(State.Searching, this.Draw(entries, "blue", plugins: false));
        Assert.Equal(State.Searching, this.Draw(entries, "red", core: false));
        Assert.Equal(1, this.worker.Submissions);
        this.worker.Complete(this.filter.Pending!);
        Assert.Equal(State.Searching, this.Draw(entries, "red", core: false));
        this.worker.Complete(this.filter.Pending!);
        for (var i = 0; i < 32; i++)
            Assert.Equal(State.Ready, this.Draw(entries, "red", core: false));

        Assert.Equal(2, this.worker.Submissions);
        Assert.Equal(2, this.worker.Builds);
        Assert.Equal(entries.Count, entries.Reads);
        Assert.Equal(1000, this.filter.Count);
        Assert.All(this.Rows(), entry => Assert.Same(red, Assert.IsType<PluginChangelogEntry>(entry).Plugin));

        Rename(blue, "Red");
        Assert.Equal(State.Searching, this.Draw(entries, "red", core: false));
        this.worker.Complete(this.filter.Pending!);
        Assert.Equal(State.Ready, this.Draw(entries, "red", core: false));
        Assert.Equal(2000, this.filter.Count);
        Assert.Equal(3000, entries.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearingBothKindsDropsRunningAndQueuedSearches(bool fail)
    {
        IChangelogEntry[] entries = [Release(CreatePlugin("Red"))];
        Assert.Equal(State.Searching, this.Draw(entries, "missing"));
        this.worker.Build();
        Assert.Equal(State.Searching, this.Draw(entries, "red", core: false));
        Assert.Equal(State.Ready, this.Draw(entries, " "));
        Assert.Equal(entries, this.Rows());
        this.worker.Complete(this.filter.Pending!, fail);
        Assert.Equal(State.Ready, this.Draw(entries, string.Empty));
        Assert.Equal(entries, this.Rows());
        Assert.Equal(1, this.worker.Submissions);
    }

    [Fact]
    public void ReplacementListWithTheSameTitleUsesOnlyTheNewPositions()
    {
        IChangelogEntry[] entries = [Release(CreatePlugin("Blue")), Release(CreatePlugin("Red"))];
        IChangelogEntry[] replacement = [Release(CreatePlugin("Red"))];
        Assert.Equal(State.Searching, this.Draw(entries, "red"));
        this.worker.Complete(this.filter.Pending!);
        Assert.Same(replacement[0], Assert.Single(this.Search(replacement, "red")));
        Assert.Equal(State.Ready, this.Draw([], "red"));
        Assert.Equal(0, this.filter.Count);
        Assert.Equal(2, this.worker.Submissions);
    }

    [Fact]
    public void ChangingKindsAfterCompletionDiscardsTheOldPositions()
    {
        IChangelogEntry[] entries = [Release(CreatePlugin("Blue Core")), new DalamudChangelogEntry(new() { Changes = [] })];
        Assert.Equal(State.Searching, this.Draw(entries, "core", core: false));
        this.worker.Complete(this.filter.Pending!);
        Assert.Same(entries[1], Assert.Single(this.Search(entries, "core", plugins: false)));
        Assert.Equal(2, this.worker.Submissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReloadAndDownloadErrorsTakePrecedenceOverLateResults(bool cancel)
    {
        IChangelogEntry[] entries = [Release(CreatePlugin("Red"))];
        Assert.Equal(State.Searching, this.Draw(entries, "red"));
        this.worker.Build();
        var reload = new TaskCompletionSource();
        Assert.Equal(State.Loading, this.Draw(null, "red", reload: reload.Task));
        Assert.Equal(State.Loading, this.Draw(entries, "red", reload: reload.Task));
        if (cancel)
            reload.SetCanceled(new System.Threading.CancellationToken(canceled: true));
        else
        {
            reload.SetException(new InvalidOperationException("Download failed"));
            _ = reload.Task.Exception;
        }

        this.worker.Complete(this.filter.Pending!);
        Assert.Equal(State.Failed, this.Draw(entries, "red", reload: reload.Task));
        Assert.Equal(State.Failed, this.Draw(null, "red", reload: reload.Task));
        Assert.Equal(1, this.worker.Submissions);
        Assert.Equal(entries, this.Search(entries, "red"));
    }

    [Fact]
    public void CurrentFailureUsesTheSameMatcherOnceOnTheOwner()
    {
        IChangelogEntry[] entries = [Release(CreatePlugin("Blue Core")), new DalamudChangelogEntry(new() { Changes = [] })];
        Assert.Equal(State.Searching, this.Draw(entries, "core", core: false));
        this.worker.Complete(this.filter.Pending!, fail: true);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(State.Ready, this.Draw(entries, "core", core: false));
            Assert.Same(entries[0], Assert.Single(this.Rows()));
        }

        Assert.Equal(1, this.worker.Submissions);
        Assert.Equal(0, this.worker.Builds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LeavingTheTabOrClosingInvalidatesAnIdenticalSearchOnReturn(bool close)
    {
        IChangelogEntry[] entries = [Release(CreatePlugin("Red"))];
        Assert.Equal(State.Searching, this.Draw(entries, "red"));
        this.worker.Build();
        if (close)
            this.filter.Close();
        else
            this.filter.Invalidate();

        Assert.Equal(State.Searching, this.Draw(entries, "red"));
        Assert.Equal(1, this.worker.Submissions);
        this.worker.Complete(this.filter.Pending!, fail: true);
        Assert.Equal(entries, this.Search(entries, "red"));
        Assert.Equal(2, this.worker.Submissions);

        Assert.Equal(State.Searching, this.Draw(entries, "blue"));
        var pending = this.filter.Pending!;
        this.filter.Dispose();
        this.worker.Complete(pending, fail: close);
        Assert.Null(this.filter.Pending);
        Assert.Equal(0, this.filter.Count);
        Assert.NotEqual(State.Ready, this.Draw(entries, "blue"));
        Assert.Equal(3, this.worker.Submissions);
    }

    private State Draw(IReadOnlyList<IChangelogEntry>? entries, string query, bool core = true, bool plugins = true, Task? reload = null) =>
        this.filter.Refresh(entries, reload ?? Task.CompletedTask, query, core, plugins);

    private IChangelogEntry[] Search(IReadOnlyList<IChangelogEntry> entries, string query, bool core = true, bool plugins = true)
    {
        Assert.Equal(State.Searching, this.Draw(entries, query, core, plugins));
        this.worker.Complete(this.filter.Pending!);
        Assert.Equal(State.Ready, this.Draw(entries, query, core, plugins));
        return this.Rows();
    }

    private IChangelogEntry[] Rows() => Enumerable.Range(0, this.filter.Count).Select(i => this.filter[i]).ToArray();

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

    private sealed class History(IChangelogEntry[] entries) : IReadOnlyList<IChangelogEntry>
    {
        private readonly int owner = Environment.CurrentManagedThreadId;

        public int Reads { get; private set; }

        public int Count => entries.Length;

        public IChangelogEntry this[int index]
        {
            get
            {
                Assert.Equal(this.owner, Environment.CurrentManagedThreadId);
                this.Reads++;
                return entries[index];
            }
        }

        public IEnumerator<IChangelogEntry> GetEnumerator() => throw new NotSupportedException();

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    }
}
