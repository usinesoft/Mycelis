namespace Mycelis.Index;

/// <summary>
/// One consistent state of an <see cref="IndexedCollection"/>: every index and the document table at one version.
/// Immutable while a <see cref="ReadLease"/> holds it, so any number of readers use it without locks.
/// </summary>
public sealed class CollectionView
{
    private readonly BTree[] indexes;

    internal CollectionView(long version, BTree[] indexes, DocTable docs)
    {
        Version = version;
        this.indexes = indexes;
        Docs = docs;
    }

    public long Version { get; }

    public DocTable Docs { get; }

    public int KeyCount => indexes.Length;

    /// <summary>Documents in this view.</summary>
    public int Count => Docs.Live;

    public BTree Index(int keyIndex) => indexes[keyIndex];

    /// <summary>The document whose primary key (key 0, unique) is <paramref name="primaryKey"/>.</summary>
    public bool TryGet(long primaryKey, out int doc) => indexes[0].TryGetFirst(primaryKey, out doc);

    /// <summary>Adds the documents whose key <paramref name="keyIndex"/> is <paramref name="key"/>; returns how many.</summary>
    public int Find(int keyIndex, long key, List<int> docs) => indexes[keyIndex].Find(key, docs);

    /// <summary>Adds the documents whose key <paramref name="keyIndex"/> is in [from, to]; returns how many.</summary>
    public int Range(int keyIndex, long from, long to, List<int> docs) => indexes[keyIndex].Range(from, to, docs);

    /// <summary>The docs of key <paramref name="keyIndex"/> in [from, to] that <paramref name="accept"/> takes, at most <paramref name="limit"/> (0 = all).</summary>
    public int Range(int keyIndex, long from, long to, List<int> docs, Func<int, bool>? accept, int limit) =>
        indexes[keyIndex].Range(from, to, docs, accept, limit);

    /// <summary>Visits the (key, doc) entries of key <paramref name="keyIndex"/> in [from, to], in order, until <paramref name="visit"/> returns false.</summary>
    public void Walk(int keyIndex, long from, long to, Func<long, int, bool> visit) => indexes[keyIndex].Walk(from, to, visit);

    /// <summary>How many docs have key <paramref name="keyIndex"/> in [from, to], counting no further than <paramref name="cap"/>.</summary>
    public long CountRange(int keyIndex, long from, long to, long cap) => indexes[keyIndex].CountRange(from, to, cap);

    public long GetKey(int doc, int keyIndex) => Docs.GetKey(doc, keyIndex);

    public DocLocation GetLocation(int doc) => Docs.GetLocation(doc);
}

/// <summary>
/// Documents with a fixed number of long keys, key 0 unique (the primary key), each indexed in a copy-on-write
/// <see cref="BTree"/>. Readers take a <see cref="Read"/> lease and never wait; one transaction at a time makes the
/// next view and publishes it atomically on commit.
/// </summary>
/// <remarks>
/// Node reuse: the nodes and blocks a commit replaces are retired with its version, and the next transaction reuses
/// those that no reader can still see (every lease reads that version or a later one). So a reader must hold a lease
/// for as long as it uses a view, and a lease held long delays reuse (the pool falls back to allocating).
/// </remarks>
public sealed class IndexedCollection
{
    private readonly NodePool pool;
    private readonly ReaderSlots readers;

    // Numbers of removed documents, given to new ones (changed only by the writer, at commit).
    private readonly List<int> free = [];
    private CollectionView current;
    private int writing;

