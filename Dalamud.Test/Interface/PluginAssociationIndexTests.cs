using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Internal.Windows.PluginInstaller;

using Xunit;

namespace Dalamud.Test.Interface;

public class PluginAssociationIndexTests : IDisposable
{
    private readonly Worker worker = new();
    private readonly PluginAssociationIndex<Local, Remote, Update> index;
    private int copies;

    public PluginAssociationIndexTests()
    {
        this.index = new(
            p =>
            {
                this.copies++;
                return new(p.Name, p.Source, p.Dev);
            },
            m =>
            {
                this.copies++;
                return new(m.Name, m.Repo, m.ThirdParty, m.Source, m.Testing, m.Feedback);
            },
            u =>
            {
                this.copies++;
                return u.Plugin;
            },
            this.worker.Run);
    }

    public void Dispose() => this.index.Dispose();

    [Fact]
    public void AvailableRowsMatchTheScanAcrossCategoryChanges()
    {
        Local[] installed =
        [
            new("A", "one", Dev: true), new("A", "one", Filtered: true), new("orphan"),
            new("A", "two"), new("A", "two"), new("B", ""), new("B"), new("other", Filtered: true),
            new(Name: null),
        ];
        Remote[] available =
        [
            new("A", Source: "main"), new("A", Source: "main"), new("A", ThirdParty: true, Source: "two"),
            new("A", ThirdParty: true, Source: "TWO"), new("B", ThirdParty: true), new("Orphan"),
            new(Name: null),
        ];
        this.Rebuild(installed, available);

        this.AssertProjection(installed, available);
        this.AssertProjection(installed, available, [2]);
        this.AssertProjection(installed, available, []);
    }

    [Fact]
    public void InstalledRowsUseTheFirstRepositoryMatchAndUpdateForTheExactInstance()
    {
        var first = new Local("A", "master");
        var second = first with { };
        var update = new Update(first);
        var other = new Update(second);
        Remote[] available =
        [
            new("A"), new("A", Testing: true), new("A", "", Feedback: true), new("A", "repo"),
        ];
        this.Rebuild([first, second], available, update, new Update(first), other);

        Assert.Same(update, this.index.FindUpdate(first));
        Assert.Same(other, this.index.FindUpdate(second));
        Assert.Null(this.index.FindUpdate(first with { }));
        Assert.Same(available[0], this.index.FindRemote("A", null));
        Assert.Same(available[2], this.index.FindRemote("A", ""));
        Assert.Same(available[3], this.index.FindRemote("A", "repo"));
        Assert.Null(this.index.FindRemote("A", "Repo"));
        Assert.Null(this.index.FindRemote("a", null));
        Assert.True(this.index.HasTesting("A"));
        Assert.True(this.index.AcceptsFeedback("A"));
        Assert.False(this.index.HasTesting("a"));
    }

    [Fact]
    public void RebuildingAfterReorderingAndReplacementDropsOldMatches()
    {
        Local[] installed = [new("A", "one"), new("A", "two")];
        Remote[] available = [new("A", Testing: true), new("A", Feedback: true)];
        this.Rebuild(installed, available, new Update(installed[0]));
        this.AssertProjection(installed, available);

        var reordered = installed.Reverse().ToArray();
        var reversed = available.Reverse().ToArray();
        this.Rebuild(reordered, reversed, new Update(installed[0]));
        this.AssertProjection(reordered, reversed);
        Assert.Same(available[1], this.index.FindRemote("A", null));

        var replacement = new Local("A", "three");
        var update = new Update(replacement);
        Local[] current = [replacement, new("B")];
        Remote[] refreshed = [new("A", "repo", ThirdParty: true, Source: "one"), new("B")];
        this.Rebuild(current, refreshed, update);
        this.AssertProjection(current, refreshed);
        Assert.Null(this.index.FindRemote("A", null));
        Assert.Null(this.index.FindUpdate(installed[0]));
        Assert.Same(update, this.index.FindUpdate(replacement));
        Assert.False(this.index.HasTesting("A"));
        Assert.False(this.index.AcceptsFeedback("A"));
    }

