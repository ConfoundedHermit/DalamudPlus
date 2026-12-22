using System.Collections;
using System.Collections.Generic;

using LogEntry = Dalamud.Interface.Internal.Windows.ConsoleWindow.LogEntry;

namespace Dalamud.Interface.Internal.Windows;

/// <summary>
/// A rolling console history. Grow in pages so adding one batch to a new filter result
/// never copies a large array of earlier matches on the framework thread.
/// </summary>
internal sealed class ConsoleLogHistory(int size) : IReadOnlyList<LogEntry>
{
    private const int PageSize = 512;

    private readonly List<LogEntry[]> pages = [];
    private int first;

    /// <inheritdoc/>
    public int Count { get; private set; }

    /// <summary>Gets the maximum number of rows retained.</summary>
    internal int Size { get; private set; } = size;

    /// <inheritdoc/>
    public LogEntry this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)this.Count);
            var slot = (this.first + index) % this.Size;
            return this.pages[slot / PageSize][slot % PageSize];
        }
    }

    /// <inheritdoc/>
    public IEnumerator<LogEntry> GetEnumerator()
    {
        for (var i = 0; i < this.Count; i++)
            yield return this[i];
    }

    /// <inheritdoc/>
    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

    /// <summary>Appends a row, replacing the oldest row when full.</summary>
    /// <param name="entry">The new row.</param>
    internal void Add(LogEntry entry)
    {
        var slot = this.Count;
        if (this.Count == this.Size)
        {
            slot = this.first;
            this.first = (this.first + 1) % this.Size;
        }
        else
        {
            if (slot / PageSize == this.pages.Count)
                this.pages.Add(new LogEntry[PageSize]);
            this.Count++;
        }

        this.pages[slot / PageSize][slot % PageSize] = entry;
    }

    /// <summary>Releases all pages while keeping the row limit.</summary>
    internal void Clear()
    {
        this.pages.Clear();
        this.first = 0;
        this.Count = 0;
    }

    /// <summary>Retains the newest rows that fit the new limit.</summary>
    /// <param name="limit">The new row capacity.</param>
    /// <returns>This history if it can be resized in place, otherwise a replacement.</returns>
    internal ConsoleLogHistory Resize(int limit)
    {
        if (this.first == 0 && this.Count <= limit)
        {
            this.Size = limit;
            return this;
        }

        var resized = new ConsoleLogHistory(limit);
        for (var i = Math.Max(0, this.Count - limit); i < this.Count; i++)
            resized.Add(this[i]);

        return resized;
    }
}
