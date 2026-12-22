using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Mycelis.Mesh;

namespace Mycelis.Cache;

/// <summary>
/// An item of a cache collection: its keys (key 0 unique) and value; with <see cref="ExpectedVersion"/>, put only if the
/// stored item is still at that version (<see cref="DataOperation.Absent"/>: only if there is none).
/// </summary>
public sealed record CacheItem(long[] Keys, byte[] Value)
{
    /// <summary>Null: unconditional. Otherwise the version a versioned get gave, or <see cref="DataOperation.Absent"/>.</summary>
    public long? ExpectedVersion { get; init; }
}

/// <summary>A value and its version (of the change that put it): what a conditional put or delete expects.</summary>
public sealed record CacheVersioned(byte[] Value, long Version);

/// <summary>A cache operation the mesh did not carry out.</summary>
public class CacheException(string message) : Exception(message);

/// <summary>
/// A conditional change found an item that was not at its expected version: nothing changed. <see cref="Version"/> is
/// the item's current one (<see cref="DataOperation.Absent"/> if there is none): read again and retry.
/// </summary>
public sealed class CacheConflictException(string collection, long key, long version)
    : CacheException($"Change to {collection} failed: item {key} is {(version == DataOperation.Absent ? "absent" : $"at version {version}")}, not as expected.")
{
    public long Key { get; } = key;

    public long Version { get; } = version;
}

/// <summary>
/// The cache's client, over any <see cref="IMeshClient"/>: puts and deletes are mesh changes (confirmed once a
/// replica holds them), reads are <see cref="CacheProduct"/> requests answered by the collection's master, or with
/// <paramref name="readFromReplicas"/> by the closest nodes from their own copies.
/// </summary>
/// <param name="readFromReplicas">
/// Spread reads over the closest nodes, each answering from its copy (<see cref="ReadFrom.Replica"/>): reads scale
/// with the nodes, and may miss the latest changes of other clients, never this client's own: a read asks for at least
/// the version of this client's last change to the collection, and a replica behind it routes the read to the master.
/// </param>
public sealed class CacheClient(IMeshClient client, bool readFromReplicas = false)
{
    // Per collection: the version of this client's last change, the oldest a read from a replica may see.
    private readonly ConcurrentDictionary<string, long> written = new(StringComparer.Ordinal);

    /// <summary>Whether reads go to the closest nodes' copies rather than to the master.</summary>
    public bool ReadFromReplicas { get; } = readFromReplicas;

    /// <summary>
    /// Adds the collection with <paramref name="keys"/> keys per item (null: the servers' default); true if added,
    /// false if it existed. An existing collection with another key count throws <see cref="CacheException"/>.
    /// </summary>
    public Task<bool> EnsureCollectionAsync(string collection, int? keys = null, CancellationToken cancellationToken = default) =>
        EnsureCollectionAsync(collection, keys is { } count ? new CacheSettings(count) : null, cancellationToken);

    /// <summary>
    /// Adds the collection with named keys (<see cref="CacheSettings.Named"/>: key 0 first); true if added, false if it
    /// existed. An existing collection with other keys (count, or names when it has some) throws <see cref="CacheException"/>.
    /// </summary>
    public Task<bool> EnsureCollectionAsync(string collection, IReadOnlyList<string> keyNames, CancellationToken cancellationToken = default) =>
        EnsureCollectionAsync(collection, CacheSettings.Named(keyNames), cancellationToken);

    /// <summary>
    /// Adds the collection with <paramref name="settings"/> (null: the servers' defaults); true if added, false if it
    /// existed. An existing collection with other keys throws <see cref="CacheException"/>.
    /// </summary>
    public async Task<bool> EnsureCollectionAsync(string collection, CacheSettings? settings, CancellationToken cancellationToken = default)
    {
        var result = await client.ChangeCollectionAsync(CollectionChange.Add(collection, settings?.ToJson()), cancellationToken).ConfigureAwait(false);
        switch (result.Status)
        {
            case CollectionChangeStatus.Done:
                return true;

            case CollectionChangeStatus.AlreadyExists:
                if (settings is not null && await SettingsAsync(collection, cancellationToken).ConfigureAwait(false) is { } existing
                    && !existing.SameKeys(settings))
                {
                    throw new CacheException($"{collection} exists with {Describe(existing)} per item, not {Describe(settings)}.");
                }

                return false;

            default:
                throw new CacheException($"Could not add {collection}: {result.Status}{(result.Message is null ? "" : " (" + result.Message + ")")}.");
        }

        static string Describe(CacheSettings s) => s.Names is null ? $"{s.Keys} keys" : $"{s.Keys} keys ({string.Join(", ", s.Names)})";
    }

