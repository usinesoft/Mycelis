namespace Mycelis.Mesh;

/// <summary>
/// One data item of a collection.
/// </summary>
/// <param name="Key">Identifies the item in stores that index by key; may be null for stores that do not.</param>
/// <param name="Indexes">Numeric values the item can be searched by.</param>
/// <param name="Value">The item's content.</param>
public sealed record DataItem(string? Key, long[] Indexes, byte[] Value)
{
    /// <summary>Value equality, arrays compared by content (records compare arrays by reference).</summary>
    public bool Equals(DataItem? other) =>
        other is not null
        && string.Equals(Key, other.Key, StringComparison.Ordinal)
        && Indexes.AsSpan().SequenceEqual(other.Indexes)
        && Value.AsSpan().SequenceEqual(other.Value);

    public override int GetHashCode() => HashCode.Combine(Key, Indexes.Length, Value.Length);
}

/// <summary>
/// One operation of a change: put <see cref="Item"/>, or delete the item stored under <see cref="DeletedKey"/>; with an
/// <see cref="ExpectedVersion"/>, only if the item is still at that version (optimistic concurrency).
/// </summary>
public sealed record DataOperation
{
    /// <summary>The <see cref="ExpectedVersion"/> of an item that must not exist (never put, or deleted): versions start at 1.</summary>
    public const long Absent = 0;

    private DataOperation(DataItem? item, string? deletedKey, long? expectedVersion)
    {
        if (expectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedVersion), "An expected version is 0 (absent) or a version.");
        }

        Item = item;
        DeletedKey = deletedKey;
        ExpectedVersion = expectedVersion;
    }

    public DataItem? Item { get; }

    public string? DeletedKey { get; }

    /// <summary>
    /// Null: unconditional. Otherwise the master applies the change only if the item's version is this one (the version
    /// of the change that last put it, as reads give it), or <see cref="Absent"/> if no item is stored under the key;
    /// else the whole change fails with <see cref="DataChangeStatus.Conflict"/>. Only the master checks it.
    /// </summary>
    public long? ExpectedVersion { get; }

    public bool IsDelete => Item is null;

    /// <summary>The key the operation applies to.</summary>
    public string? Key => Item?.Key ?? DeletedKey;

    public static DataOperation Put(DataItem item) => Put(item, null);

    /// <summary>Puts <paramref name="item"/> if the stored one is at <paramref name="expectedVersion"/> (null: always).</summary>
    public static DataOperation Put(DataItem item, long? expectedVersion) =>
        new(item ?? throw new ArgumentNullException(nameof(item)), null, expectedVersion);

    public static DataOperation Delete(string key) => Delete(key, null);

    /// <summary>Deletes the item stored under <paramref name="key"/> if it is at <paramref name="expectedVersion"/> (null: always).</summary>
    public static DataOperation Delete(string key, long? expectedVersion) =>
        new(null, key ?? throw new ArgumentNullException(nameof(key)), expectedVersion);

    /// <summary>The same operation, unconditional: what replicas receive (the master checked the condition).</summary>
    public DataOperation Unconditional() => ExpectedVersion is null ? this : new(Item, DeletedKey, null);
}

/// <summary>
/// What a store holds for a key: the item and the version of the change that put it, or a delete marker (no item)
/// with the version of the change that deleted it. Markers let a node that catches up learn about deletions.
/// </summary>
public sealed record DataEntry(string Key, long Version, DataItem? Item)
{
    public bool IsDeleted => Item is null;
}

