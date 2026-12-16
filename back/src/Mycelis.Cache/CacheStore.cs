using System.Globalization;
using Mycelis.Index;
using Mycelis.Mesh;

namespace Mycelis.Cache;

/// <summary>
/// The store of a cache collection: items with <see cref="KeyCount"/> long keys (<see cref="DataItem.Indexes"/>, key 0
/// unique) and an opaque value, indexed by every key in copy-on-write B+trees (<see cref="IndexedCollection"/>). An
/// item's mesh key is its key 0 in invariant decimal (<see cref="KeyOf"/>).
/// <para>
/// Values live in a <see cref="ValueLog"/>: with files (<see cref="CacheFiles"/>), memory-mapped segments on disk
/// (<see cref="MappedValueLog"/>), and only the indexes are in memory; without, segments in memory. A
/// <b>generation</b> is one index with its log: a feed, a full copy and the compaction at restart build a new one and
/// switch to it, the old one is released once no reader holds it.
/// </para>
/// <para>
/// The node calls the <see cref="CollectionStore"/> members one at a time (under its lock). <see cref="SetCore"/> only
/// collects a change's entries; <see cref="Save"/> writes them to the log (saved on disk before it returns, with files),
/// then applies them to the index in one transaction and publishes it. <see cref="Read"/> is lock-free and may run on
/// any thread at any time: it sees the last published change.
/// </para>
/// </summary>
public sealed class CacheStore : CollectionStore
{
    // Entries per block when a whole generation is written.
    private const int BuildChunk = 1 << 16;

    private readonly CacheFiles? files;
    private readonly List<DataEntry> pending = [];
    private readonly List<Generation> retired = [];

    // Delete markers by key 0 (the mesh keeps them for nodes that catch up); dropped by a feed.
    private Dictionary<long, long> markers = [];
    private Generation current;
    private bool rebuild;
    private bool removed;
    private bool disposed;

    /// <summary>A store in memory.</summary>
    public CacheStore(int keyCount)
        : this(keyCount, null)
    {
    }

