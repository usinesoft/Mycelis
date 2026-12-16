using Mycelis.Index;
using Mycelis.Mesh;

namespace Mycelis.Cache;

/// <summary>
/// Where the values of one generation of a <see cref="CacheStore"/> live: appended, never overwritten, so a reader of
/// an old view still finds the bytes it points to. The space of replaced values is only given back by a new
/// generation (a feed, a full copy, or the compaction at restart). One writer; readers need no lock (a value is written
/// before the view that points to it is published).
/// </summary>
internal abstract class ValueLog : IDisposable
{
    /// <summary>Bytes of values written, replaced ones included.</summary>
    public abstract long Bytes { get; }

    /// <summary>Bytes reserved (memory or files).</summary>
    public abstract long Reserved { get; }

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
/// value): the store of a node without a data directory.
/// </summary>
internal sealed class MemoryValueLog : ValueLog
{
    public const int SegmentSize = 1 << 26;

    private byte[][] segments = [];
    private int used;
    private int position;
    private long bytes;
    private long reserved;

    public override long Bytes => bytes;

    public override long Reserved => reserved;

    public override DocLocation[] Write(long version, long baseVersion, IReadOnlyList<DataEntry> entries)
    {
        var locations = new DocLocation[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Item is { } item)
            {
                locations[i] = Append(item.Value, entries[i].Version);
            }
        }

        return locations;
    }

    public override ReadOnlySpan<byte> Read(DocLocation location) =>
        Volatile.Read(ref segments)[location.Segment].AsSpan(location.Offset, location.Length);

    private DocLocation Append(ReadOnlySpan<byte> value, long version)
    {
        if (used == 0 || position + value.Length > segments[used - 1].Length)
        {
            NewSegment(Math.Max(SegmentSize, value.Length));
        }

        var segment = used - 1;
        value.CopyTo(segments[segment].AsSpan(position));
        var location = new DocLocation(segment, position, value.Length, version);
        position += value.Length;
        bytes += value.Length;
        return location;
    }

    private void NewSegment(int size)
    {
        var current = segments;
        if (used == current.Length)
        {
            var grown = new byte[Math.Max(4, used * 2)][];
            current.AsSpan(0, used).CopyTo(grown);
            current = grown;
        }

        current[used] = GC.AllocateUninitializedArray<byte>(size);
        Volatile.Write(ref segments, current);
        used++;
        position = 0;
        reserved += size;
    }
}