/// <summary>
/// Holds the data of one collection on one node. The collection's version starts at 0 and only increases: every
/// change raises it by exactly one, and every entry it puts or deletes records that version. A node that is behind
/// can then catch up with only the entries newer than its version (<see cref="ChangesSince"/>).
/// <para>
/// Two kinds of change: <see cref="Apply"/> amends the content (puts and deletes, deletes leave markers), and a
/// <b>feed</b> (<see cref="BeginFeed"/>) replaces it whole: the new content is built aside while the current one stays
/// readable, then switched in one step, and every entry has the feed's version. A feed drops every delete marker, so
/// the changes since a version older than the last feed (<see cref="BaseVersion"/>) are no longer known: a node that far
/// behind needs a full copy.
/// </para>
/// <para>
/// Markers are not kept forever: <see cref="PurgeMarkers"/> drops those up to a version and raises
/// <see cref="BaseVersion"/> to it, with the same effect as a feed for the nodes behind it. A store may drop the markers
/// at or below its base version at any time.
/// </para>
/// <para>
/// Only the collection's master decides changes (<see cref="MeshNode.ApplyAsync"/>, <see cref="MeshNode.FeedAsync"/>);
/// the other nodes apply the master's changes in order, or catch up from it. Implementations do not need to be
/// thread-safe: <see cref="MeshNode"/> serializes every call on a store, except the building of a feed, which touches
/// only the feed until its switch.
/// </para>
/// <para>
/// <b>Persistence.</b> By default the node's <see cref="MeshStorage"/> saves the entries. A store that keeps its own
/// files (<see cref="PersistsItself"/>) saves each change in <see cref="Save"/> (a feed in <see cref="SwitchCore"/>),
/// before it takes effect, and reloads them in <see cref="Restore"/>; the node's storage then keeps only the lineage.
/// </para>
/// </summary>
public abstract class CollectionStore : IDisposable
{
    /// <param name="version">The version of the data the store starts with (a persisted store reloads it).</param>
    /// <param name="baseVersion">The version made by the last feed the data had, 0 if none.</param>
    protected CollectionStore(long version = 0, long baseVersion = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        ArgumentOutOfRangeException.ThrowIfNegative(baseVersion);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(baseVersion, version);
        Version = version;
        BaseVersion = baseVersion;
    }

    /// <summary>Version of the data: 0 for a new collection, then + 1 for every change.</summary>
    public long Version { get; private set; }

    /// <summary>
    /// The oldest version <see cref="ChangesSince"/> is complete for: made by the last feed, or raised by
    /// <see cref="PurgeMarkers"/>; 0 if neither happened.
    /// </summary>
    public long BaseVersion { get; private set; }

    /// <summary>Number of items (delete markers not included).</summary>
    public abstract int Count { get; }

    /// <summary>
    /// Whether the store saves its own content (<see cref="Save"/>, <see cref="Restore"/>): the node's storage then
    /// keeps only what the store does not know (the lineage), and an exception from a change (an <see cref="IOException"/>
    /// or <see cref="UnauthorizedAccessException"/>) means it could not be saved, and nothing changed.
    /// </summary>
    public virtual bool PersistsItself => false;

    /// <summary>Every item, with its version (delete markers not included).</summary>
    public abstract IReadOnlyList<DataEntry> Items { get; }

    /// <summary>Every entry, delete markers included: a full copy.</summary>
    public abstract IReadOnlyList<DataEntry> Entries { get; }

    /// <summary>
    /// The entries, delete markers included, changed by a version after <paramref name="version"/>. Complete only if
    /// <paramref name="version"/> is at least <see cref="BaseVersion"/>.
    /// </summary>
    public abstract IReadOnlyList<DataEntry> ChangesSince(long version);

    /// <summary>Whether the changes after <paramref name="version"/> are known: it is not older than the last feed.</summary>
    public bool HasChangesSince(long version) => version >= BaseVersion && version <= Version;

    /// <summary>Whether the store holds a delete marker of <paramref name="version"/> or older (stores that keep none: false).</summary>
    public virtual bool HasMarkersUpTo(long version) => false;

    /// <summary>
    /// Drops the delete markers of <paramref name="floor"/> or older (at most <see cref="Version"/>) and makes it the
    /// <see cref="BaseVersion"/>: the changes since an older version are no longer known, a node that far behind needs a
    /// full copy. Not a change: the version stays. A store that keeps its own files saves the new base version; if that
    /// fails it throws and nothing changed. Returns the number of markers dropped.
    /// </summary>
    public int PurgeMarkers(long floor)
    {
        floor = Math.Min(floor, Version);
        if (floor <= BaseVersion)
        {
            return 0;
        }

        var dropped = PurgeCore(floor);
        BaseVersion = floor;
        OnChanged();
        return dropped;
    }

