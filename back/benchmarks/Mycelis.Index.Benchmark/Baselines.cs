using Mycelis.Index;

namespace Mycelis.Index.Benchmark;

/// <summary>Read-only index structures to compare lookups and memory with.</summary>
internal interface IReadIndexes
{
    string Name { get; }

    /// <summary>Length of the document with this primary key, or -1 (the location read is part of the cost).</summary>
    long Primary(long key);

    /// <summary>Sum of the lengths of the documents whose key <paramref name="keyIndex"/> is <paramref name="key"/>.</summary>
    long Secondary(int keyIndex, long key, List<int> scratch);
}

/// <summary>The B+tree collection's latest view, under a read lease per lookup.</summary>
internal sealed class BTreeIndexes(IndexedCollection collection) : IReadIndexes
{
    public string Name => "B+tree (copy-on-write)";

    public long Primary(long key)
    {
        using var lease = collection.Read();
        var view = lease.View;
        return view.TryGet(key, out var doc) ? view.GetLocation(doc).Length : -1;
    }

    public long Secondary(int keyIndex, long key, List<int> scratch)
    {
        using var lease = collection.Read();
        var view = lease.View;
        scratch.Clear();
        view.Find(keyIndex, key, scratch);
        long sum = 0;
        foreach (var doc in scratch)
        {
            sum += view.GetLocation(doc).Length;
        }

        return sum;
    }
}

/// <summary>Frozen sorted arrays per index (long keys, int docs) and a flat location array: the best case of a read-only layout.</summary>
internal sealed class SortedArrayIndexes : IReadIndexes
{
    private readonly long[][] keys;
    private readonly int[][] docs;
    private readonly DocLocation[] locations;

    public SortedArrayIndexes(DataSet data)
    {
        locations = (DocLocation[])data.Locations.Clone();
        keys = new long[data.Keys.Length][];
        docs = new int[data.Keys.Length][];
        Parallel.For(0, data.Keys.Length, k =>
        {
            keys[k] = (long[])data.Keys[k].Clone();
            docs[k] = [.. Enumerable.Range(0, data.Count)];
            Array.Sort(keys[k], docs[k]);
        });
    }

    public string Name => "sorted arrays (frozen)";

    public long Primary(long key)
    {
        var i = LowerBound(keys[0], key);
        return i < keys[0].Length && keys[0][i] == key ? locations[docs[0][i]].Length : -1;
    }

    public long Secondary(int keyIndex, long key, List<int> scratch)
    {
        var column = keys[keyIndex];
        long sum = 0;
        for (var i = LowerBound(column, key); i < column.Length && column[i] == key; i++)
        {
            sum += locations[docs[keyIndex][i]].Length;
        }

        return sum;
    }

    private static int LowerBound(long[] array, long key)
    {
        int lo = 0, hi = array.Length;
        while (lo < hi)
        {
            var mid = (int)((uint)(lo + hi) >> 1);
            if (array[mid] < key)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}

/// <summary>
/// FrozenCache's PersistentStore layout: one IndexEntry object per document shared by every index, a Dictionary for
/// the primary key, sorted long[] + IndexEntry[] for the secondary keys (OrderedIndex).
/// </summary>
internal sealed class FrozenCacheIndexes : IReadIndexes
{
    private readonly Dictionary<long, IndexEntry> primary;
    private readonly long[][] keys;
    private readonly IndexEntry[][] values;

    public FrozenCacheIndexes(DataSet data)
    {
        var entries = new IndexEntry[data.Count];
        primary = new Dictionary<long, IndexEntry>(data.Count);
        for (var i = 0; i < data.Count; i++)
        {
            var l = data.Locations[i];
            entries[i] = new IndexEntry { PrimaryKey = data.Keys[0][i], FileIndex = l.Segment, OffsetInFile = l.Offset, Length = l.Length };
            primary[data.Keys[0][i]] = entries[i];
        }

        keys = new long[data.Keys.Length][];
        values = new IndexEntry[data.Keys.Length][];
        Parallel.For(1, data.Keys.Length, k =>
        {
            keys[k] = (long[])data.Keys[k].Clone();
            values[k] = (IndexEntry[])entries.Clone();
            Array.Sort(keys[k], values[k]);
        });
    }

    public string Name => "FrozenCache layout";

    public long Primary(long key) => primary.TryGetValue(key, out var entry) ? entry.Length : -1;

    public long Secondary(int keyIndex, long key, List<int> scratch)
    {
        var column = keys[keyIndex];
        var i = Array.BinarySearch(column, key);
        if (i < 0)
        {
            return 0;
        }

        while (i > 0 && column[i - 1] == key)
        {
            i--;
        }

        long sum = 0;
        for (; i < column.Length && column[i] == key; i++)
        {
            sum += values[keyIndex][i].Length;
        }

        return sum;
    }

    private sealed class IndexEntry
    {
        public long PrimaryKey { get; init; }

        public int FileIndex { get; init; }

        public int OffsetInFile { get; init; }

        public int Length { get; init; }
    }
}
