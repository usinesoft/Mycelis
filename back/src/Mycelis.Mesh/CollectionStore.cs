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

/// <summary>One operation of a change: put <see cref="Item"/>, or delete the item stored under <see cref="DeletedKey"/>.</summary>
public sealed record DataOperation
{
    private DataOperation(DataItem? item, string? deletedKey)
    {
        Item = item;
        DeletedKey = deletedKey;
    }

    public DataItem? Item { get; }

    public string? DeletedKey { get; }

    public bool IsDelete => Item is null;

    /// <summary>The key the operation applies to.</summary>
    public string? Key => Item?.Key ?? DeletedKey;

    public static DataOperation Put(DataItem item) => new(item ?? throw new ArgumentNullException(nameof(item)), null);

    public static DataOperation Delete(string key) => new(null, key ?? throw new ArgumentNullException(nameof(key)));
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
/// Only the collection's master decides changes (<see cref="MeshNode.ApplyAsync"/>); the other nodes apply the
/// master's changes in order, or catch up from it. Implementations do not need to be thread-safe:
/// <see cref="MeshNode"/> serializes every call on a store.
/// </para>
/// </summary>
public abstract class CollectionStore
{
    /// <param name="version">The version of the data the store starts with (a persisted store reloads it).</param>
    protected CollectionStore(long version = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        Version = version;
    }

    /// <summary>Version of the data: 0 for a new collection, then + 1 for every change.</summary>
    public long Version { get; private set; }

    /// <summary>Number of items (delete markers not included).</summary>
    public abstract int Count { get; }

    /// <summary>Every item, with its version (delete markers not included).</summary>
    public abstract IReadOnlyList<DataEntry> Items { get; }

    /// <summary>Every entry, delete markers included: a full copy.</summary>
    public abstract IReadOnlyList<DataEntry> Entries { get; }

    /// <summary>The entries, delete markers included, changed by a version after <paramref name="version"/>.</summary>
    public abstract IReadOnlyList<DataEntry> ChangesSince(long version);

    /// <summary>The item stored under <paramref name="key"/>, with its version; null if absent or deleted.</summary>
    public DataEntry? Get(string key) => GetEntry(key) is { IsDeleted: false } entry ? entry : null;

    /// <summary>The entry stored under <paramref name="key"/>, delete marker included, or null.</summary>
    public abstract DataEntry? GetEntry(string key);

    /// <summary>Whether this store can hold <paramref name="item"/> (a store indexed by key needs a key).</summary>
    public abstract bool CanPut(DataItem item);

    /// <summary>Whether <paramref name="operation"/> can be applied: a put this store can hold, or a delete by key.</summary>
    public bool CanApply(DataOperation operation) =>
        operation is not null && (operation.IsDelete ? operation.DeletedKey is not null : CanPut(operation.Item!));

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

        Version = version;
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

        Version = version;
    }

    /// <summary>Replaces the whole content with a full copy taken from another node at <paramref name="version"/>.</summary>
    public void Load(IReadOnlyList<DataEntry> entries, long version)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        ClearCore();
        foreach (var entry in entries)
        {
            SetCore(entry);
        }

        Version = version;
    }

    /// <summary>Stores <paramref name="entry"/> under its key, replacing what was there (item or delete marker).</summary>
    protected abstract void SetCore(DataEntry entry);

    /// <summary>Removes every entry.</summary>
    protected abstract void ClearCore();
}

/// <summary>
/// Test store: the entries in memory, in a dictionary indexed by key. Items without a key are refused.
/// <see cref="ChangesSince"/> scans every entry. Delete markers are kept forever.
/// </summary>
public sealed class MemoryCollectionStore : CollectionStore
{
    private readonly Dictionary<string, DataEntry> entries = new(StringComparer.Ordinal);
    private int count;

    public override int Count => count;

    public override IReadOnlyList<DataEntry> Items => [.. entries.Values.Where(e => !e.IsDeleted)];

    public override IReadOnlyList<DataEntry> Entries => [.. entries.Values];

    public override IReadOnlyList<DataEntry> ChangesSince(long version) => [.. entries.Values.Where(e => e.Version > version)];

    public override DataEntry? GetEntry(string key) => entries.GetValueOrDefault(key);

    public override bool CanPut(DataItem item) => item?.Key is not null;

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
}