    /// <summary>The item stored under <paramref name="key"/>, with its version; null if absent or deleted.</summary>
    public DataEntry? Get(string key) => GetEntry(key) is { IsDeleted: false } entry ? entry : null;

    /// <summary>The entry stored under <paramref name="key"/>, delete marker included, or null.</summary>
    public abstract DataEntry? GetEntry(string key);

    /// <summary>
    /// The version of the item stored under <paramref name="key"/>, or null if there is none (never put, or deleted):
    /// what conditional operations are checked against. Override to avoid reading the value.
    /// </summary>
    public virtual long? VersionOf(string key) => Get(key)?.Version;

    /// <summary>Whether this store can hold <paramref name="item"/> (a store indexed by key needs a key).</summary>
    public abstract bool CanPut(DataItem item);

    /// <summary>Whether <paramref name="operation"/> can be applied: a put this store can hold, or a delete by key.</summary>
    public bool CanApply(DataOperation operation) =>
        operation is not null && (operation.IsDelete ? operation.DeletedKey is not null : CanPut(operation.Item!));

    /// <summary>
    /// Whether <paramref name="items"/> can be fed: every item can be stored, and no key appears twice (the content of
    /// a feed is a set of items, not a sequence of changes).
    /// </summary>
    public bool CanFeed(IReadOnlyList<DataItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        HashSet<string> keys = new(StringComparer.Ordinal);
        return items.All(item => item is not null && CanPut(item) && keys.Add(item.Key!));
    }

    /// <summary>Whether the live content is exactly <paramref name="items"/> (same keys, equal items): feeding them would change nothing.</summary>
    public bool HasSameContent(IReadOnlyList<DataItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items.Count == Count && items.All(item => item.Key is not null && Get(item.Key)?.Item == item);
    }

    /// <summary>
    /// Applies <paramref name="operations"/>, in order, as one change: the one that makes version
    /// <paramref name="version"/>. Every entry they touch records that version. Nothing changes if one of them can not
    /// be applied.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// No operation, <paramref name="version"/> is not <see cref="Version"/> + 1, or an operation can not be applied.
    /// </exception>
    public void Apply(IReadOnlyList<DataOperation> operations, long version)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (operations.Count == 0)
        {
            throw new ArgumentException("A change needs at least one operation.", nameof(operations));
        }

        if (version != Version + 1)
        {
            throw new ArgumentException($"A change must make version {Version + 1}, not {version}.", nameof(version));
        }

        if (!operations.All(CanApply))
        {
            throw new ArgumentException("An operation can not be applied to this store.", nameof(operations));
        }

        foreach (var operation in operations)
        {
            SetCore(new DataEntry(operation.Key!, version, operation.Item));
        }

