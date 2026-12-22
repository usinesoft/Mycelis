using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Mycelis.Cache;

/// <summary>Reads an object from its stored bytes (a span over the answer: copy what you keep).</summary>
public delegate T CacheDeserializer<out T>(ReadOnlySpan<byte> value);

/// <summary>One key of a <see cref="CacheSchema{T}"/>: its name (for queries) and how an object gives its value.</summary>
public sealed record CacheKey<T>(string Name, Func<T, long> Value);

/// <summary>
/// How objects of type <typeparamref name="T"/> are stored in a cache collection: their keys, the first unique (the
/// id), the others indexed (any number of objects per value), and their value bytes.
/// </summary>
/// <example>
/// <code>
/// var schema = CacheSchema.Json(AppJson.Default.Order, ("id", o => o.Id), ("customer", o => o.Customer), ("day", o => o.Day));
/// var orders = new CacheCollection&lt;Order&gt;(cache, "orders", schema);
/// await foreach (var order in orders.StreamAsync("customer=42 day=[20000..)")) { ... }
/// </code>
/// </example>
public sealed class CacheSchema<T>
{
    private readonly Func<T, long>[] keys;
    private readonly Dictionary<string, int> indexes;

    public CacheSchema(Func<T, byte[]> serialize, CacheDeserializer<T> deserialize, params CacheKey<T>[] keys)
    {
        ArgumentNullException.ThrowIfNull(serialize);
        ArgumentNullException.ThrowIfNull(deserialize);
        ArgumentNullException.ThrowIfNull(keys);
        // The names go to the collection's settings: 1 to 64 identifiers, distinct ignoring case.
        Settings = CacheSettings.Named([.. keys.Select(k => k.Name)]);
        Serialize = serialize;
        Deserialize = deserialize;
        this.keys = [.. keys.Select(k => k.Value)];
        KeyNames = Settings.Names!;
        indexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < keys.Length; i++)
        {
            indexes.Add(keys[i].Name, i);
        }
    }

    /// <summary>The collection settings for this schema: its key names.</summary>
    public CacheSettings Settings { get; }

    public Func<T, byte[]> Serialize { get; }

    public CacheDeserializer<T> Deserialize { get; }

    /// <summary>The keys' names, in key order (key 0 first).</summary>
    public IReadOnlyList<string> KeyNames { get; }

    public int KeyCount => keys.Length;

    /// <summary>The index of the key named <paramref name="name"/> (case ignored), or null.</summary>
    public int? IndexOf(string name) => indexes.TryGetValue(name, out var index) ? index : null;

    /// <summary>The index of the key named <paramref name="name"/>; throws <see cref="ArgumentException"/> if there is none.</summary>
    public int this[string name] => IndexOf(name) ?? throw new ArgumentException($"No key named '{name}'.", nameof(name));

    /// <summary>The object's id (key 0).</summary>
    public long IdOf(T item) => keys[0](item);

    /// <summary>The object as a cache item: its keys and bytes.</summary>
    public CacheItem ToItem(T item)
    {
        var values = new long[keys.Length];
        for (var i = 0; i < keys.Length; i++)
        {
            values[i] = keys[i](item);
        }

        return new CacheItem(values, Serialize(item));
    }

    /// <summary>A query in the text form, keys by name or index: <c>customer=42 day=[20000..)</c>.</summary>
    public CacheQuery Parse(string query, int limit = 0) => CacheQuery.Parse(query, limit, IndexOf);
}

/// <summary>An object and its version (of the change that put it): what a conditional put or delete expects.</summary>
public sealed record CacheVersioned<T>(T Item, long Version);

/// <summary>Builders of <see cref="CacheSchema{T}"/>.</summary>
public static class CacheSchema
{
    /// <summary>Objects stored as UTF-8 JSON, with source-generated metadata (AOT-safe).</summary>
    public static CacheSchema<T> Json<T>(JsonTypeInfo<T> typeInfo, params (string Name, Func<T, long> Value)[] keys)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentNullException.ThrowIfNull(keys);
        return new CacheSchema<T>(
            item => JsonSerializer.SerializeToUtf8Bytes(item, typeInfo),
            value => JsonSerializer.Deserialize(value, typeInfo) ?? throw new JsonException("A cached value is null."),
            [.. keys.Select(k => new CacheKey<T>(k.Name, k.Value))]);
    }

    /// <summary>Objects stored with the given serializer and deserializer.</summary>
    public static CacheSchema<T> Of<T>(Func<T, byte[]> serialize, CacheDeserializer<T> deserialize, params (string Name, Func<T, long> Value)[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return new CacheSchema<T>(serialize, deserialize, [.. keys.Select(k => new CacheKey<T>(k.Name, k.Value))]);
    }
}