    internal CacheStore(int keyCount, CacheFiles? files)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keyCount, 1);
        KeyCount = keyCount;
        this.files = files;
        current = new Generation(new IndexedCollection(keyCount), new MemoryValueLog(), 0);
    }

    public int KeyCount { get; }

    /// <summary>Whether the values are in files (the store saves and restores itself).</summary>
    public override bool PersistsItself => files is not null;

    /// <summary>Bytes of values written (replaced ones included) and reserved.</summary>
    public (long Written, long Reserved) ValueBytes
    {
        get
        {
            var values = Volatile.Read(ref current).Values;
            return (values.Bytes, values.Reserved);
        }
    }

    public override int Count
    {
        get
        {
            using var read = Read();
            return read.Count;
        }
    }

    public override IReadOnlyList<DataEntry> Items
    {
        get
        {
            using var read = Read();
            return [.. read.View.Index(0).Entries().Select(e => ToEntry(read, e.Doc))];
        }
    }

    public override IReadOnlyList<DataEntry> Entries => [.. Items, .. Markers(0)];

    /// <summary>The mesh key of an item: its key 0, invariant decimal.</summary>
    public static string KeyOf(long primaryKey) => primaryKey.ToString(CultureInfo.InvariantCulture);

    /// <summary>The latest published state, kept intact until disposed: dispose it at once after use.</summary>
    public CacheRead Read()
    {
        while (true)
        {
            var generation = Volatile.Read(ref current);
            var lease = generation.Index.Read();

            // The lease is announced (a full fence) before this check, and a generation is released only once it is no
            // longer current and has no lease: either it sees this lease, or this sees the new generation.
            if (ReferenceEquals(generation, Volatile.Read(ref current)))
            {
                return new CacheRead(lease, generation.Values);
            }

            lease.Dispose();
        }
    }

    public override IReadOnlyList<DataEntry> ChangesSince(long version)
    {
        using var read = Read();
        var docs = read.View.Docs;
        var changes = new List<DataEntry>();
        for (var doc = 0; doc < docs.Count; doc++)
        {
            var location = docs.GetLocation(doc);
            if (!location.IsRemoved && location.Version > version)
            {
                changes.Add(ToEntry(read, doc));
            }
        }

        changes.AddRange(Markers(version));
        return changes;
    }

    public override DataEntry? GetEntry(string key)
    {
        if (!TryParseKey(key, out var primaryKey))
        {
            return null;
        }

        using var read = Read();
        if (read.View.TryGet(primaryKey, out var doc))
        {
            return ToEntry(read, doc);
        }

        return markers.TryGetValue(primaryKey, out var deleted) ? new DataEntry(key, deleted, null) : null;
    }

    public override bool CanPut(DataItem item) =>
        item?.Key is { } key && item.Indexes.Length == KeyCount && TryParseKey(key, out var primaryKey) && primaryKey == item.Indexes[0];

    public override void Renamed(string name) => files?.Rename(name);

    public override void Removed()
    {
        removed = true;
        if (files is null)
        {
            return;
        }

        if (files.Directory is not null)
        {
            // Garbage from now on; deleted once its files are released (Dispose), else at the next search.
            files.Forget();
        }
        else
        {
            files.DeleteAll();
        }
    }

    protected override void SetCore(DataEntry entry) => pending.Add(entry);

    protected override void ClearCore()
    {
        pending.Clear();
        rebuild = true;
    }

    protected override void Save(long version, long baseVersion)
    {
        try
        {
            ThrowIfUnusable();
            Release();
            if (rebuild || (files is not null && current.Number == 0))
            {
                // A full copy, or the first change of a store without a generation on disk yet (so it is empty): a new generation.
                var (entries, deleted) = Latest(pending);
                Install(Build(entries, deleted, version, baseVersion), deleted);
                return;
            }

            var generation = current;
            var locations = generation.Values.Write(version, baseVersion, pending);
            using var transaction = generation.Index.Begin();
            for (var i = 0; i < pending.Count; i++)
            {
                var entry = pending[i];
                TryParseKey(entry.Key, out var primaryKey);
                if (entry.Item is null)
                {
                    transaction.Delete(primaryKey);
                    markers[primaryKey] = entry.Version;
                }
                else
                {
                    transaction.Put(entry.Item.Indexes, locations[i]);
                    markers.Remove(primaryKey);
                }
            }

            transaction.Commit();
        }
        finally
        {
            pending.Clear();
            rebuild = false;
        }
    }

    protected override (long Version, long BaseVersion) RestoreCore()
    {
        if (files?.Find() is null || files.ReadCurrent() is var number && number == 0)
        {
            return (0, 0);
        }

        // Replay: the last entry of a key wins; deleted documents and markers as the log says. Keys in columns (one
        // row per key 0), not one array per item.
        var rows = new Dictionary<long, int>();
        var columns = new List<long>[KeyCount];
        for (var k = 0; k < KeyCount; k++)
        {
            columns[k] = [];
        }

        var locations = new List<DocLocation>();
        var restoredMarkers = new Dictionary<long, long>();
        var log = MappedValueLog.Open(
            files.GenerationPath(number),
            KeyCount,
            files.SegmentSize,
            files.FlushToDisk,
            (key0, itemKeys, entryVersion, location, deleted) =>
            {
                if (deleted)
                {
                    restoredMarkers[key0] = entryVersion;
                    rows.Remove(key0);
                    return;
                }

                restoredMarkers.Remove(key0);
                if (!rows.TryGetValue(key0, out var row))
                {
                    row = locations.Count;
                    rows[key0] = row;
                    locations.Add(location);
                    for (var k = 0; k < KeyCount; k++)
                    {
                        columns[k].Add(itemKeys[k]);
                    }

                    return;
                }

                locations[row] = location;
                for (var k = 0; k < KeyCount; k++)
                {
                    columns[k][row] = itemKeys[k];
                }
            },
            out var version,
            out var baseVersion);

        var live = rows.Values.Order().ToArray();
        var liveKeys = new long[KeyCount][];
        for (var k = 0; k < KeyCount; k++)
        {
            var column = columns[k];
            liveKeys[k] = [.. live.Select(row => column[row])];
            columns[k] = null!;
        }

        var liveLocations = live.Select(row => locations[row]).ToArray();
        var index = new IndexedCollection(KeyCount);
        index.Feed(liveKeys, liveLocations, keepVersions: true);
        current = new Generation(index, log, number);
        markers = restoredMarkers;
        files.DeleteGenerationsBut(number);

        // Compaction at restart only: a new generation of the live items when replaced values take most of the log.
        var liveBytes = liveLocations.Sum(l => (long)l.Length);
        if (log.Bytes - liveBytes > Math.Max(liveBytes, files.SegmentSize / 4))
        {
            Install(Build(Snapshot(), [.. markers], version, baseVersion), null);
        }

        return (version, baseVersion);
    }

    protected override CollectionFeed CreateFeed(long version) => new Feed(this, version);

    protected override void SwitchCore(CollectionFeed feed)
    {
        ThrowIfUnusable();
        Release();
        Install(Build(((Feed)feed).Built, [], feed.Version, feed.Version), []);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        retired.Add(current);

        // Readers are short: wait for them a little; a generation still read then is left to the finalizers.
        var deadline = Environment.TickCount64 + 1000;
        while (Release() && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(1);
        }

        if (removed && retired.Count == 0)
        {
            files?.TryDelete();
        }
    }

    private void ThrowIfUnusable()
    {
        if (removed || disposed)
        {
            throw new IOException("The collection's store was removed.");
        }
    }

    /// <summary>
    /// A new generation holding <paramref name="entries"/> (items, distinct keys) and the delete markers, saved before
    /// it returns; with files, a new generation folder made current.
    /// </summary>
    private Generation Build(IEnumerable<DataEntry> entries, IReadOnlyList<KeyValuePair<long, long>> deleted, long version, long baseVersion)
    {
        ValueLog values;
        var number = 0;
        string? folder = null;
        if (files is null)
        {
            values = new MemoryValueLog();
        }
        else
        {
            if (files.Directory is null)
            {
                files.CreateFresh();
            }

            number = current.Number + 1;
            folder = files.GenerationPath(number);
            CacheFiles.TryDeleteFolder(folder);
            values = MappedValueLog.Create(folder, KeyCount, files.SegmentSize, files.FlushToDisk);
        }

        try
        {
            var keys = new List<long[]>();
            var locations = new List<DocLocation>();
            var chunk = new List<DataEntry>(BuildChunk);
            foreach (var entry in entries.Concat(deleted.Select(m => new DataEntry(KeyOf(m.Key), m.Value, null))))
            {
                chunk.Add(entry);
                if (chunk.Count == BuildChunk)
                {
                    WriteChunk();
                }
            }

            // One write per chunk; the generation is complete only once current names it.
            WriteChunk(final: true);
            files?.WriteCurrent(number);
            var index = new IndexedCollection(KeyCount);
            index.Feed(Columns([.. keys]), [.. locations], keepVersions: true);
            return new Generation(index, values, number);

            void WriteChunk(bool final = false)
            {
                if (chunk.Count == 0 && !final)
                {
                    return;
                }

                var written = values.Write(version, baseVersion, chunk);
                for (var i = 0; i < chunk.Count; i++)
                {
                    if (chunk[i].Item is { } item)
                    {
                        keys.Add(item.Indexes);
                        locations.Add(written[i]);
                    }
                }

                chunk.Clear();
            }
        }
        catch
        {
            values.Dispose();
            if (folder is not null)
            {
                CacheFiles.TryDeleteFolder(folder);
            }

            throw;
        }
    }

    /// <summary>Switches to <paramref name="generation"/>; the old one is released once no reader holds it.</summary>
    private void Install(Generation generation, IReadOnlyList<KeyValuePair<long, long>>? deleted)
    {
        var old = current;
        Volatile.Write(ref current, generation);
        if (deleted is not null)
        {
            markers = deleted.ToDictionary();
        }

        retired.Add(old);
        Release();
    }

    /// <summary>Releases the retired generations no reader holds; returns whether some are still held.</summary>
    private bool Release()
    {
        for (var i = retired.Count - 1; i >= 0; i--)
        {
            var generation = retired[i];
            if (!generation.Index.HasReaders)
            {
                generation.Values.Dispose();
                if (files?.Directory is not null && generation.Number != current.Number && generation.Number > 0)
                {
                    CacheFiles.TryDeleteFolder(files.GenerationPath(generation.Number));
                }

                retired.RemoveAt(i);
            }
        }

        return retired.Count > 0;
    }

    /// <summary>The items of a change list with the last entry of each key: items, and delete markers.</summary>
    private static (List<DataEntry> Items, List<KeyValuePair<long, long>> Deleted) Latest(List<DataEntry> entries)
    {
        var last = new Dictionary<long, DataEntry>();
        foreach (var entry in entries)
        {
            TryParseKey(entry.Key, out var primaryKey);
            last[primaryKey] = entry;
        }

        return ([.. last.Values.Where(e => e.Item is not null)],
            [.. last.Where(e => e.Value.Item is null).Select(e => KeyValuePair.Create(e.Key, e.Value.Version))]);
    }

    /// <summary>The live items, each copied when enumerated (for a compaction).</summary>
    private IEnumerable<DataEntry> Snapshot()
    {
        var docs = new List<int>();
        using (var read = Read())
        {
            docs.AddRange(read.View.Index(0).Entries().Select(e => e.Doc));
        }

        foreach (var doc in docs)
        {
            using var read = Read();
            yield return ToEntry(read, doc);
        }
    }

    private long[][] Columns(long[][] rows)
    {
        var columns = new long[KeyCount][];
        for (var k = 0; k < KeyCount; k++)
        {
            columns[k] = new long[rows.Length];
            for (var i = 0; i < rows.Length; i++)
            {
                columns[k][i] = rows[i][k];
            }
        }

        return columns;
    }

    private IEnumerable<DataEntry> Markers(long after) =>
        markers.Where(m => m.Value > after).Select(m => new DataEntry(KeyOf(m.Key), m.Value, null));

    private DataEntry ToEntry(CacheRead read, int doc)
    {
        var keys = new long[KeyCount];
        for (var k = 0; k < KeyCount; k++)
        {
            keys[k] = read.View.GetKey(doc, k);
        }

        var key = KeyOf(keys[0]);
        return new DataEntry(key, read.View.GetLocation(doc).Version, new DataItem(key, keys, read.GetValue(doc).ToArray()));
    }

    /// <summary>Key 0 from a mesh key, which must be its canonical form (so one item has one key).</summary>
    private static bool TryParseKey(string key, out long primaryKey)
    {
        if (!long.TryParse(key, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out primaryKey))
        {
            return false;
        }

        Span<char> canonical = stackalloc char[20];
        return primaryKey.TryFormat(canonical, out var written, provider: CultureInfo.InvariantCulture)
            && canonical[..written].SequenceEqual(key);
    }

    /// <summary>An index with its values; <see cref="Number"/> is its folder (0: in memory, or none yet).</summary>
    private sealed record Generation(IndexedCollection Index, ValueLog Values, int Number);

    private sealed class Feed(CacheStore store, long version) : CollectionFeed(store, version)
    {
        public List<DataEntry> Built { get; } = [];

        public override int Count => Built.Count;

        // CanFeed already refused duplicate keys.
        protected override void AddCore(DataEntry entry) => Built.Add(entry);
    }
}

/// <summary>A committed state of a <see cref="CacheStore"/>, read without locks; dispose it as soon as possible.</summary>
public readonly struct CacheRead : IDisposable
{
    private readonly ReadLease lease;
    private readonly ValueLog values;

    internal CacheRead(ReadLease lease, ValueLog values)
    {
        this.lease = lease;
        this.values = values;
    }

    public CollectionView View => lease.View;

    public int Count => lease.View.Count;

    public bool TryGet(long primaryKey, out ReadOnlySpan<byte> value)
    {
        if (lease.View.TryGet(primaryKey, out var doc))
        {
            value = GetValue(doc);
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Adds the documents whose key <paramref name="keyIndex"/> is in [from, to].</summary>
    public int Find(int keyIndex, long from, long to, List<int> docs) => lease.View.Range(keyIndex, from, to, docs);

    public long GetKey(int doc, int keyIndex) => lease.View.GetKey(doc, keyIndex);

    public ReadOnlySpan<byte> GetValue(int doc) => values.Read(lease.View.GetLocation(doc));

    public void Dispose() => lease.Dispose();
}