        Save(version, BaseVersion);
        Version = version;
        OnChanged();
    }

    /// <summary>
    /// Starts a feed: a new content, built aside by <see cref="CollectionFeed.Add"/> while the current one stays as it
    /// is, which becomes version <paramref name="version"/> at <see cref="CollectionFeed.Commit"/>. A master feeds
    /// version + 1; a replica may jump to the master's version, since a feed does not depend on the previous content.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="version"/> is not newer than <see cref="Version"/>.</exception>
    public CollectionFeed BeginFeed(long version)
    {
        if (version <= Version)
        {
            throw new ArgumentException($"A feed must make a version after {Version}, not {version}.", nameof(version));
        }

        return CreateFeed(version, version);
    }

    /// <summary>
    /// Starts a full copy taken from another node at <paramref name="version"/>, whose changes are known since
    /// <paramref name="baseVersion"/>: like <see cref="Load"/>, but built aside entry by entry
    /// (<see cref="CollectionFeed.AddEntry"/>, delete markers included) while the current content stays as it is, and
    /// switched in by <see cref="CollectionFeed.Commit"/>. The version may be any, lower than the current one included (a
    /// node whose data took another path).
    /// </summary>
    public CollectionFeed BeginLoad(long version, long baseVersion)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        ArgumentOutOfRangeException.ThrowIfNegative(baseVersion);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(baseVersion, version);
        var load = CreateFeed(version, baseVersion);
        load.IsLoad = true;
        return load;
    }

    /// <summary>
    /// A copy of the entries, delete markers included: every one (<paramref name="since"/> null), or those changed after
    /// <paramref name="since"/> (as <see cref="ChangesSince"/>). It is taken now, under the node's lock, and read later,
    /// from any thread, while the store goes on changing: dispose it once read. By default the entries are gathered in
    /// a list at once; a store whose content is immutable by version may read them lazily from a snapshot instead.
    /// </summary>
    public virtual CollectionCopy OpenCopy(long? since)
    {
        var entries = since is { } version ? ChangesSince(version) : Entries;
        return new CollectionCopy(() => entries.Count, entries);
    }

    /// <summary>Called by <see cref="CollectionFeed.Commit"/>: switches to the feed's content.</summary>
    internal void Switch(CollectionFeed feed)
    {
        if (!feed.IsLoad && feed.Version <= Version)
        {
            throw new InvalidOperationException($"The store moved to version {Version} while version {feed.Version} was fed.");
        }

        SwitchCore(feed);
        Version = feed.Version;
        BaseVersion = feed.BaseVersion;
        OnChanged();
    }

    /// <summary>
    /// Catches up: stores <paramref name="entries"/> (the changes after this store's version, taken from a node at
    /// <paramref name="version"/>) and moves to that version. An entry older than the one already stored is skipped.
    /// </summary>
    public void CatchUp(IReadOnlyList<DataEntry> entries, long version)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, Version);
        foreach (var entry in entries)
        {
            if (GetEntry(entry.Key) is not { } current || current.Version <= entry.Version)
            {
                SetCore(entry);
            }
        }

        Save(version, BaseVersion);
        Version = version;
        OnChanged();
    }

    /// <summary>
    /// Replaces the whole content with a full copy taken from another node at <paramref name="version"/>, whose
    /// changes are known since <paramref name="baseVersion"/> (markers at or below it are not kept).
    /// </summary>
    public void Load(IReadOnlyList<DataEntry> entries, long version, long baseVersion)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        ArgumentOutOfRangeException.ThrowIfNegative(baseVersion);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(baseVersion, version);
        ClearCore();
        foreach (var entry in entries)
        {
            if (!entry.IsDeleted || entry.Version > baseVersion)
            {
                SetCore(entry);
            }
        }

        Save(version, baseVersion);
        Version = version;
        BaseVersion = baseVersion;
        OnChanged();
    }

    /// <summary>
    /// At the node's start, for a collection of its saved metadata: reloads the content this store saved itself
    /// (<see cref="PersistsItself"/>; none: it stays empty at version 0).
    /// </summary>
    public void Restore()
    {
        var (version, baseVersion) = RestoreCore();
        ArgumentOutOfRangeException.ThrowIfNegative(baseVersion);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(baseVersion, version);
        Version = version;
        BaseVersion = baseVersion;
        OnChanged();
    }

    /// <summary>The collection was renamed: a store that keeps its own files records the new name.</summary>
    public virtual void Renamed(string name)
    {
    }

    /// <summary>
    /// The collection was removed (or, at the node's start, is no longer in the metadata): a store that keeps its own
    /// files deletes them, also when it was never restored. The store is not used for changes any more.
    /// </summary>
    public virtual void Removed()
    {
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases the store's files (the node disposes its stores when it stops).</summary>
    protected virtual void Dispose(bool disposing)
    {
    }

    /// <summary>Stores <paramref name="entry"/> under its key, replacing what was there (item or delete marker).</summary>
    protected abstract void SetCore(DataEntry entry);

    /// <summary>Removes every entry.</summary>
    protected abstract void ClearCore();

    /// <summary>
    /// A builder for a new content at <paramref name="version"/>, apart from the current one, whose changes are known
    /// since <paramref name="baseVersion"/> (a feed: its own version; a full copy: the copy's base version).
    /// </summary>
    protected abstract CollectionFeed CreateFeed(long version, long baseVersion);

    /// <summary>
    /// Makes the content built by <paramref name="feed"/> the store's content, in one step. A store that keeps its own
    /// files saves the new content first; if that fails it throws and keeps the current content.
    /// </summary>
    protected abstract void SwitchCore(CollectionFeed feed);

    /// <summary>
    /// Called after the <see cref="SetCore"/> calls of a change (or of a full copy, after <see cref="ClearCore"/>), before
    /// it takes effect: a store that keeps its own files saves the change here, as version <paramref name="version"/>
    /// whose last feed made <paramref name="baseVersion"/>. If it throws, the change does not happen: the store must
    /// drop what <see cref="SetCore"/> and <see cref="ClearCore"/> prepared.
    /// </summary>
    protected virtual void Save(long version, long baseVersion)
    {
    }

    /// <summary>
    /// Drops the delete markers of <paramref name="floor"/> or older (<see cref="PurgeMarkers"/>); a store that keeps its
    /// own files saves <paramref name="floor"/> as its base version first. Returns how many it dropped.
    /// </summary>
    protected virtual int PurgeCore(long floor) => 0;

    /// <summary>Reloads the saved content (<see cref="Restore"/>); returns its version and base version.</summary>
    protected virtual (long Version, long BaseVersion) RestoreCore() => (0, 0);

    /// <summary>Called after every change of content or version.</summary>
    protected virtual void OnChanged()
    {
    }
}