    /// <summary>The settings of <paramref name="collection"/>, or null if it has none (or does not exist).</summary>
    public async Task<CacheSettings?> SettingsAsync(string collection, CancellationToken cancellationToken = default)
    {
        var metadata = await client.GetMetadataAsync(cancellationToken).ConfigureAwait(false);
        return metadata.Contains(collection) && metadata.SettingsOf(collection) is { } settings
            ? CacheSettings.Parse(settings, new CacheSettings(1))
            : null;
    }

    /// <summary>The key count of <paramref name="collection"/> from its settings, or null if it has none (or does not exist).</summary>
    public async Task<int?> KeyCountAsync(string collection, CancellationToken cancellationToken = default) =>
        (await SettingsAsync(collection, cancellationToken).ConfigureAwait(false))?.Keys;

    /// <summary>The key names of <paramref name="collection"/> from its settings, or null if it has none.</summary>
    public async Task<IReadOnlyList<string>?> KeyNamesAsync(string collection, CancellationToken cancellationToken = default) =>
        (await SettingsAsync(collection, cancellationToken).ConfigureAwait(false))?.Names;

    public Task<long> PutAsync(string collection, long[] keys, byte[] value, CancellationToken cancellationToken = default) =>
        PutManyAsync(collection, [new CacheItem(keys, value)], cancellationToken);

    /// <summary>
    /// Puts the item if the stored one is at <paramref name="expectedVersion"/> (<see cref="DataOperation.Absent"/>: only
    /// if there is none; null: always); returns the new version, or throws <see cref="CacheConflictException"/>.
    /// </summary>
    public Task<long> PutAsync(string collection, long[] keys, byte[] value, long? expectedVersion, CancellationToken cancellationToken = default) =>
        PutManyAsync(collection, [new CacheItem(keys, value) { ExpectedVersion = expectedVersion }], cancellationToken);

    /// <summary>
    /// Inserts or replaces (by key 0) every item, as one change; returns its version. Items with an
    /// <see cref="CacheItem.ExpectedVersion"/> make it conditional, all or nothing: if any is not at its expected version,
    /// nothing changes and <see cref="CacheConflictException"/> names it (an optimistic transaction).
    /// </summary>
    public async Task<long> PutManyAsync(string collection, IReadOnlyList<CacheItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var result = items.Any(i => i.ExpectedVersion is not null)
            ? await client.ApplyAsync(collection, [.. items.Select(i => DataOperation.Put(ToDataItem(i), i.ExpectedVersion))], cancellationToken).ConfigureAwait(false)
            : await client.PutManyAsync(collection, [.. items.Select(ToDataItem)], cancellationToken).ConfigureAwait(false);
        return Checked(result, collection);
    }

    /// <summary>
    /// Replaces the whole content with <paramref name="items"/> (distinct keys 0), read once: streamed in pages when
    /// it does not fit in one frame (<see cref="IMeshClient.FeedStreamAsync"/>), switched in at once on every node.
    /// Returns the new version.
    /// </summary>
    public async Task<long> FeedAsync(string collection, IEnumerable<CacheItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var result = await client.FeedStreamAsync(collection, items.Select(ToDataItem), cancellationToken).ConfigureAwait(false);
        return Checked(result, collection);
    }

    public async Task<long> DeleteAsync(string collection, long key, CancellationToken cancellationToken = default) =>
        Checked(await client.DeleteAsync(collection, CacheStore.KeyOf(key), cancellationToken).ConfigureAwait(false), collection);

    /// <summary>Deletes the item if it is at <paramref name="expectedVersion"/> (null: always); else <see cref="CacheConflictException"/>.</summary>
    public async Task<long> DeleteAsync(string collection, long key, long? expectedVersion, CancellationToken cancellationToken = default) =>
        Checked(
            await client.ApplyAsync(collection, [DataOperation.Delete(CacheStore.KeyOf(key), expectedVersion)], cancellationToken).ConfigureAwait(false),
            collection);

    /// <summary>The value and version of the item whose key 0 is <paramref name="key"/>, or null: what a conditional change expects.</summary>
    public async Task<CacheVersioned?> GetVersionedAsync(string collection, long key, CancellationToken cancellationToken = default) =>
        (await GetManyVersionedAsync(collection, [key], cancellationToken).ConfigureAwait(false))[0];