    public IndexedCollection(int keyCount, int nodeCapacity = 64, int readerSlots = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keyCount, 1);
        KeyCount = keyCount;
        NodeCapacity = nodeCapacity;
        pool = new NodePool(keyCount + 3);
        readers = new ReaderSlots(readerSlots > 0 ? readerSlots : Math.Max(64, 4 * Environment.ProcessorCount));
        current = new CollectionView(0, [.. Enumerable.Range(0, keyCount).Select(_ => BTree.Empty(nodeCapacity))], DocTable.Empty(keyCount));
    }

    public int KeyCount { get; }

    public int NodeCapacity { get; }

    /// <summary>
    /// The latest view, without a lease: safe only while no transaction can commit (its nodes may be reused by the
    /// second transaction after the next one). Readers use <see cref="Read"/>.
    /// </summary>
    internal CollectionView Current => Volatile.Read(ref current);

    /// <summary>Node reuse statistics (read them while no transaction runs).</summary>
    public PoolStats Pool => new(pool.Reused, pool.Allocated, pool.Waiting, pool.Free);

    /// <summary>
    /// Whether a reader holds a lease now (a full fence first). Once the owner stopped handing out this collection (it
    /// published another one, and readers check that after <see cref="Read"/>), false means no reader will use it again.
    /// </summary>
    public bool HasReaders => readers.OldestRead() != long.MaxValue;

    /// <summary>
    /// The oldest version a reader holds now, <see cref="long.MaxValue"/> if none (a full fence first): once a commit
    /// published version v, a value of v or more means no reader can still see the views before it.
    /// </summary>
    public long OldestReadVersion => readers.OldestRead();

    /// <summary>Numbers of removed documents waiting to be given to new ones (read while no transaction runs).</summary>
    public int FreeDocNumbers => free.Count;

    /// <summary>The latest view, kept intact until the lease is disposed.</summary>
    public ReadLease Read()
    {
        var view = Volatile.Read(ref current);
        var slot = readers.Enter(view.Version);

        // The version announced must be the one read after announcing it: else the writer, which publishes before
        // reading the slots, may have missed the announcement and reclaimed the nodes of an older view.
        while (true)
        {
            var latest = Volatile.Read(ref current);
            if (latest.Version == view.Version)
            {
                return new ReadLease(readers, slot, latest);
            }

            view = latest;
            readers.Update(slot, view.Version);
        }
    }

    /// <summary>
    /// Replaces the whole content (a feed): documents numbered in input order, every index sorted and built
    /// bottom-up (in parallel). <paramref name="keys"/>[k][i] is key k of document i; key 0 must be unique. Every
    /// document gets the feed's version, or keeps the one of its location with <paramref name="keepVersions"/>.
    /// </summary>
    public CollectionView Feed(long[][] keys, ReadOnlySpan<DocLocation> locations, double fill = 0.9, bool keepVersions = false)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(keys.Length, KeyCount, nameof(keys));
        var n = locations.Length;
        if (keys.Any(column => column.Length != n))
        {
            throw new ArgumentException("Every key column needs one key per location.", nameof(keys));
        }

        Enter();
        try
        {
            var version = current.Version + 1;
            var trees = new BTree[KeyCount];
            try
            {
                Parallel.For(0, KeyCount, k => trees[k] = BuildIndex(keys[k], k == 0, fill));
            }
            catch (AggregateException e) when (e.InnerExceptions.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerExceptions[0]);
            }

            var docs = new DocTableWriter(DocTable.Empty(KeyCount));
            Span<long> row = stackalloc long[KeyCount];
            for (var i = 0; i < n; i++)
            {
                for (var k = 0; k < KeyCount; k++)
                {
                    row[k] = keys[k][i];
                }

                docs.Add(row, keepVersions ? locations[i] : locations[i] with { Version = version });
            }

            var view = new CollectionView(version, trees, docs.Commit());
            Interlocked.Exchange(ref current, view);
            free.Clear();
            return view;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Starts the next transaction; only one at a time.</summary>
    public CollectionTransaction Begin()
    {
        Enter();
        pool.Reclaim(readers.OldestRead());
        return new CollectionTransaction(this, current, pool, free);
    }

    internal void Publish(CollectionView view, List<object> retired)
    {
        // A full fence: the new view is visible before the next transaction reads the reader slots.
        Interlocked.Exchange(ref current, view);
        pool.Retire(view.Version, retired);
        Exit();
    }

    internal void Abandon(List<object> retired)
    {
        pool.Discard(retired);
        Exit();
    }

    internal void Exit() => Volatile.Write(ref writing, 0);

    private void Enter()
    {
        if (Interlocked.Exchange(ref writing, 1) != 0)
        {
            throw new InvalidOperationException("Another transaction or feed is in progress.");
        }
    }

    private BTree BuildIndex(long[] column, bool unique, double fill)
    {
        var keys = (long[])column.Clone();
        var docs = new int[keys.Length];
        for (var i = 0; i < docs.Length; i++)
        {
            docs[i] = i;
        }

        Array.Sort(keys, docs);

        // Array.Sort is not stable: order the docs of each run of equal keys.
        for (int start = 0, end; start < keys.Length; start = end)
        {
            end = start + 1;
            while (end < keys.Length && keys[end] == keys[start])
            {
                end++;
            }

            if (end - start > 1)
            {
                if (unique)
                {
                    throw new ArgumentException($"Primary key {keys[start]} is not unique.", nameof(column));
                }

                Array.Sort(docs, start, end - start);
            }
        }

        return BTree.Build(keys, docs, NodeCapacity, fill);
    }
}

/// <summary>
/// Changes to an <see cref="IndexedCollection"/>, invisible to readers until <see cref="Commit"/> publishes them
/// all at once. Dispose without commit to abandon them.
/// </summary>
public sealed class CollectionTransaction : IDisposable
{
    private readonly IndexedCollection owner;
    private readonly BTreeWriter[] indexes;
    private readonly DocTableWriter docs;
    private readonly List<object> retired;
    private readonly long[] oldKeys;
    private bool done;

