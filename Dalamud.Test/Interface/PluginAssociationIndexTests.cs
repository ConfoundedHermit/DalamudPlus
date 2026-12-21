using System.Collections;
using System.Collections.Generic;
using System.Linq;

using Dalamud.Interface.Internal.Windows.PluginInstaller;

using Xunit;

namespace Dalamud.Test.Interface;

public class PluginAssociationIndexTests
{
    private readonly PluginAssociationIndex<Local, Remote, Update> index = new();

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
        this.AssertProjection(installed, [available[2]]);
        this.AssertProjection(installed, []);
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
        this.Rebuild(reordered, available.Reverse(), new Update(installed[0]));
        this.AssertProjection(reordered, available);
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
        this.Rebuild(locals, remotes);

        Assert.Equal(200_000, this.AssertProjection(installed, available));
        Assert.Equal(200_000, this.AssertProjection(installed, available));
        Assert.Equal(200, locals.Reads);
        Assert.Equal(1000, remotes.Reads);
    }

    private void Rebuild(IEnumerable<Local> installed, IEnumerable<Remote> available, params Update[] updates)
        => this.index.Rebuild(
            installed.Select(p => (p, p.Name, p.Source, p.Dev)),
            available.Select(m => (m, m.Name, m.Repo, m.Testing, m.Feedback)),
            updates.Select(u => (u.Plugin, u)));

    private int AssertProjection(Local[] installed, Remote[] category)
    {
        var comparisons = 0;
        var leftovers = installed.ToList();
        var expected = new List<(Remote? Manifest, Local? Plugin)>();
        foreach (var manifest in category)
        {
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

        var locals = new CountedList<Local>(installed);
        var remotes = new CountedList<Remote>(category);
        var actual = this.index.ProjectAvailable(
            remotes.Select(m => (m, m.Name, m.ThirdParty, m.Source)), locals, p => p.Filtered);
        Assert.Equal(category.Length, remotes.Reads);
        Assert.Equal(installed.Length, locals.Reads);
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
