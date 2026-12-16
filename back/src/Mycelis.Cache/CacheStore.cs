using System.Globalization;
using Mycelis.Index;
using Mycelis.Mesh;

namespace Mycelis.Cache;

/// <summary>
/// The store of a cache collection: items with <see cref="KeyCount"/> long keys (<see cref="DataItem.Indexes"/>, key 0
/// unique) and an opaque value, indexed by every key in copy-on-write B+trees (<see cref="IndexedCollection"/>), values
/// in a <see cref="ValueLog"/>. An item's mesh key is its key 0 in invariant decimal (<see cref="KeyOf"/>).
/// <para>
/// The node calls the <see cref="CollectionStore"/> members one at a time (under its lock): each change becomes one
/// index transaction, committed in <see cref="OnChanged"/>; a full copy or a feed builds a new index and log.
/// <see cref="Read"/> is lock-free and may run on any thread at any time: it sees the last committed change.
/// </para>
/// </summary>
public sealed class CacheStore : CollectionStore
{
    // Delete markers by key 0 (the mesh keeps them for nodes that catch up); dropped by a feed.
    private readonly Dictionary<long, long> markers = [];
    private Generation current;
    private CollectionTransaction? transaction;
    private List<DataEntry>? rebuild;

    public CacheStore(int keyCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keyCount, 1);
        KeyCount = keyCount;
        current = new Generation(new IndexedCollection(keyCount), new ValueLog());
    }

    public int KeyCount { get; }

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

    /// <summary>The latest committed state, kept intact until disposed: dispose it at once after use.</summary>
    public CacheRead Read()
    {
        var generation = Volatile.Read(ref current);
        return new CacheRead(generation.Index.Read(), generation.Values);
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

    protected override void SetCore(DataEntry entry)
    {
        TryParseKey(entry.Key, out var primaryKey);
        if (entry.Item is null)
        {
            markers[primaryKey] = entry.Version;
        }
        else
        {
            markers.Remove(primaryKey);
        }

        if (rebuild is not null)
        {
            if (entry.Item is not null)
            {
                rebuild.Add(entry);
            }

            return;
        }

        transaction ??= current.Index.Begin();
        if (entry.Item is null)
        {
            transaction.Delete(primaryKey);
        }
        else
        {
            transaction.Put(entry.Item.Indexes, current.Values.Append(entry.Item.Value, entry.Version));
        }
    }

    protected override void ClearCore()
    {
        transaction?.Dispose();
        transaction = null;
        markers.Clear();
        rebuild = [];
    }

    protected override CollectionFeed CreateFeed(long version) => new Feed(this, version);

    protected override void SwitchCore(CollectionFeed feed)
    {
        transaction?.Dispose();
        transaction = null;
        markers.Clear();
        Build(((Feed)feed).Built);
    }

    protected override void OnChanged()
    {
        if (rebuild is not null)
        {
            var entries = rebuild;
            rebuild = null;
            Build(entries);
        }
        else
        {
            transaction?.Commit();
            transaction = null;
        }
    }

    /// <summary>A new index and log holding exactly <paramref name="entries"/> (items, each with its version).</summary>
    private void Build(List<DataEntry> entries)
    {
        var values = new ValueLog();
        var keys = new long[KeyCount][];
        for (var k = 0; k < KeyCount; k++)
        {
            keys[k] = new long[entries.Count];
        }

        var locations = new DocLocation[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            var item = entries[i].Item!;
            for (var k = 0; k < KeyCount; k++)
            {
                keys[k][i] = item.Indexes[k];
            }

            locations[i] = values.Append(item.Value, entries[i].Version);
        }

        var index = new IndexedCollection(KeyCount);
        index.Feed(keys, locations, keepVersions: true);
        Volatile.Write(ref current, new Generation(index, values));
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

    private sealed record Generation(IndexedCollection Index, ValueLog Values);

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