/// <summary>
/// A new content for a <see cref="CollectionStore"/>, built apart from the current one (<see cref="Add"/>, or
/// <see cref="AddEntry"/> for a full copy), finished (<see cref="Complete"/>, outside the node's lock: it may take long),
/// then switched in by <see cref="Commit"/>. Disposing a feed that was not committed drops it: the store is unchanged.
/// A feed is used by one thread at a time.
/// </summary>
public abstract class CollectionFeed : IDisposable
{
    private readonly CollectionStore store;
    private bool completed;
    private bool done;

    protected CollectionFeed(CollectionStore store, long version, long baseVersion)
    {
        this.store = store;
        Version = version;
        BaseVersion = baseVersion;
    }

    /// <summary>The version the content becomes: every item of a feed gets it.</summary>
    public long Version { get; }

    /// <summary>The store's <see cref="CollectionStore.BaseVersion"/> once switched: the feed's version, or the copy's base.</summary>
    public long BaseVersion { get; }

    /// <summary>Whether this is a full copy (<see cref="CollectionStore.BeginLoad"/>) rather than a feed.</summary>
    public bool IsLoad { get; internal set; }

    /// <summary>Items added so far (delete markers not included).</summary>
    public abstract int Count { get; }

    /// <summary>Adds an item to the new content, with the feed's version.</summary>
    /// <exception cref="ArgumentException">
    /// The store can not hold the item, or its key was added already (here, or when the feed is completed).
    /// </exception>
    public void Add(DataItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ObjectDisposedException.ThrowIf(done, this);
        if (!store.CanPut(item))
        {
            throw new ArgumentException("The store can not hold this item.", nameof(item));
        }

        AddCore(new DataEntry(item.Key!, Version, item));
    }

    /// <summary>
    /// Adds an entry of a full copy, with its own version: an item, or a delete marker (left out at or below
    /// <see cref="BaseVersion"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The store can not hold the item, or its key was added already.</exception>
    public void AddEntry(DataEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ObjectDisposedException.ThrowIf(done, this);
        if (entry.Item is { } item && !store.CanPut(item))
        {
            throw new ArgumentException("The store can not hold this item.", nameof(entry));
        }

        if (!entry.IsDeleted || entry.Version > BaseVersion)
        {
            AddCore(entry);
        }
    }

    /// <summary>
    /// Finishes building (once every entry is added): the work that does not change the store, done outside the node's
    /// lock. <see cref="Commit"/> does it if not done yet. If it throws, the feed can only be disposed.
    /// </summary>
    /// <exception cref="ArgumentException">A key was added twice.</exception>
    public void Complete()
    {
        ObjectDisposedException.ThrowIf(done, this);
        if (!completed)
        {
            CompleteCore();
            completed = true;
        }
    }

    /// <summary>Makes the new content the store's content, at <see cref="Version"/>.</summary>
    public void Commit()
    {
        Complete();
        store.Switch(this);
        done = true;
    }

