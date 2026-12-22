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
/// <para>
/// <b>Compaction while serving.</b> The store counts the live bytes of each segment. While the garbage exceeds the
/// live bytes (the files are more than twice the data), every change also takes a step of compaction, in proportion to
/// what it wrote: it picks the closed segment with the most garbage (at least half of it, and a quarter of a segment),
/// scans part of it, copies its live entries to the end of the log (same keys and versions) and
/// points their documents there, in the change's own transaction. Once a segment is scanned it is freed (file deleted)
/// as soon as no reader can see a view older than its last move. A delete entry is copied while it is the key's mesh
/// marker, or while an older segment (which may hold a put of that key) still exists; so the replay at restart, where
/// the highest version of a key wins (the later entry on a tie: a moved copy), never brings a deleted item back.
/// </para>
/// </summary>
public sealed class CacheStore : CollectionStore
{
    // Entries per block when a whole generation is written.
    private const int BuildChunk = 1 << 16;

    // Least bytes a compaction step scans, and how many per byte a change writes (garbage is at least half of a victim,
    // so this frees at least what the change made).
    private const long MinStep = 64 * 1024;
    private const int StepFactor = 2;

    private readonly CacheFiles? files;
    private readonly int memorySegmentSize;
    private readonly List<DataEntry> pending = [];
    private readonly List<Generation> retired = [];

    // Delete markers by key 0 (the mesh keeps them for nodes that catch up); dropped by a feed.
    private Dictionary<long, long> markers = [];
    private Generation current;

    // The last generation number given to a builder (generations are built aside, a feed while a change goes on).
    private int lastNumber;
    private bool rebuild;
    private bool removed;
    private bool disposed;

    /// <summary>A store in memory.</summary>
    public CacheStore(int keyCount)
        : this(keyCount, null)
    {
    }