/// <summary>
/// A cache collection of objects of type <typeparamref name="T"/>, over a <see cref="CacheClient"/>: objects go in
/// one by one, as one change, in batches from a stream, or as a feed that replaces everything; they come out by id, by
/// query (one answer) or streamed page by page (any number). Keys come from the <see cref="Schema"/>, so queries can
/// name them: <c>customer=42 day=[20000..)</c>.
/// </summary>
public sealed class CacheCollection<T>(CacheClient client, string name, CacheSchema<T> schema)
    where T : class
{
    public CacheClient Client { get; } = client ?? throw new ArgumentNullException(nameof(client));

    public string Name { get; } = name ?? throw new ArgumentNullException(nameof(name));

    public CacheSchema<T> Schema { get; } = schema ?? throw new ArgumentNullException(nameof(schema));

    /// <summary>
    /// Adds the collection with the schema's keys, named in its settings; true if added, false if it existed (with the
    /// same keys: count, and names if it has some; else it throws <see cref="CacheException"/>).
    /// </summary>
    public Task<bool> EnsureCreatedAsync(CancellationToken cancellationToken = default) =>
        Client.EnsureCollectionAsync(Name, Schema.Settings, cancellationToken);

    /// <summary>Inserts or replaces (by id) the object; returns the collection's new version.</summary>
    public Task<long> PutAsync(T item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Client.PutManyAsync(Name, [Schema.ToItem(item)], cancellationToken);
    }

    /// <summary>Inserts or replaces every object as one change (all or nothing; one frame, 16 MiB by default); returns the version.</summary>
    public Task<long> PutManyAsync(IEnumerable<T> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return Client.PutManyAsync(Name, [.. items.Select(Schema.ToItem)], cancellationToken);
    }

    /// <summary>
    /// Inserts or replaces every object of <paramref name="items"/>, read as it comes, in changes of
    /// <paramref name="batchSize"/> objects, up to <paramref name="parallel"/> in flight. Not atomic: a failure leaves
    /// the batches before it. Returns how many were put. To replace the whole content at once, use <see cref="FeedAsync"/>.
    /// </summary>
    public async Task<long> PutAllAsync(IAsyncEnumerable<T> items, int batchSize = 1000, int parallel = 4, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(parallel, 1);
        var inFlight = new List<Task<long>>(parallel);
        var batch = new List<CacheItem>(batchSize);
        long count = 0;
        await foreach (var item in items.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            batch.Add(Schema.ToItem(item));
            if (batch.Count == batchSize)
            {
                count += await SendAsync(batch).ConfigureAwait(false);
                batch = new List<CacheItem>(batchSize);
            }
        }

        if (batch.Count > 0)
        {
            count += await SendAsync(batch).ConfigureAwait(false);
        }

        await Task.WhenAll(inFlight).ConfigureAwait(false);
        return count;

        async Task<int> SendAsync(List<CacheItem> items)
        {
            if (inFlight.Count == parallel)
            {
                var done = await Task.WhenAny(inFlight).ConfigureAwait(false);
                inFlight.Remove(done);
                await done.ConfigureAwait(false);
            }

            inFlight.Add(Client.PutManyAsync(Name, items, cancellationToken));
            return items.Count;
        }
    }

    /// <inheritdoc cref="PutAllAsync(IAsyncEnumerable{T}, int, int, CancellationToken)"/>
    public Task<long> PutAllAsync(IEnumerable<T> items, int batchSize = 1000, int parallel = 4, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return PutAllAsync(ToAsync(items), batchSize, parallel, cancellationToken);
    }

    /// <summary>
    /// Replaces the whole content with <paramref name="items"/> (distinct ids), read once and streamed to the master,
    /// which passes each page to its replicas; switched in at once on every node at the end, as one new version
    /// (returned). Until then readers see the old content; a failure changes nothing.
    /// </summary>
    public Task<long> FeedAsync(IEnumerable<T> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return Client.FeedAsync(Name, items.Select(Schema.ToItem), cancellationToken);
    }

    /// <summary>Deletes the object whose id is <paramref name="id"/>; returns the version.</summary>
    public Task<long> DeleteAsync(long id, CancellationToken cancellationToken = default) => Client.DeleteAsync(Name, id, cancellationToken);

    /// <summary>Deletes the object if it is still at <paramref name="expectedVersion"/>; else <see cref="CacheConflictException"/>.</summary>
    public Task<long> DeleteAsync(long id, long? expectedVersion, CancellationToken cancellationToken = default) =>
        Client.DeleteAsync(Name, id, expectedVersion, cancellationToken);

    /// <summary>
    /// Puts the object if the stored one is still at <paramref name="expectedVersion"/> (as <see cref="GetVersionedAsync"/>
    /// gave it; <see cref="DataOperation.Absent"/>: only if there is none); returns the new version, or throws
    /// <see cref="CacheConflictException"/>: read again and retry.
    /// </summary>
    public Task<long> PutAsync(T item, long? expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Client.PutManyAsync(Name, [Schema.ToItem(item) with { ExpectedVersion = expectedVersion }], cancellationToken);
    }

    /// <summary>
    /// Puts every object as one change if each stored one is still at its expected version (all or nothing: an
    /// optimistic transaction); else <see cref="CacheConflictException"/> names the first that is not.
    /// </summary>
    public Task<long> PutManyAsync(IReadOnlyList<(T Item, long? ExpectedVersion)> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return Client.PutManyAsync(Name, [.. items.Select(i => Schema.ToItem(i.Item) with { ExpectedVersion = i.ExpectedVersion })], cancellationToken);
    }

    /// <summary>The object whose id is <paramref name="id"/> and its version (what a conditional change expects), or null.</summary>
    public async Task<CacheVersioned<T>?> GetVersionedAsync(long id, CancellationToken cancellationToken = default) =>
        (await GetManyVersionedAsync([id], cancellationToken).ConfigureAwait(false))[0];

    /// <summary>The objects whose ids are <paramref name="ids"/> with their versions, in that order, null where absent; one request.</summary>
    public async Task<IReadOnlyList<CacheVersioned<T>?>> GetManyVersionedAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        long[] keys = [.. ids];
        var answer = await Client.GetRawAsync(Name, keys, cancellationToken, versioned: true).ConfigureAwait(false);
        var items = new CacheVersioned<T>?[keys.Length];
        var at = 0;
        for (var i = 0; i < keys.Length; i++)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(at));
            at += 4;
            if (length >= 0)
            {
                items[i] = new CacheVersioned<T>(Schema.Deserialize(answer.AsSpan(at + 8, length)), BinaryPrimitives.ReadInt64LittleEndian(answer.AsSpan(at)));
                at += 8 + length;
            }
        }

        return items;
    }

    /// <summary>The object whose id is <paramref name="id"/>, or null.</summary>
    public async Task<T?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        var answer = await Client.GetRawAsync(Name, [id], cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(answer);
        return length < 0 ? null : Schema.Deserialize(answer.AsSpan(4, length));
    }

    /// <summary>The objects whose ids are <paramref name="ids"/>, in that order, null where absent; one request.</summary>
    public async Task<IReadOnlyList<T?>> GetManyAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        long[] keys = [.. ids];
        var answer = await Client.GetRawAsync(Name, keys, cancellationToken).ConfigureAwait(false);
        var items = new T?[keys.Length];
        var at = 0;
        for (var i = 0; i < keys.Length; i++)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(at));
            at += 4;
            if (length >= 0)
            {
                items[i] = Schema.Deserialize(answer.AsSpan(at, length));
                at += length;
            }
        }

        return items;
    }

    /// <summary>
    /// The objects that meet <paramref name="query"/> (keys by name or index), in one answer, so at most one frame
    /// (16 MiB by default): for more, use <see cref="StreamAsync(string, CancellationToken)"/>.
    /// </summary>
    public Task<IReadOnlyList<T>> QueryAsync(string query, int limit = 0, CancellationToken cancellationToken = default) =>
        QueryAsync(Schema.Parse(query, limit), cancellationToken);

    /// <inheritdoc cref="QueryAsync(string, int, CancellationToken)"/>
    public async Task<IReadOnlyList<T>> QueryAsync(CacheQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.IsEmpty)
        {
            return [];
        }

        var answer = await Client.QueryRawAsync(Name, query, cancellationToken).ConfigureAwait(false);
        var items = new T[BinaryPrimitives.ReadInt32LittleEndian(answer)];
        var at = 4;
        for (var i = 0; i < items.Length; i++)
        {
            items[i] = Read(answer, ref at);
        }

        return items;
    }

    /// <summary>
    /// Every object that meets <paramref name="query"/> (keys by name or index; its limit ignored), page by page:
    /// any number, by order key then id, weakly consistent across pages (see <see cref="CachePageRequest"/>). The
    /// next page is asked for when the caller reaches the end of this one; stop enumerating to stop the stream.
    /// </summary>
    public IAsyncEnumerable<T> StreamAsync(string query, CancellationToken cancellationToken = default) =>
        StreamAsync(Schema.Parse(query), cancellationToken: cancellationToken);

    /// <summary>Every object of the collection, by id, page by page (see <see cref="StreamAsync(string, CancellationToken)"/>).</summary>
    public IAsyncEnumerable<T> StreamAllAsync(CancellationToken cancellationToken = default) =>
        StreamAsync(CacheQuery.All, cancellationToken: cancellationToken);

    /// <inheritdoc cref="StreamAsync(string, CancellationToken)"/>
    public async IAsyncEnumerable<T> StreamAsync(
        CacheQuery query, int pageItems = CachePageRequest.DefaultMaxItems, int pageBytes = CachePageRequest.DefaultMaxBytes,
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
            var answer = await Client.QueryPageAsync(Name, new CachePageRequest(query, after, pageItems, pageBytes), cancellationToken).ConfigureAwait(false);
            var count = BinaryPrimitives.ReadInt32LittleEndian(answer);
            var at = 4;
            for (var i = 0; i < count; i++)
            {
                yield return Read(answer, ref at);
            }

            if (!CacheClient.ReadPageEnd(answer, at, out var next))
            {
                yield break;
            }

            after = next;
        }
    }

    private T Read(byte[] answer, ref int at)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(at + 8));
        var item = Schema.Deserialize(answer.AsSpan(at + 12, length));
        at += 12 + length;
        return item;
    }

    private static async IAsyncEnumerable<T> ToAsync(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            yield return item;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }
}
