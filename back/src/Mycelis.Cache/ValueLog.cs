using Mycelis.Index;
using Mycelis.Mesh;

namespace Mycelis.Cache;

/// <summary>One entry of a log segment (<see cref="ValueLog.Scan"/>): a put (its value's location) or a delete.</summary>
internal readonly record struct LogEntry(long Key0, long Version, DocLocation Location, bool Deleted);

/// <summary>
/// Where the values of one generation of a <see cref="CacheStore"/> live: appended, never overwritten, so a reader of
/// an old view still finds the bytes it points to. One writer; readers need no lock (a value is written before the view
/// that points to it is published).
/// <para>
/// Values go to numbered segments, appended to the last one (<see cref="Writing"/>). The space of replaced values is
/// given back segment by segment: the store copies the live entries of a segment to the end (<see cref="Scan"/>,
/// <see cref="Write"/>), then <see cref="Free"/>s it once no reader can see the old locations; a new generation (a feed,
/// a full copy, the compaction at restart) gives back everything at once. Segment numbers are never reused, so they
/// keep the log's order.
/// </para>
/// </summary>
internal abstract class ValueLog : IDisposable
{
    /// <summary>Bytes of values written, replaced ones included (freed segments not included).</summary>
    public abstract long Bytes { get; }

    /// <summary>Bytes reserved (memory or files).</summary>
    public abstract long Reserved { get; }

    /// <summary>The size of a new segment.</summary>
    public abstract int SegmentSize { get; }

    /// <summary>The numbers of the segments in use, in log order; the last one is <see cref="Writing"/>.</summary>
    public abstract IReadOnlyList<int> Segments { get; }

    /// <summary>The segment being written, -1 if none yet.</summary>
    public int Writing => Segments.Count == 0 ? -1 : Segments[^1];

    /// <summary>
    /// Bytes of a segment's entries as the compaction counts them: the values, and 16 per delete (0 for a freed
    /// segment).
    /// </summary>
    public abstract long SegmentBytes(int segment);

    /// <summary>
    /// Reads the entries of a segment that is no longer written, from <paramref name="position"/> (0: its start), up to
    /// about <paramref name="budget"/> bytes, into <paramref name="entries"/>; moves <paramref name="position"/> past
    /// them. Returns true once the end of the segment is reached.
    /// </summary>
    public abstract bool Scan(int segment, ref int position, long budget, List<LogEntry> entries);

    /// <summary>Gives back a segment that is no longer written and no reader uses (its file is deleted).</summary>
    public abstract void Free(int segment);

    /// <summary>
    /// Writes the entries of one change, which makes <paramref name="version"/> (base <paramref name="baseVersion"/>):
    /// a log that persists saves them before it returns. Returns where the value of each put is (default for a delete).
    /// Nothing is written if it throws.
    /// </summary>
    public abstract DocLocation[] Write(long version, long baseVersion, IReadOnlyList<DataEntry> entries);

    public abstract ReadOnlySpan<byte> Read(DocLocation location);

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
    }
}

/// <summary>
/// Values in memory, in large segments (one object per 64 MiB, so the garbage collector does not see one object per
/// value): the store of a node without a data directory. Each value is preceded by its key 0 (int64) and length (int32),
/// so a segment can be scanned; deletes are not kept (nothing is restored from memory).
/// </summary>
internal sealed class MemoryValueLog(int segmentSize = MemoryValueLog.DefaultSegmentSize) : ValueLog
{
    public const int DefaultSegmentSize = 1 << 26;
    private const int EntryHeader = 12;

    private readonly List<int> numbers = [];
    private byte[]?[] segments = [];
    private int[] ends = [];
    private long[] written = [];
    private int position;
    private long bytes;
    private long reserved;

    public override long Bytes => bytes;

    public override long Reserved => reserved;

    public override int SegmentSize => segmentSize;

    public override IReadOnlyList<int> Segments => numbers;

    public override long SegmentBytes(int segment) => segment < written.Length ? written[segment] : 0;

    public override DocLocation[] Write(long version, long baseVersion, IReadOnlyList<DataEntry> entries)
    {
        var locations = new DocLocation[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Item is { } item)
            {
                locations[i] = Append(item.Indexes[0], item.Value, entries[i].Version);
            }
        }

        return locations;
    }

    public override ReadOnlySpan<byte> Read(DocLocation location) =>
        Volatile.Read(ref segments)[location.Segment].AsSpan(location.Offset, location.Length);

    public override bool Scan(int segment, ref int position, long budget, List<LogEntry> entries)
    {
        var data = segments[segment]!;
        var end = ends[segment];
        var start = position;
        while (position < end && position - start < budget)
        {
            var key0 = BitConverter.ToInt64(data, position);
            var length = BitConverter.ToInt32(data, position + 8);
            entries.Add(new LogEntry(key0, 0, new DocLocation(segment, position + EntryHeader, length, 0), false));
            position += EntryHeader + length;
        }

        return position >= end;
    }

    public override void Free(int segment)
    {
        if (segment == Writing || segments[segment] is not { } data)
        {
            throw new InvalidOperationException($"Segment {segment} can not be freed.");
        }

        segments[segment] = null;
        numbers.Remove(segment);
        reserved -= data.Length;
        bytes -= written[segment];
        written[segment] = 0;
    }

    private DocLocation Append(long key0, ReadOnlySpan<byte> value, long version)
    {
        var last = Writing;
        if (last < 0 || position + EntryHeader + value.Length > segments[last]!.Length)
        {
            last = NewSegment(Math.Max(segmentSize, EntryHeader + value.Length));
        }

        var data = segments[last]!;
        BitConverter.TryWriteBytes(data.AsSpan(position), key0);
        BitConverter.TryWriteBytes(data.AsSpan(position + 8), value.Length);
        value.CopyTo(data.AsSpan(position + EntryHeader));
        var location = new DocLocation(last, position + EntryHeader, value.Length, version);
        position += EntryHeader + value.Length;
        ends[last] = position;
        written[last] += value.Length;
        bytes += value.Length;
        return location;
    }

    private int NewSegment(int size)
    {
        var number = numbers.Count == 0 ? 0 : numbers[^1] + 1;
        var current = segments;
        if (number >= current.Length)
        {
            var grown = new byte[]?[Math.Max(4, number * 2)];
            current.AsSpan().CopyTo(grown);
            current = grown;
            Array.Resize(ref ends, grown.Length);
            Array.Resize(ref written, grown.Length);
        }

        current[number] = GC.AllocateUninitializedArray<byte>(size);
        Volatile.Write(ref segments, current);
        numbers.Add(number);
        position = 0;
        reserved += size;
        return number;
    }
}
