using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Threading;

namespace Dalamud.Utility.Timing;

/// <summary>Time-ordered records stored in immutable blocks that successive reads can share.</summary>
internal sealed class FrameTimingHistory : IReadOnlyList<FrameTimingRecord>
{
    // Limit block size when a 50 ms time bucket contains a burst of records.
    private const int MaxBlockRecords = 512;
    private static readonly FrameTimingHistory Empty = new([], 0);

    private readonly FrameTimingRecord[]? captureRecords;

    private FrameTimingHistory(ImmutableArray<ReadOnlyMemory<FrameTimingRecord>> blocks, int length, FrameTimingRecord[]? captureRecords = null)
    {
        this.Blocks = blocks;
        this.Length = length;
        this.captureRecords = captureRecords;
    }

    /// <summary>Gets the total number of records.</summary>
    public int Length { get; }

    /// <inheritdoc/>
    public int Count => this.Length;

    /// <summary>Gets the immutable blocks in time order.</summary>
    internal ImmutableArray<ReadOnlyMemory<FrameTimingRecord>> Blocks { get; }

    /// <summary>Gets the same detached array as a span for collector validation without copying the blocks.</summary>
    internal ReadOnlySpan<FrameTimingRecord> CaptureRows =>
        this.captureRecords is not null || this.Length == 0 ? this.captureRecords : throw new InvalidOperationException("Expected frozen records.");

    /// <inheritdoc/>
    public FrameTimingRecord this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            foreach (var block in this.Blocks)
            {
                if (index < block.Length)
                    return block.Span[index];

                index -= block.Length;
            }

            throw new ArgumentOutOfRangeException(nameof(index));
        }
    }

    /// <inheritdoc/>
    public IEnumerator<FrameTimingRecord> GetEnumerator()
    {
        foreach (var block in this.Blocks)
        {
            for (var i = 0; i < block.Length; i++)
                yield return block.Span[i];
        }
    }

    /// <inheritdoc/>
    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

    /// <summary>Transfers the detached, sorted capture array into bounded slices for cancellable analysis.</summary>
    /// <param name="records">A private array of capture records in chronological order.</param>
    /// <param name="cancellationToken">Cancels construction between slices.</param>
    /// <returns>An immutable history backed by the supplied array, or the shared empty history.</returns>
    /// <remarks>The caller relinquishes the array. Live ring storage must never enter this path.</remarks>
    internal static FrameTimingHistory TakeOwnership(FrameTimingRecord[] records, CancellationToken cancellationToken)
    {
        if (records.Length == 0)
            return Empty;

        var blocks = ImmutableArray.CreateBuilder<ReadOnlyMemory<FrameTimingRecord>>((records.Length + MaxBlockRecords - 1) / MaxBlockRecords);
        for (var i = 0; i < records.Length; i += MaxBlockRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            blocks.Add(records.AsMemory(i, Math.Min(MaxBlockRecords, records.Length - i)));
        }

        return new(blocks.MoveToImmutable(), records.Length, records);
    }

    /// <summary>Copies records into immutable blocks and reuses matching blocks from the previous read.</summary>
    /// <param name="records">The records in time order.</param>
    /// <param name="previous">The previous history for the same session, if available.</param>
    /// <param name="clockFrequency">The raw clock frequency when reading a capture from another host.</param>
    /// <returns>The immutable history.</returns>
    internal static FrameTimingHistory Create(ReadOnlySpan<FrameTimingRecord> records, FrameTimingHistory? previous, long? clockFrequency = null)
    {
        if (records.IsEmpty)
            return Empty;

        // A live read retaining even one capture slice would keep the entire frozen array alive.
        if (previous?.captureRecords is not null)
            previous = null;

        var blockTicks = Math.Max(1, (clockFrequency ?? Stopwatch.Frequency) / 20);
        var previousBlocks = previous?.Blocks ?? [];
        var blocks = ImmutableArray.CreateBuilder<ReadOnlyMemory<FrameTimingRecord>>(previousBlocks.Length);
        var previousIndex = 0;
        var unchanged = true;
        var length = records.Length;
        while (!records.IsEmpty)
        {
            // Use fixed clock buckets so evicting older records leaves later buckets aligned.
            var bucket = records[0].StartTick / blockTicks;
            var count = 1;
            while (count < Math.Min(records.Length, MaxBlockRecords) && records[count].StartTick / blockTicks == bucket)
                count++;

            while (previousIndex < previousBlocks.Length && previousBlocks[previousIndex].Span[0].StartTick / blockTicks < bucket)
                previousIndex++;

            var block = records[..count];
            if (previousIndex < previousBlocks.Length && previousBlocks[previousIndex].Span[0].StartTick / blockTicks == bucket)
            {
                var candidate = previousBlocks[previousIndex++];
                if (block.SequenceEqual(candidate.Span))
                {
                    unchanged &= previousIndex == blocks.Count + 1;
                    blocks.Add(candidate);
                    records = records[count..];
                    continue;
                }
            }

            unchanged = false;
            blocks.Add(block.ToArray());
            records = records[count..];
        }

        return previous is not null && unchanged && blocks.Count == previousBlocks.Length
                   ? previous
                   : new(blocks.DrainToImmutable(), length);
    }
}
