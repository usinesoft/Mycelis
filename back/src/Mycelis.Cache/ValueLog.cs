using Mycelis.Index;

namespace Mycelis.Cache;

/// <summary>
/// The values of a cache collection, appended to large segments (one object per 64 MiB, so the garbage collector does
/// not see one object per value): the stand-in for the memory-mapped files of the product. A value is never
/// overwritten, so a reader of an old view still finds the bytes it points to; space of replaced values is only
/// given back by building a new log (a feed or a full copy), the stand-in for compaction at restart.
/// One writer; readers need no lock (a value is written before the view that points to it is published).
/// </summary>
internal sealed class ValueLog
{
    public const int SegmentSize = 1 << 26;

    private byte[][] segments = [];
    private int used;
    private int position;

    /// <summary>Bytes taken in the segments, replaced values included.</summary>
    public long Bytes { get; private set; }

    /// <summary>Bytes reserved by the segments.</summary>
    public long Reserved { get; private set; }

    public DocLocation Append(ReadOnlySpan<byte> value, long version)
    {
        if (used == 0 || position + value.Length > segments[used - 1].Length)
        {
            NewSegment(Math.Max(SegmentSize, value.Length));
        }

        var segment = used - 1;
        value.CopyTo(segments[segment].AsSpan(position));
        var location = new DocLocation(segment, position, value.Length, version);
        position += value.Length;
        Bytes += value.Length;
        return location;
    }

    public ReadOnlySpan<byte> Read(DocLocation location) =>
        Volatile.Read(ref segments)[location.Segment].AsSpan(location.Offset, location.Length);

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
        Reserved += size;
    }
}
