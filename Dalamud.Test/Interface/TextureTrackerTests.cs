using System;
using System.Collections.Generic;
using System.Linq;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Internal.Windows.Data.Widgets;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Internal.Types;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public class TextureTrackerTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public void StableEntriesAreVisitedOncePerSweepIncludingAfterAnEmptyUpdate(int count)
    {
        const int limit = 2;
        var tracker = new TextureManager.TextureTracker();
        tracker.Update(0, limit);
        var entries = Enumerable.Range(0, count).Select(_ => new Entry()).ToArray();
        foreach (var entry in entries)
            tracker.Add(entry);

        var ticks = (count + limit - 1) / limit;
        for (var tick = 1; tick <= ticks * 2; tick++)
            tracker.Update(tick, limit);

        for (var i = 0; i < count; i++)
        {
            long first = 1 + (i / limit);
            Assert.Equal([first, first + ticks], entries[i].Visits);
        }
    }

    [Fact]
    public void EachRemovalConsumesOneVisitAndForcesPreviewRetirement()
    {
        var tracker = new TextureManager.TextureTracker();
        var entries = Enumerable.Range(0, 5).Select(_ => new Entry { IsReleased = true }).ToArray();
        foreach (var entry in entries)
            tracker.Add(entry);

        foreach (var remaining in new[] { 3, 1, 0 })
        {
            tracker.Update(1, 2);
            using var scope = tracker.BlameTrackerLock.EnterScope();
            Assert.Equal(remaining, tracker.Entries.Count);
            Assert.Equal(entries.Length - remaining, entries.Sum(entry => entry.Visits.Count));
        }

        Assert.All(entries, entry => Assert.Equal(long.MaxValue, Assert.Single(entry.Visits)));
    }

    [Fact]
    public void AlternatingPreviewDeadlinesDoNotRemoveLiveTags()
    {
        var tracker = new TextureManager.TextureTracker();
        var entries = Enumerable.Range(0, 6).Select(i => new Entry { Expiry = 10 + (i % 2) }).ToArray();
        foreach (var entry in entries)
            tracker.Add(entry);

        tracker.Update(10, 3);
        tracker.Update(10, 3);
        Assert.Equal([true, false, true, false, true, false], entries.Select(entry => entry.Retired));
        tracker.Update(11, 3);
        tracker.Update(11, 3);
        Assert.All(entries, entry => Assert.True(entry.Retired));
    }

    [Fact]
    public void ReleasedArrivalsCannotDisplaceSwappedEntriesFromTheCurrentSweep()
    {
        var tracker = new TextureManager.TextureTracker();
        var survivor = new Entry();
        Entry[] original = [new() { IsReleased = true }, survivor, new() { IsReleased = true }, new() { IsReleased = true }];
        foreach (var entry in original)
            tracker.Add(entry);

        var arrivals = new List<Entry>();
        for (var tick = 0; tick < original.Length; tick++)
        {
            tracker.Update(tick, 1);
            var arrival = new Entry { IsReleased = true };
            arrivals.Add(arrival);
            tracker.Add(arrival);
        }

        Assert.All(original, entry => Assert.Single(entry.Visits));
        Assert.All(arrivals, entry => Assert.Empty(entry.Visits));
        tracker.Update(10, arrivals.Count + 1);
        Assert.All(arrivals, entry => Assert.Single(entry.Visits));
        using var scope = tracker.BlameTrackerLock.EnterScope();
        Assert.Same(survivor, Assert.Single(tracker.Entries));
    }

    [Fact]
    public void SortedDiagnosticRowsExcludeReleasedTagsAcrossCompactionAndGrowth()
    {
        var tracker = new TextureManager.TextureTracker();
        var order = new List<int>();
        var first = new Entry();
        var released = new Entry { Height = 2, IsReleased = true };
        var last = new Entry { Height = 3 };
        var arrival = new Entry { Height = 4 };
        tracker.Add(first);
        tracker.Add(released);
        tracker.Add(last);

        tracker.Update(1, 1);
        CheckRows(first, last);
        var height = new ImGuiTableColumnSortSpecs { ColumnUserID = 5, SortDirection = ImGuiSortDirection.Descending };
        using (tracker.BlameTrackerLock.EnterScope())
            TexWidget.SortBlameRows(tracker.Entries, order, [height]);
        CheckRows(last, first);
        Assert.Empty(released.Visits);
        tracker.Update(2, 1);
        Assert.Equal(long.MaxValue, Assert.Single(released.Visits));
        CheckRows(last, first);
        tracker.Add(arrival);
        CheckRows(last, first, arrival);
        tracker.Update(3, 1);
        Assert.Equal(3L, Assert.Single(last.Visits));
        Assert.Single(first.Visits);
        Assert.Empty(arrival.Visits);
        first.IsReleased = true;
        CheckRows(last, arrival);

        void CheckRows(params Entry[] expected)
        {
            using var scope = tracker.BlameTrackerLock.EnterScope();
            var bytes = TexWidget.UpdateBlameRows(tracker.Entries, order);
            Assert.Equal(expected.Sum(entry => (long)entry.RawSpecs.EstimatedBytes), bytes);
            Assert.Equal(expected.Length, order.Count);
            for (var i = 0; i < order.Count; i++)
                Assert.Same(expected[i], tracker.Entries[order[i]]);
        }
    }

    [Fact]
    public void DiagnosticSortReadsEachOwnerListOnceAndRebuildsAfterFailure()
    {
        Entry[] entries = [new() { Height = 3 }, new() { Height = 2 }, new()];
        var order = new List<int>();
        var bytes = TexWidget.UpdateBlameRows(entries, order);
        TexWidget.SortBlameRows(entries, order, []);
        Assert.Equal([2, 1, 0], order);

        // Distinct heights settle this sort before the owner tie-breaker.
        var height = new ImGuiTableColumnSortSpecs { ColumnUserID = 5, SortDirection = ImGuiSortDirection.Descending };
        TexWidget.SortBlameRows(entries, order, [height]);
        Assert.Equal([0, 1, 2], order);
        Assert.All(entries, entry => Assert.Equal(1, entry.OwnerReads));

        entries[0].FailOwnerRead = true;
        Assert.Throws<InvalidOperationException>(() => TexWidget.SortBlameRows(entries, order, []));
        Assert.Empty(order);
        var total = TexWidget.UpdateBlameRows(entries, order);
        Assert.Equal([0, 1, 2], order);
        Assert.Equal(bytes, total);
    }

    [Fact]
    public void CloseRetiresBothSidesOfTheCursorAndRejectsLateArrivals()
    {
        var tracker = new TextureManager.TextureTracker();
        var visited = new Entry();
        var pending = new Entry();
        tracker.Add(visited);
        tracker.Add(pending);
        tracker.Update(1, 1);

        tracker.Close();
        tracker.Add(new Entry());
        tracker.Update(2, 1);
        Assert.Equal([1L, long.MaxValue], visited.Visits);
        Assert.Equal(long.MaxValue, Assert.Single(pending.Visits));
        using var scope = tracker.BlameTrackerLock.EnterScope();
        Assert.Empty(tracker.Entries);
    }

    private sealed class Entry : TextureManager.IBlameableDalamudTextureWrap
    {
        public List<long> Visits { get; } = [];

        public long Expiry { get; init; } = long.MaxValue;

        public bool Retired { get; private set; }

        public bool IsReleased { get; set; }

        public int DisplayIndex { get; set; } = -1;

        public nint ResourceAddress => 0;

        public string Name => string.Empty;

        public DXGI_FORMAT Format => default;

        public int OwnerReads { get; private set; }

        public bool FailOwnerRead { get; set; }

        public List<LocalPlugin> OwnerPlugins
        {
            get
            {
                this.OwnerReads++;
                return this.FailOwnerRead ? throw new InvalidOperationException() : field;
            }
        } = [];

        public RawImageSpecification RawSpecs => RawImageSpecification.Rgba32(this.Width, this.Height);

        public ImTextureID Handle => default;

        public int Width => 1;

        public int Height { get; init; } = 1;

        public IDalamudTextureWrap? TrySharePreview() => null;

        public void RetirePreview(long now)
        {
            this.Visits.Add(now);
            this.Retired |= now >= this.Expiry;
        }

        public void Dispose()
        {
        }
    }
}