    /// <summary>Stores an entry (an item, or for a full copy a delete marker) in the new content.</summary>
    protected abstract void AddCore(DataEntry entry);

    /// <summary>Finishes building (<see cref="Complete"/>).</summary>
    protected virtual void CompleteCore()
    {
    }

    /// <summary>Releases what the feed built, if it was not committed.</summary>
    protected virtual void Abort()
    {
    }

    public void Dispose()
    {
        if (!done)
        {
            done = true;
            Abort();
        }

        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// The entries a node sends to catch another one up (<see cref="CollectionStore.OpenCopy"/>): read once, in order, by one
/// thread at a time, possibly long after it was taken; dispose it once read (it may hold a snapshot of the store).
/// </summary>
public sealed class CollectionCopy : IDisposable
{
    private readonly Func<int> count;
    private readonly IDisposable? owner;
    private int? counted;

    /// <param name="count">The number of entries, computed when first asked.</param>
    /// <param name="entries">The entries, enumerated once.</param>
    /// <param name="owner">What the copy reads from, released by <see cref="Dispose"/>.</param>
    public CollectionCopy(Func<int> count, IEnumerable<DataEntry> entries, IDisposable? owner = null)
    {
        ArgumentNullException.ThrowIfNull(count);
        ArgumentNullException.ThrowIfNull(entries);
        this.count = count;
        this.owner = owner;
        Entries = entries.GetEnumerator();
    }

    /// <summary>The number of entries.</summary>
    public int Count => counted ??= count();

    /// <summary>The entries, read once.</summary>
    public IEnumerator<DataEntry> Entries { get; }

    public void Dispose()
    {
        Entries.Dispose();
        owner?.Dispose();
    }
}

/// <summary>
/// Test store: the entries in memory, in a dictionary indexed by key. Items without a key are refused.
/// <see cref="ChangesSince"/> scans every entry. Delete markers are kept until the next feed or purge.
/// </summary>
public sealed class MemoryCollectionStore : CollectionStore
{
    private Dictionary<string, DataEntry> entries = new(StringComparer.Ordinal);
    private int count;

    public override int Count => count;

    public override IReadOnlyList<DataEntry> Items => [.. entries.Values.Where(e => !e.IsDeleted)];

    public override IReadOnlyList<DataEntry> Entries => [.. entries.Values];

    public override IReadOnlyList<DataEntry> ChangesSince(long version) => [.. entries.Values.Where(e => e.Version > version)];

    public override DataEntry? GetEntry(string key) => entries.GetValueOrDefault(key);

    public override bool CanPut(DataItem item) => item?.Key is not null;

    public override bool HasMarkersUpTo(long version) => entries.Values.Any(e => e.IsDeleted && e.Version <= version);

    protected override int PurgeCore(long floor)
    {
        var old = entries.Values.Where(e => e.IsDeleted && e.Version <= floor).Select(e => e.Key).ToList();
        foreach (var key in old)
        {
            entries.Remove(key);
        }

        return old.Count;
    }

    protected override void SetCore(DataEntry entry)
    {
        var wasItem = entries.TryGetValue(entry.Key, out var previous) && !previous.IsDeleted;
        entries[entry.Key] = entry;
        count += (entry.IsDeleted ? 0 : 1) - (wasItem ? 1 : 0);
    }

    protected override void ClearCore()
    {
        entries.Clear();
        count = 0;
    }

    protected override CollectionFeed CreateFeed(long version, long baseVersion) => new Feed(this, version, baseVersion);

    protected override void SwitchCore(CollectionFeed feed)
    {
        var built = (Feed)feed;
        entries = built.Built;
        count = built.Count;
    }

    private sealed class Feed(MemoryCollectionStore store, long version, long baseVersion) : CollectionFeed(store, version, baseVersion)
    {
        private int items;

        public Dictionary<string, DataEntry> Built { get; } = new(StringComparer.Ordinal);

        public override int Count => items;

        protected override void AddCore(DataEntry entry)
        {
            if (!Built.TryAdd(entry.Key, entry))
            {
                throw new ArgumentException($"The key '{entry.Key}' is fed twice.", nameof(entry));
            }

            items += entry.IsDeleted ? 0 : 1;
        }
    }
}