    internal CollectionTransaction(IndexedCollection owner, CollectionView view, NodePool pool, List<int> free)
    {
        this.owner = owner;
        Version = view.Version + 1;
        var replaced = pool.RentList();
        retired = replaced;
        indexes = [.. Enumerable.Range(0, view.KeyCount).Select(k => new BTreeWriter(view.Index(k), pool, replaced))];
        docs = new DocTableWriter(view.Docs, pool, replaced, free);
        oldKeys = new long[view.KeyCount];
    }

    /// <summary>The version this transaction makes.</summary>
    public long Version { get; }

    /// <summary>B-tree nodes plus document chunks and pages copied so far (cost measure).</summary>
    public long BlocksCopied => indexes.Sum(w => w.NodesCopied) + docs.BlocksCopied;

    /// <summary>Inserts the document, or replaces the one with the same primary key (keys[0]). True if new.</summary>
    public bool Put(ReadOnlySpan<long> keys, int segment, int offset, int length) =>
        Put(keys, new DocLocation(segment, offset, length, Version));

    /// <summary>As <see cref="Put(ReadOnlySpan{long}, int, int, int)"/>, with the location's own version (e.g. the owner's numbering).</summary>
    public bool Put(ReadOnlySpan<long> keys, DocLocation location)
    {
        ObjectDisposedException.ThrowIf(done, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(keys.Length, indexes.Length, nameof(keys));
        ArgumentOutOfRangeException.ThrowIfNegative(location.Length, nameof(location));

        if (indexes[0].TryGetFirst(keys[0], out var doc))
        {
            for (var k = 1; k < indexes.Length; k++)
            {
                var old = docs.GetKey(doc, k);
                if (old != keys[k])
                {
                    indexes[k].Delete(old, doc);
                    indexes[k].Insert(keys[k], doc);
                }
            }

            docs.Set(doc, keys, location);
            return false;
        }

        doc = docs.Add(keys, location);
        for (var k = 0; k < indexes.Length; k++)
        {
            indexes[k].Insert(keys[k], doc);
        }

        return true;
    }

    /// <summary>The document with this primary key as this transaction sees it, and its location.</summary>
    public bool TryGetLocation(long primaryKey, out int doc, out DocLocation location)
    {
        ObjectDisposedException.ThrowIf(done, this);
        if (indexes[0].TryGetFirst(primaryKey, out doc))
        {
            location = docs.GetLocation(doc);
            return true;
        }

        location = default;
        return false;
    }

    /// <summary>Key <paramref name="keyIndex"/> of a document as this transaction sees it.</summary>
    public long GetKey(int doc, int keyIndex)
    {
        ObjectDisposedException.ThrowIf(done, this);
        return docs.GetKey(doc, keyIndex);
    }

    /// <summary>Moves a document's bytes (e.g. a compaction): replaces its location, keys and indexes unchanged.</summary>
    public void SetLocation(int doc, DocLocation location)
    {
        ObjectDisposedException.ThrowIf(done, this);
        docs.SetLocation(doc, location);
    }

    /// <summary>Removes the document with this primary key; false if there is none. Its number goes to a later new document.</summary>
    public bool Delete(long primaryKey)
    {
        ObjectDisposedException.ThrowIf(done, this);
        if (!indexes[0].TryGetFirst(primaryKey, out var doc))
        {
            return false;
        }

        for (var k = 0; k < indexes.Length; k++)
        {
            oldKeys[k] = docs.GetKey(doc, k);
        }

        for (var k = 0; k < indexes.Length; k++)
        {
            indexes[k].Delete(oldKeys[k], doc);
        }

        docs.Remove(doc, Version);
        return true;
    }

    /// <summary>Publishes every change as one new view.</summary>
    public CollectionView Commit()
    {
        ObjectDisposedException.ThrowIf(done, this);
        done = true;
        var view = new CollectionView(Version, [.. indexes.Select(w => w.Commit())], docs.Commit());
        owner.Publish(view, retired);
        return view;
    }

    public void Dispose()
    {
        if (!done)
        {
            done = true;
            owner.Abandon(retired);
        }
    }
}

/// <summary>
/// Node reuse: <paramref name="Reused"/> nodes and blocks taken from the pool, <paramref name="Allocated"/> made new
/// because it was empty, <paramref name="Waiting"/> retired but maybe still seen by a reader, <paramref name="Free"/>
/// ready for reuse.
/// </summary>
public readonly record struct PoolStats(long Reused, long Allocated, long Waiting, int Free);