    internal CacheStore(int keyCount, CacheFiles? files, int memorySegmentSize = MemoryValueLog.DefaultSegmentSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keyCount, 1);
        KeyCount = keyCount;
        this.files = files;
        this.memorySegmentSize = memorySegmentSize;
        current = new Generation(new IndexedCollection(keyCount), new MemoryValueLog(memorySegmentSize), 0);
    }

    public int KeyCount { get; }

    /// <summary>Whether the values are in files (the store saves and restores itself).</summary>
    public override bool PersistsItself => files is not null;

    /// <summary>
    /// Bytes of the log's entries (values, replaced ones included until compacted, and 16 per delete) and bytes reserved.
    /// </summary>
    public (long Written, long Reserved) ValueBytes
    {
        get
        {
            var values = Volatile.Read(ref current).Values;
            return (values.Bytes, values.Reserved);
        }
    }

    /// <summary>Segments of values in use (memory or files).</summary>
    public int ValueSegments => Volatile.Read(ref current).Values.Segments.Count;

    /// <summary>Segments compacted and freed since the store opened its current generation.</summary>
    public int SegmentsFreed => Volatile.Read(ref current).Freed;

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

    /// <summary>
    /// A copy read lazily from a snapshot (a read lease held until the copy is disposed): items in document order, then
    /// the delete markers, copied now. While it is held, replaced index nodes are not reused and compacted segments not
    /// freed: dispose it as soon as it is read.
    /// </summary>
    public override CollectionCopy OpenCopy(long? since)
    {
        var read = Read();
        var marks = Markers(since ?? 0).ToList();
        return new CollectionCopy(
            () => (since is null ? read.Count : CountSince(read, since.Value)) + marks.Count, Copy(read, since, marks), new Lease(read));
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

    /// <summary>From the index only: the value is not read.</summary>
    public override long? VersionOf(string key)
    {
        if (!TryParseKey(key, out var primaryKey))
        {
            return null;
        }

        using var read = Read();
        return read.View.TryGet(primaryKey, out var doc) ? read.View.GetLocation(doc).Version : null;
    }

    public override bool HasMarkersUpTo(long version) => markers.Values.Any(v => v <= version);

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
            FreeSegments(generation);
            var bytesBefore = generation.Values.Bytes;
            var locations = generation.Values.Write(version, baseVersion, pending);
            using var transaction = generation.Index.Begin();
            for (var i = 0; i < pending.Count; i++)
            {
                var entry = pending[i];
                TryParseKey(entry.Key, out var primaryKey);
                if (transaction.TryGetLocation(primaryKey, out _, out var previous))
                {
                    generation.Dead(previous);
                }

                if (entry.Item is null)
                {
                    transaction.Delete(primaryKey);
                    markers[primaryKey] = entry.Version;
                }
                else
                {
                    transaction.Put(entry.Item.Indexes, locations[i]);
                    generation.AddLive(locations[i]);
                    markers.Remove(primaryKey);
                }
            }

            Compact(generation, transaction, Math.Max(MinStep, StepFactor * (generation.Values.Bytes - bytesBefore)), version, baseVersion);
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

        // Replay: the highest version of a key wins, the later entry on a tie (a compaction moves entries to the end of
        // the log with their version); deleted documents and markers as the log says. Keys in columns (one row per key
        // 0), not one array per item.
        var rows = new Dictionary<long, int>();
        var columns = new List<long>[KeyCount];
        for (var k = 0; k < KeyCount; k++)
        {
            columns[k] = [];
        }

        var locations = new List<DocLocation>();
        var deletedAt = new Dictionary<long, long>();
        lastNumber = Math.Max(lastNumber, number);
        var log = MappedValueLog.Open(
            files.GenerationPath(number),
            KeyCount,
            files.SegmentSize,
            files.FlushToDisk,
            (key0, itemKeys, entryVersion, location, deleted) =>
            {
                var exists = rows.TryGetValue(key0, out var row);
                if ((exists && locations[row].Version > entryVersion) || (deletedAt.TryGetValue(key0, out var gone) && gone > entryVersion))
                {
                    return;
                }

                if (deleted)
                {
                    deletedAt[key0] = entryVersion;
                    rows.Remove(key0);
                    return;
                }

                deletedAt.Remove(key0);
                if (!exists)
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
        current = new Generation(index, log, number, liveLocations);

        // Deletes at or below the base version are no longer markers (a purge or a feed passed them).
        markers = deletedAt.Where(d => d.Value > baseVersion).ToDictionary();
        files.DeleteGenerationsBut(number);

        // Compaction at restart only: a new generation of the live items when replaced values take most of the log.
        var liveBytes = liveLocations.Sum(l => (long)l.Length);
        if (log.Bytes - liveBytes > Math.Max(liveBytes, files.SegmentSize / 4))
        {
            Install(Build(Snapshot(), [.. markers], version, baseVersion), null);
        }

        return (version, baseVersion);
    }

    protected override int PurgeCore(long floor)
    {
        ThrowIfUnusable();
        var old = markers.Where(m => m.Value <= floor).Select(m => m.Key).ToList();
        if (files is not null && current.Number > 0)
        {
            // The new base version, saved before the markers go: the replay leaves out the deletes at or below it.
            current.Values.Write(Version, floor, []);
        }

        foreach (var key in old)
        {
            markers.Remove(key);
        }

        return old.Count;
    }

    protected override CollectionFeed CreateFeed(long version, long baseVersion) => new Feed(this, version, baseVersion);

    protected override void SwitchCore(CollectionFeed feed)
    {
        ThrowIfUnusable();
        Release();
        var (generation, deleted) = ((Feed)feed).Builder.Finish();
        Install(generation, deleted);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        FreeSegments(current);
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
        using var builder = new Builder(this, version, baseVersion);
        foreach (var entry in entries.Concat(deleted.Select(m => new DataEntry(KeyOf(m.Key), m.Value, null))))
        {
            builder.Add(entry);
        }

        builder.Complete();
        return builder.Finish().Generation;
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

    /// <summary>
    /// A step of compaction in <paramref name="transaction"/> (after the change's own operations): scans about
    /// <paramref name="budget"/> bytes of the segment being compacted (picks one if none), copies its live entries to the
    /// end of the log and moves their documents there. A segment fully scanned is freed later (<see cref="FreeSegments"/>).
    /// If the copy can not be written, the step is skipped (the next change tries again).
    /// </summary>
    private void Compact(Generation generation, CollectionTransaction transaction, long budget, long version, long baseVersion)
    {
        var values = generation.Values;
        if (generation.Victim < 0 && !generation.PickVictim())
        {
            return;
        }

        var victim = generation.Victim;
        var scanned = new List<LogEntry>();
        var position = generation.Cursor;
        var done = values.Scan(victim, ref position, budget, scanned);

        // An older segment may hold a put of a deleted key: its delete entry must stay until no such segment exists.
        var oldest = values.Segments[0] == victim;
        var copies = new List<DataEntry>();
        var moves = new List<(int Doc, DocLocation From)>();
        foreach (var entry in scanned)
        {
            var live = transaction.TryGetLocation(entry.Key0, out var doc, out var location);
            if (!entry.Deleted)
            {
                if (live && location.Segment == victim && location.Offset == entry.Location.Offset)
                {
                    var keys = new long[KeyCount];
                    for (var k = 0; k < KeyCount; k++)
                    {
                        keys[k] = transaction.GetKey(doc, k);
                    }

                    var key = KeyOf(entry.Key0);
                    copies.Add(new DataEntry(key, location.Version, new DataItem(key, keys, values.Read(location).ToArray())));
                    moves.Add((doc, location));
                }
            }
            else if (!live && (markers.TryGetValue(entry.Key0, out var marker) ? marker == entry.Version : !oldest))
            {
                copies.Add(new DataEntry(KeyOf(entry.Key0), entry.Version, null));
                moves.Add((-1, default));
            }
        }

        if (copies.Count > 0)
        {
            DocLocation[] moved;
            try
            {
                moved = values.Write(version, baseVersion, copies);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return;
            }

            for (var i = 0; i < copies.Count; i++)
            {
                if (moves[i].Doc >= 0)
                {
                    transaction.SetLocation(moves[i].Doc, moved[i]);
                    generation.Dead(moves[i].From);
                    generation.AddLive(moved[i]);
                }
            }
        }

        generation.Cursor = position;
        if (done)
        {
            // Freed once no reader holds a view older than this transaction's (the last that pointed into it).
            generation.Freeing.Add((victim, transaction.Version));
            generation.Victim = -1;
            generation.Cursor = 0;
            generation.Recheck();
        }
    }

    /// <summary>Frees the compacted segments of <paramref name="generation"/> that no reader can see any more.</summary>
    private static void FreeSegments(Generation generation)
    {
        if (generation.Freeing.Count == 0)
        {
            return;
        }

        var oldestRead = generation.Index.OldestReadVersion;
        for (var i = generation.Freeing.Count - 1; i >= 0; i--)
        {
            var (segment, version) = generation.Freeing[i];
            if (oldestRead >= version)
            {
                try
                {
                    generation.Values.Free(segment);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Its file stays: the replay at restart finds the moved copies later in the log, and they win.
                }

                generation.Live.Remove(segment);
                generation.Freeing.RemoveAt(i);
                generation.Freed++;
            }
        }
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

    private static int CountSince(CacheRead read, long since)
    {
        var docs = read.View.Docs;
        var count = 0;
        for (var doc = 0; doc < docs.Count; doc++)
        {
            var location = docs.GetLocation(doc);
            count += !location.IsRemoved && location.Version > since ? 1 : 0;
        }

        return count;
    }

    private IEnumerable<DataEntry> Copy(CacheRead read, long? since, List<DataEntry> marks)
    {
        var docs = read.View.Docs;
        for (var doc = 0; doc < docs.Count; doc++)
        {
            var location = docs.GetLocation(doc);
            if (!location.IsRemoved && (since is null || location.Version > since))
            {
                yield return ToEntry(read, doc);
            }
        }

        foreach (var mark in marks)
        {
            yield return mark;
        }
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
    private sealed class Generation
    {
        // A segment is checked for compaction once this much garbage was made since the last look.
        private long deadSinceCheck = long.MaxValue / 2;

        public Generation(IndexedCollection index, ValueLog values, int number, IEnumerable<DocLocation>? live = null)
        {
            Index = index;
            Values = values;
            Number = number;
            foreach (var location in live ?? [])
            {
                AddLive(location);
            }
        }

        public IndexedCollection Index { get; }

        public ValueLog Values { get; }

        public int Number { get; }

        /// <summary>Bytes of live values per segment.</summary>
        public Dictionary<int, long> Live { get; } = [];

        /// <summary>Bytes of live values in all.</summary>
        public long TotalLive { get; private set; }

        /// <summary>The segment being compacted (-1: none), and where its scan is.</summary>
        public int Victim { get; set; } = -1;

        public int Cursor { get; set; }

        /// <summary>Segments compacted, and the version from which no view points into them.</summary>
        public List<(int Segment, long Version)> Freeing { get; } = [];

        public int Freed { get; set; }

        /// <summary>Looks for another segment to compact at the next step.</summary>
        public void Recheck() => deadSinceCheck = long.MaxValue / 2;

        public void AddLive(DocLocation location)
        {
            Live[location.Segment] = Live.GetValueOrDefault(location.Segment) + location.Length;
            TotalLive += location.Length;
        }

        public void Dead(DocLocation location)
        {
            if (!location.IsRemoved)
            {
                Live[location.Segment] = Live.GetValueOrDefault(location.Segment) - location.Length;
                TotalLive -= location.Length;
                deadSinceCheck += location.Length;
            }
        }

        /// <summary>
        /// Picks the closed segment with the most garbage, if the garbage exceeds the live bytes and that segment is worth
        /// compacting.
        /// </summary>
        public bool PickVictim()
        {
            var least = Values.SegmentSize / 4;
            if (deadSinceCheck < least / 4 || Values.Bytes - TotalLive < Math.Max(TotalLive, least))
            {
                return false;
            }

            deadSinceCheck = 0;
            var (best, bestDead) = (-1, 0L);
            foreach (var segment in Values.Segments)
            {
                var written = Values.SegmentBytes(segment);
                var dead = written - Live.GetValueOrDefault(segment);
                if (segment != Values.Writing && dead >= least && dead * 2 >= written && dead > bestDead && !Freeing.Exists(f => f.Segment == segment))
                {
                    (best, bestDead) = (segment, dead);
                }
            }

            Victim = best;
            Cursor = 0;
            return best >= 0;
        }
    }

    /// <summary>A feed or a full copy: a new generation built aside (<see cref="Builder"/>).</summary>
    private sealed class Feed(CacheStore store, long version, long baseVersion) : CollectionFeed(store, version, baseVersion)
    {
        public Builder Builder { get; } = new(store, version, baseVersion);

        public override int Count => Builder.Count;

        protected override void AddCore(DataEntry entry) => Builder.Add(entry);

        protected override void CompleteCore() => Builder.Complete();

        protected override void Abort() => Builder.Dispose();
    }

    /// <summary>
    /// Builds a generation aside, entry by entry, without touching the store: values written to a new log (with files, a
    /// new generation folder) in blocks of <see cref="BuildChunk"/> entries, keys gathered in columns, the index built at
    /// <see cref="Complete"/> (a key 0 added twice throws there). <see cref="Finish"/> makes it current on disk; a builder
    /// disposed before that deletes what it wrote.
    /// </summary>
    private sealed class Builder(CacheStore store, long version, long baseVersion) : IDisposable
    {
        private readonly List<long>[] keys = [.. Enumerable.Range(0, store.KeyCount).Select(_ => new List<long>())];
        private readonly List<DocLocation> locations = [];
        private readonly List<DataEntry> chunk = [];
        private readonly List<KeyValuePair<long, long>> deleted = [];
        private ValueLog? values;
        private string? folder;
        private int number;
        private IndexedCollection? index;
        private bool finished;

        /// <summary>Items added (delete markers not included).</summary>
        public int Count { get; private set; }

        public void Add(DataEntry entry)
        {
            ObjectDisposedException.ThrowIf(finished, this);
            TryParseKey(entry.Key, out var primaryKey);
            if (entry.IsDeleted)
            {
                deleted.Add(KeyValuePair.Create(primaryKey, entry.Version));
            }
            else
            {
                Count++;
            }

            chunk.Add(entry);
            if (chunk.Count == BuildChunk)
            {
                Write();
            }
        }

        public void Complete()
        {
            ObjectDisposedException.ThrowIf(finished, this);
            if (index is not null)
            {
                return;
            }

            // The last block (empty if need be: it carries the version and base version).
            Write();
            var columns = new long[keys.Length][];
            for (var k = 0; k < keys.Length; k++)
            {
                columns[k] = [.. keys[k]];
                keys[k].Clear();
                keys[k].TrimExcess();
            }

            var built = new IndexedCollection(store.KeyCount);
            built.Feed(columns, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(locations), keepVersions: true);
            index = built;
        }

        /// <summary>Makes the generation current on disk (once complete) and hands it over, with its delete markers.</summary>
        public (Generation Generation, List<KeyValuePair<long, long>> Deleted) Finish()
        {
            Complete();
            store.files?.WriteCurrent(number);
            finished = true;
            return (new Generation(index!, values!, number, locations), deleted);
        }

        public void Dispose()
        {
            if (finished)
            {
                return;
            }

            finished = true;
            values?.Dispose();
            if (folder is not null)
            {
                CacheFiles.TryDeleteFolder(folder);
            }
        }

        private void Write()
        {
            values ??= Open();
            var written = values.Write(version, baseVersion, chunk);
            for (var i = 0; i < chunk.Count; i++)
            {
                if (chunk[i].Item is { } item)
                {
                    for (var k = 0; k < keys.Length; k++)
                    {
                        keys[k].Add(item.Indexes[k]);
                    }

                    locations.Add(written[i]);
                }
            }

            chunk.Clear();
        }

        private ValueLog Open()
        {
            if (store.files is not { } files)
            {
                return new MemoryValueLog(store.memorySegmentSize);
            }

            lock (files)
            {
                if (files.Directory is null)
                {
                    files.CreateFresh();
                }

                number = Interlocked.Increment(ref store.lastNumber);
            }

            folder = files.GenerationPath(number);
            CacheFiles.TryDeleteFolder(folder);
            return MappedValueLog.Create(folder, store.KeyCount, files.SegmentSize, files.FlushToDisk);
        }
    }

    /// <summary>A read lease released once, whatever the number of disposals.</summary>
    private sealed class Lease(CacheRead read) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                read.Dispose();
            }
        }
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

    /// <summary>The value and version (of the change that put it) of the item whose key 0 is <paramref name="primaryKey"/>.</summary>
    public bool TryGet(long primaryKey, out ReadOnlySpan<byte> value, out long version)
    {
        if (lease.View.TryGet(primaryKey, out var doc))
        {
            value = GetValue(doc);
            version = lease.View.GetLocation(doc).Version;
            return true;
        }

        value = default;
        version = 0;
        return false;
    }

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

    /// <summary>
    /// Adds the documents that meet <paramref name="query"/>, in its order and up to its limit (see <see cref="CacheQuery"/>).
    /// Every key index must be below <see cref="CollectionView.KeyCount"/>.
    /// </summary>
    public void Query(CacheQuery query, List<int> docs)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(docs);
        var view = lease.View;
        var orderKey = query.OrderKey;
        if (Plan(view, query, null) is not var (driver, accept))
        {
            return;
        }

        if (driver.KeyIndex == orderKey)
        {
            view.Range(driver.KeyIndex, driver.From, driver.To, docs, accept, query.Limit);
            return;
        }

        // Walked by another key: every match, then the query's order (key, then document number, as an index walk).
        var start = docs.Count;
        view.Range(driver.KeyIndex, driver.From, driver.To, docs, accept, 0);
        var found = docs.GetRange(start, docs.Count - start).Select(doc => (Key: view.GetKey(doc, orderKey), Doc: doc)).ToArray();
        Array.Sort(found);
        docs.RemoveRange(start, docs.Count - start);
        var take = query.Limit > 0 ? Math.Min(query.Limit, found.Length) : found.Length;
        for (var i = 0; i < take; i++)
        {
            docs.Add(found[i].Doc);
        }
    }

    /// <summary>
    /// Adds one page of <paramref name="request"/>'s items to <paramref name="docs"/> (see <see cref="CachePageRequest"/>:
    /// after its cursor, by order key then key 0, at most its item count and about its byte count, one item at least);
    /// returns whether more may follow, and <paramref name="next"/>, the cursor of the last item added.
    /// </summary>
    public bool QueryPage(CachePageRequest request, List<int> docs, out CacheCursor next)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(docs);
        var view = lease.View;
        var orderKey = request.Query.OrderKey;
        var after = request.After;
        var maxBytes = Math.Min(request.MaxBytes, CachePageRequest.MaxPageBytes);
        next = after ?? default;
        if (Plan(view, request.Query, after) is not var (driver, accept))
        {
            return false;
        }

        // (order key, key 0, doc) of the candidates; the page is their first ones in that order.
        var found = new List<(long Key, long Id, int Doc)>();
        var more = false;
        if (driver.KeyIndex == orderKey)
        {
            // In index order, but by doc among equal keys: once the page is full, the walk finishes its last key so
            // that the smallest keys 0 of that key are among the candidates.
            long? last = null;
            long bytes = 0;
            view.Walk(driver.KeyIndex, driver.From, driver.To, (key, doc) =>
            {
                if (last is { } full && key != full)
                {
                    more = true;
                    return false;
                }

                if (accept is not null && !accept(doc))
                {
                    return true;
                }

                var id = orderKey == 0 ? key : view.GetKey(doc, 0);
                if (after is { } a && key == a.Key && id <= a.Id)
                {
                    return true;
                }

                found.Add((key, id, doc));
                bytes += view.GetLocation(doc).Length;
                if (last is null && (found.Count >= request.MaxItems || bytes >= maxBytes))
                {
                    last = key;
                }

                return true;
            });
        }
        else
        {
            view.Walk(driver.KeyIndex, driver.From, driver.To, (_, doc) =>
            {
                if (accept is null || accept(doc))
                {
                    var key = view.GetKey(doc, orderKey);
                    var id = view.GetKey(doc, 0);
                    if (after is not { } a || key > a.Key || (key == a.Key && id > a.Id))
                    {
                        found.Add((key, id, doc));
                    }
                }

                return true;
            });
        }

        found.Sort();
        long taken = 0;
        var count = 0;
        while (count < found.Count && count < request.MaxItems && (count == 0 || taken < maxBytes))
        {
            taken += view.GetLocation(found[count].Doc).Length;
            docs.Add(found[count].Doc);
            count++;
        }

        if (count > 0)
        {
            next = new CacheCursor(found[count - 1].Key, found[count - 1].Id);
        }

        return more || count < found.Count;
    }

    /// <summary>
    /// The index to walk (the condition with the fewest matches, from <paramref name="after"/>'s order key on) and the
    /// check of the other conditions; null when nothing can match. Conditions on one key intersect; none = all by key 0.
    /// </summary>
    private static (KeyRange Driver, Func<int, bool>? Accept)? Plan(CollectionView view, CacheQuery query, CacheCursor? after)
    {
        var conditions = new List<KeyRange>(query.Conditions.Count + 1);
        foreach (var condition in query.Conditions)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(condition.KeyIndex, view.KeyCount, nameof(query));
            var same = conditions.FindIndex(c => c.KeyIndex == condition.KeyIndex);
            if (same < 0)
            {
                conditions.Add(condition);
            }
            else
            {
                conditions[same] = conditions[same].Intersect(condition);
            }
        }

        if (conditions.Count == 0)
        {
            conditions.Add(new KeyRange(0, long.MinValue, long.MaxValue));
        }

        if (after is { } a)
        {
            var order = conditions.FindIndex(c => c.KeyIndex == query.OrderKey);
            conditions[order] = conditions[order].Intersect(KeyRange.AtLeast(query.OrderKey, a.Key));
        }

        if (conditions.Exists(c => c.IsEmpty))
        {
            return null;
        }

        var driver = conditions.Count == 1 ? conditions[0] : Selective(view, conditions);
        var others = conditions.FindAll(c => c.KeyIndex != driver.KeyIndex);
        Func<int, bool>? accept = others.Count == 0 ? null : doc =>
        {
            foreach (var other in others)
            {
                if (!other.Contains(view.GetKey(doc, other.KeyIndex)))
                {
                    return false;
                }
            }

            return true;
        };
        return (driver, accept);
    }

    /// <summary>
    /// The condition with the fewest matches. Counts every condition up to a budget that doubles until one finishes
    /// below it, so the cost stays within a few times the smallest count. Ties go to the earlier condition.
    /// </summary>
    private static KeyRange Selective(CollectionView view, List<KeyRange> conditions)
    {
        for (long budget = 1024; ; budget *= 4)
        {
            var best = -1;
            var fewest = long.MaxValue;
            for (var i = 0; i < conditions.Count; i++)
            {
                var c = conditions[i];
                var count = view.CountRange(c.KeyIndex, c.From, c.To, Math.Min(budget, fewest));
                if (count < Math.Min(budget, fewest))
                {
                    best = i;
                    fewest = count;
                }
            }

            if (best >= 0)
            {
                return conditions[best];
            }
        }
    }

    public long GetKey(int doc, int keyIndex) => lease.View.GetKey(doc, keyIndex);

    public ReadOnlySpan<byte> GetValue(int doc) => values.Read(lease.View.GetLocation(doc));

    public void Dispose() => lease.Dispose();
}