    /// <summary>The values and versions of the items whose key 0 are <paramref name="keys"/>, null where absent, read together.</summary>
    public async Task<CacheVersioned?[]> GetManyVersionedAsync(string collection, long[] keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var answer = await GetRawAsync(collection, keys, cancellationToken, versioned: true).ConfigureAwait(false);
        var values = new CacheVersioned?[keys.Length];
        var at = 0;
        for (var i = 0; i < keys.Length; i++)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(at));
            at += 4;
            if (length >= 0)
            {
                values[i] = new CacheVersioned(answer.AsSpan(at + 8, length).ToArray(), BinaryPrimitives.ReadInt64LittleEndian(answer.AsSpan(at)));
                at += 8 + length;
            }
        }

        return values;
    }

    /// <summary>The value of the item whose key 0 is <paramref name="key"/>, or null.</summary>
    public async Task<byte[]?> GetAsync(string collection, long key, CancellationToken cancellationToken = default)
    {
        // Not through GetManyAsync: one state machine and no arrays of keys and values (the hot path of a get).
        var body = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(body, key);
        var result = await SendAsync(collection, CacheProduct.GetOperation, body, cancellationToken).ConfigureAwait(false);
        var answer = Checked(result, CacheProduct.GetOperation, collection);
        var length = BinaryPrimitives.ReadInt32LittleEndian(answer);
        return length < 0 ? null : answer.AsSpan(sizeof(int), length).ToArray();
    }

    /// <summary>The values of the items whose key 0 are <paramref name="keys"/>, null where absent, read together.</summary>
    public async Task<byte[]?[]> GetManyAsync(string collection, long[] keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var answer = await GetRawAsync(collection, keys, cancellationToken).ConfigureAwait(false);
        var values = new byte[]?[keys.Length];
        var at = 0;
        for (var i = 0; i < keys.Length; i++)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(at));
            at += 4;
            if (length >= 0)
            {
                values[i] = answer.AsSpan(at, length).ToArray();
                at += length;
            }
        }

        return values;
    }

    /// <summary>The items whose key <paramref name="keyIndex"/> is in [from, to], in key order, at most <paramref name="limit"/> (0 = all): key 0 and value.</summary>
    public Task<IReadOnlyList<(long Key, byte[] Value)>> QueryAsync(
        string collection, int keyIndex, long from, long to, int limit = 0, CancellationToken cancellationToken = default) =>
        QueryAsync(collection, new CacheQuery([KeyRange.Between(keyIndex, from, to)], limit), cancellationToken);

    /// <summary>The items that meet every condition of <paramref name="query"/>, in its order (see <see cref="CacheQuery"/>): key 0 and value.</summary>
    public Task<IReadOnlyList<(long Key, byte[] Value)>> QueryAsync(string collection, string query, int limit = 0, CancellationToken cancellationToken = default) =>
        QueryAsync(collection, CacheQuery.Parse(query, limit), cancellationToken);

    /// <summary>The items that meet every condition of <paramref name="query"/>, in its order (see <see cref="CacheQuery"/>): key 0 and value.</summary>
    public async Task<IReadOnlyList<(long Key, byte[] Value)>> QueryAsync(string collection, CacheQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var body = query.ToBody();
        if (query.IsEmpty)
        {
            return [];
        }

        var answer = await RequestAsync(collection, CacheProduct.QueryOperation, body, cancellationToken).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadInt32LittleEndian(answer);
        var items = new (long, byte[])[count];
        var at = 4;
        for (var i = 0; i < count; i++)
        {
            var key = BinaryPrimitives.ReadInt64LittleEndian(answer.AsSpan(at));
            var length = BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(at + 8));
            items[i] = (key, answer.AsSpan(at + 12, length).ToArray());
            at += 12 + length;
        }

        return items;
    }

    /// <summary>
    /// Every item of <paramref name="query"/> (its limit ignored), page by page (<see cref="CachePageRequest"/>), so
    /// any number of items can be read: by order key, then key 0; weakly consistent across pages (see
    /// <see cref="CachePageRequest"/>). Pages of at most <paramref name="pageItems"/> items and about
    /// <paramref name="pageBytes"/> of values; the next one is asked for once the caller reached the end of this one.
    /// </summary>
    public async IAsyncEnumerable<(long Key, byte[] Value)> StreamAsync(
        string collection, CacheQuery query, int pageItems = CachePageRequest.DefaultMaxItems, int pageBytes = CachePageRequest.DefaultMaxBytes,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.IsEmpty)
        {
            yield break;
        }

        CacheCursor? after = null;
        while (true)
        {
            var answer = await QueryPageAsync(collection, new CachePageRequest(query, after, pageItems, pageBytes), cancellationToken).ConfigureAwait(false);
            var count = BinaryPrimitives.ReadInt32LittleEndian(answer);
            var at = 4;
            for (var i = 0; i < count; i++)
            {
                var key = BinaryPrimitives.ReadInt64LittleEndian(answer.AsSpan(at));
                var length = BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(at + 8));
                yield return (key, answer.AsSpan(at + 12, length).ToArray());
                at += 12 + length;
            }

            if (!ReadPageEnd(answer, at, out var next))
            {
                yield break;
            }

            after = next;
        }
    }

    /// <summary>The answer of one page: count, items (key 0, value length, value), then the end (<see cref="ReadPageEnd"/>).</summary>
    internal Task<byte[]> QueryPageAsync(string collection, CachePageRequest request, CancellationToken cancellationToken) =>
        RequestAsync(collection, CacheProduct.QueryOperation, request.ToBody(), cancellationToken);

    /// <summary>The query answer (count, then per item key 0, value length and value).</summary>
    internal Task<byte[]> QueryRawAsync(string collection, CacheQuery query, CancellationToken cancellationToken) =>
        RequestAsync(collection, CacheProduct.QueryOperation, query.ToBody(), cancellationToken);

    /// <summary>The get answer (per key, value length or -1, then with <paramref name="versioned"/> the version, and value).</summary>
    internal Task<byte[]> GetRawAsync(string collection, ReadOnlySpan<long> keys, CancellationToken cancellationToken, bool versioned = false)
    {
        var body = new byte[keys.Length * 8];
        for (var i = 0; i < keys.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(i * 8), keys[i]);
        }

        return RequestAsync(collection, versioned ? CacheProduct.GetVersionedOperation : CacheProduct.GetOperation, body, cancellationToken);
    }

    /// <summary>Reads a page's end at <paramref name="at"/>: whether more may follow, and the cursor to ask from.</summary>
    internal static bool ReadPageEnd(byte[] answer, int at, out CacheCursor next)
    {
        next = new CacheCursor(BinaryPrimitives.ReadInt64LittleEndian(answer.AsSpan(at + 1)), BinaryPrimitives.ReadInt64LittleEndian(answer.AsSpan(at + 9)));
        return answer[at] == 1;
    }

    private static DataItem ToDataItem(CacheItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentOutOfRangeException.ThrowIfZero(item.Keys.Length, nameof(item));
        return new DataItem(CacheStore.KeyOf(item.Keys[0]), item.Keys, item.Value);
    }

    private static string KeyOf(string collection) => MeshMetadata.NormalizeName(collection) ?? collection;

    private long Checked(DataChangeResult result, string collection)
    {
        if (result is { Status: DataChangeStatus.Conflict, Conflict: { } conflict })
        {
            throw new CacheConflictException(collection, long.TryParse(conflict.Key, System.Globalization.CultureInfo.InvariantCulture, out var key) ? key : 0, conflict.Version);
        }

        if (result.Status is not (DataChangeStatus.Done or DataChangeStatus.Unchanged))
        {
            throw new CacheException($"Change to {collection} failed: {result.Status}.");
        }

        written.AddOrUpdate(KeyOf(collection), result.Version, (_, last) => Math.Max(last, result.Version));
        return result.Version;
    }

    private async Task<byte[]> RequestAsync(string collection, string operation, byte[] body, CancellationToken cancellationToken) =>
        Checked(await SendAsync(collection, operation, body, cancellationToken).ConfigureAwait(false), operation, collection);

    private Task<ProductResult> SendAsync(string collection, string operation, byte[] body, CancellationToken cancellationToken)
    {
        var request = ReadFromReplicas
            ? new ProductRequest(collection, operation, body) { ReadFrom = ReadFrom.Replica, MinVersion = written.GetValueOrDefault(KeyOf(collection)) }
            : new ProductRequest(collection, operation, body);
        return client.RequestAsync(request, cancellationToken);
    }

    private static byte[] Checked(ProductResult result, string operation, string collection) =>
        result.Status == ProductStatus.Done
            ? result.Body
            : throw new CacheException($"{operation} on {collection} failed: {result.Status} {result.Error}".TrimEnd());
}