    [Fact]
    public void UnmatchedCatalogNeedsOnePassPerListOnRepeatedDraws()
    {
        var installed = Enumerable.Range(0, 200).Select(i => new Local($"local{i}")).ToArray();
        var available = Enumerable.Range(0, 1000).Select(i => new Remote($"remote{i}")).ToArray();
        var locals = new CountedList<Local>(installed);
        var remotes = new CountedList<Remote>(available);
        this.index.Replace(locals, remotes, []);
        Assert.Equal(200, locals.Reads);
        Assert.Equal(1000, remotes.Reads);
        Assert.Equal(0, this.index.LookupPasses);

        Assert.Equal(200_000, this.AssertProjection(installed, available));
        Assert.Equal(200_000, this.AssertProjection(installed, available));
        Assert.Equal(1, this.index.LookupPasses);
        this.worker.Complete(this.index.Pending!);
        Assert.Equal(1, this.index.LookupPasses);
        this.index.Apply();
        Assert.Equal(4, this.index.LookupPasses);
        Assert.Equal(200_000, this.AssertProjection(installed, available));
        Assert.Equal(200_000, this.AssertProjection(installed, available));
        Assert.Equal(5 * 200, locals.Reads);
        Assert.Equal(5 * 1000, remotes.Reads);
        Assert.Equal(1200, this.copies);
        Assert.Equal(1, this.worker.Submissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnlyTheLatestCatalogRunsAfterABlockedBuild(bool fail) => Task.Factory.StartNew(
        () =>
        {
            var first = new Local("A", "one");
            var second = new Local("A", "two");
            var replacement = first with { };
            Remote[] available = [new("A", "project"), new("A", "project", true, "two", true)];
            var updates = new[] { new Update(first), new Update(second) };
            this.index.Replace([first, second], available, updates);
            var pending = this.index.Pending!;
            this.worker.Build();
            Assert.NotEqual(Environment.CurrentManagedThreadId, this.worker.ThreadId);

            // Pin, remove, reinstall an equal instance, replace its update and change repositories.
            Check([second, first], available, updates);
            Check([second], available, updates);
            Check([replacement, second], available, updates);
            var fresh = new Update(replacement);
            Update[] current = [fresh, new(replacement), new(second)];
            Check([replacement, second], available, current);
            Remote[] changed = [new("A", "other", true, "one", Feedback: true), new("A", "other")];
            Check([second, replacement], changed, current);
            var copied = this.copies;
            for (var i = 0; i < 32; i++)
            {
                this.index.Apply();
                this.AssertCatalog([second, replacement], changed, current);
            }

            Assert.Equal(copied, this.copies);
            Assert.Equal(1, this.worker.Submissions);
            Assert.Same(pending, this.index.Pending);
            this.worker.Complete(pending, fail);
            this.index.Apply();
            Assert.Equal(2, this.worker.Submissions);
            this.AssertCatalog([second, replacement], changed, current);
            this.worker.Complete(this.index.Pending!);
            this.index.Apply();
            Assert.Null(this.index.Pending);
            Assert.Null(this.index.FindUpdate(first));
            this.AssertCatalog([second, replacement], changed, current);
            Assert.Equal(2, this.worker.Builds);
            Assert.Equal(copied, this.copies);

            void Check(Local[] installed, Remote[] remotes, Update[] changes)
            {
                this.index.Replace(installed, remotes, changes);
                this.index.Apply();
                this.AssertCatalog(installed, remotes, changes);
            }
        },
        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(30));

    [Fact]
    public void ReplacingACompletedBuildBeforeApplyRejectsItsPositions()
    {
        Local[] installed = [new("A"), new("B")];
        Remote[] available = [new("A"), new("B")];
        this.index.Replace(installed, available, [new(installed[0])]);
        this.worker.Complete(this.index.Pending!);
        Array.Reverse(installed);
        Update[] updates = [new(installed[0])];
        this.index.Replace(installed, available, updates);
        this.index.Apply();
        this.AssertCatalog(installed, available, updates);
        this.worker.Complete(this.index.Pending!);
        this.index.Apply();
        this.AssertCatalog(installed, available, updates);
    }

    [Fact]
    public void FailedBuildCompletesTheFallbackOnceAndTheNextRevisionCanRun()
    {
        Local[] installed = [new("A")];
        Remote[] available = [new("A", Testing: true)];
        Update[] updates = [new(installed[0])];
        this.index.Replace(installed, available, updates);
        this.AssertProjection(installed, available);
        this.worker.Complete(this.index.Pending!, fail: true);
        this.index.Apply();
        for (var i = 0; i < 3; i++)
        {
            this.AssertCatalog(installed, available, updates);
            this.index.Apply();
            Assert.Null(this.index.Pending);
            Assert.Equal(4, this.index.LookupPasses);
        }

        Assert.Equal(1, this.worker.Submissions);
        this.Rebuild(installed, available, updates);
        Assert.Equal(2, this.worker.Submissions);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CloseAndDisposalInvalidateOutstandingWork(bool dispose, bool fail)
    {
        var plugin = new Local("A");
        this.index.Replace([plugin], [new("A")], [new(plugin)]);
        var pending = this.index.Pending!;
        if (dispose)
            this.index.Dispose();
        else
            this.index.Close();
        Assert.False(this.index.HasCatalog);
        Assert.Null(this.index.FindUpdate(plugin));

        Local[] current = [plugin with { }];
        Remote[] available = [new("B")];
        Update[] updates = [new(current[0])];
        this.index.Replace(current, available, updates);
        Assert.Equal(1, this.worker.Submissions);
        this.worker.Complete(pending, fail);
        this.index.Apply();
        if (dispose)
        {
            Assert.False(this.index.HasCatalog);
            Assert.Null(this.index.Pending);
            Assert.Equal(1, this.worker.Submissions);
            return;
        }

        this.AssertCatalog(current, available, updates);
        this.worker.Complete(this.index.Pending!);
        this.index.Apply();
        this.AssertCatalog(current, available, updates);
    }

    private void Rebuild(Local[] installed, Remote[] available, params Update[] updates)
    {
        this.index.Replace(installed, available, updates);
        this.worker.Complete(this.index.Pending!);
        this.index.Apply();
        this.AssertCatalog(installed, available, updates);
    }

    private void AssertCatalog(Local[] installed, Remote[] available, Update[] updates)
    {
        this.AssertProjection(installed, available);
        foreach (var plugin in installed)
        {
            Assert.Same(updates.FirstOrDefault(u => ReferenceEquals(u.Plugin, plugin)), this.index.FindUpdate(plugin));
            Assert.Equal(available.Any(m => m.Name == plugin.Name && m.Testing), this.index.HasTesting(plugin.Name));
            Assert.Equal(available.Any(m => m.Name == plugin.Name && m.Feedback), this.index.AcceptsFeedback(plugin.Name));
            foreach (var repo in available.Select(m => m.Repo).Append(null))
                Assert.Same(available.FirstOrDefault(m => m.Name == plugin.Name && m.Repo == repo), this.index.FindRemote(plugin.Name, repo));
        }
    }

    private int AssertProjection(Local[] installed, Remote[] available, int[]? positions = null)
    {
        positions ??= Enumerable.Range(0, available.Length).ToArray();
        var comparisons = 0;
        var leftovers = installed.ToList();
        var expected = new List<(Remote? Manifest, Local? Plugin)>();
        foreach (var position in positions)
        {
            var manifest = available[position];
            var match = installed.FirstOrDefault(p =>
            {
                comparisons++;
                return p.Name == manifest.Name && (!manifest.ThirdParty || p.Source == manifest.Source) && !p.Dev;
            });
            if (match != null)
                leftovers.RemoveAll(p => ReferenceEquals(p, match));
            expected.Add((manifest, match));
        }

        foreach (var plugin in leftovers.Where(p => !p.Filtered))
            expected.Add((null, plugin));

        var category = new CountedList<int>(positions);
        var actual = this.index.ProjectAvailable(category, p => p.Filtered);
        Assert.Equal(positions.Length, category.Reads);
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Same(expected[i].Manifest, actual[i].RemoteManifest);
            Assert.Same(expected[i].Plugin, actual[i].LocalPlugin);
        }

        return comparisons;
    }

    private sealed record Local(string? Name, string? Source = null, bool Dev = false, bool Filtered = false);

    private sealed record Remote(
        string? Name, string? Repo = null, bool ThirdParty = false, string? Source = null, bool Testing = false, bool Feedback = false);

    private sealed record Update(Local Plugin);

    private sealed class Worker
    {
        private TaskCompletionSource? gate;
        private Action? action;

        public int Submissions { get; private set; }

        public int Builds { get; private set; }

        public int ThreadId { get; private set; }

        public Task Run(Action build)
        {
            Assert.Null(this.gate);
            this.Submissions++;
            this.action = build;
            this.gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return this.gate.Task;
        }

        public void Build()
        {
            var build = this.action!;
            this.action = null;
            Task.Run(() =>
            {
                this.ThreadId = Environment.CurrentManagedThreadId;
                this.Builds++;
                build();
            }).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }

        public void Complete(Task pending, bool fail = false)
        {
            var current = this.gate!;
            if (fail)
                current.SetException(new InvalidOperationException("Injected build failure"));
            else
            {
                if (this.action != null)
                    this.Build();
                current.SetResult();
            }

            this.gate = null;
            pending.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
    }

    private sealed class CountedList<T>(T[] items) : IReadOnlyList<T>
    {
        public int Reads { get; private set; }

        public int Count => items.Length;

        public T this[int index]
        {
            get
            {
                this.Reads++;
                return items[index];
            }
        }

        public IEnumerator<T> GetEnumerator()
        {
            for (var i = 0; i < this.Count; i++)
                yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    }
}
