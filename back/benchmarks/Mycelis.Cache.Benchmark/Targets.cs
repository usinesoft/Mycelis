using System.Globalization;
using CacheClient;
using Mycelis.Cache;
using Mycelis.Mesh;
using StackExchange.Redis;

namespace Mycelis.Cache.Benchmark;

/// <summary>One cache under test: items have a unique id, a customer and a day; values are opaque bytes.</summary>
internal interface ITarget : IAsyncDisposable
{
    string Name { get; }

    /// <summary>Stores the items as one batch (id, customer, day, value).</summary>
    Task LoadAsync(IReadOnlyList<(long Id, long Customer, long Day, byte[] Value)> items);

    /// <summary>The value's length, -1 if absent.</summary>
    Task<int> GetAsync(long id);

    /// <summary>The number of items of the customer, values read.</summary>
    Task<int> QueryAsync(long customer);

    /// <summary>Replaces the value of an item, keys unchanged.</summary>
    Task PutAsync(long id, long customer, long day, byte[] value);

    /// <summary>Whether <see cref="PutAsync"/> exists (else the put and mixed runs are skipped).</summary>
    bool SupportsPuts => true;
}

/// <summary>A target loaded by one streamed feed of the whole data set rather than by batches.</summary>
internal interface IFeedTarget : ITarget
{
    /// <summary>Replaces the whole content with <paramref name="items"/> (enumerated once, lazily).</summary>
    Task FeedAsync(IEnumerable<(long Id, long Customer, long Day, byte[] Value)> items);
}

/// <summary>
/// FrozenCache servers as independent replicas, through its <see cref="Aggregator"/>: a feed streams the whole data
/// set to every replica in parallel and completes once each has indexed it; reads go round robin to the replicas on
/// the latest version. Values are raw bytes (a pass-through serializer); no single-item writes.
/// </summary>
internal sealed class FrozenCacheTarget(Aggregator aggregator, int keys) : IFeedTarget
{
    private const string Collection = "bench";

    /// <summary>The typed item the aggregator feeds: keys, and the value as is.</summary>
    private sealed record Item(long Id, long Customer, long Day, byte[] Value);

    public string Name => $"FrozenCache, {keys} keys";

    public bool SupportsPuts => false;

    public static async Task<FrozenCacheTarget> ConnectAsync(IEnumerable<string> endpoints, int connections, int keys)
    {
        var servers = endpoints.Select(e => e.Split(':') is [var host, var port]
            ? (host, int.Parse(port, CultureInfo.InvariantCulture))
            : throw new ArgumentException($"{e}: host:port expected")).ToArray();
        var aggregator = new Aggregator(connections, servers);
        string[] secondary = keys == 2 ? ["customer"] : ["customer", "day"];
        await aggregator.DeclareCollection(Collection, "id", secondary).ConfigureAwait(false);
        Func<Item, long>[] generators = keys == 2 ? [i => i.Id, i => i.Customer] : [i => i.Id, i => i.Customer, i => i.Day];
        aggregator.RegisterTypedCollection(Collection, i => i.Value, bytes => new Item(0, 0, 0, bytes), generators);
        return new FrozenCacheTarget(aggregator, keys);
    }

    public Task FeedAsync(IEnumerable<(long Id, long Customer, long Day, byte[] Value)> items) =>
        aggregator.FeedCollection(Collection, items.Select(i => new Item(i.Id, i.Customer, i.Day, i.Value)));

    public Task LoadAsync(IReadOnlyList<(long Id, long Customer, long Day, byte[] Value)> items) =>
        throw new NotSupportedException("FrozenCache is loaded by a feed.");

    public async Task<int> GetAsync(long id) =>
        (await aggregator.QueryRawDataByPrimaryKey(Collection, id).ConfigureAwait(false)) is [var value, ..] ? value.Length : -1;

    public async Task<int> QueryAsync(long customer) =>
        (await aggregator.QueryBySecondaryKey<Item>(Collection, "customer", customer).ConfigureAwait(false)).Count;

    public Task PutAsync(long id, long customer, long day, byte[] value) =>
        throw new NotSupportedException("FrozenCache has no single-item writes.");

    public async ValueTask DisposeAsync() => await aggregator.DisposeAsync().ConfigureAwait(false);
}

/// <summary>
/// A Mycelis cache mesh: puts are mesh changes (master, then one replica confirms), reads go to the master, or with
/// replica reads to every node in turn.
/// </summary>
internal sealed class MycelisTarget : ITarget
{
    private const string Collection = "bench";
    private readonly MeshClient mesh;
    private readonly CacheClient cache;

    private readonly int keys;

    private MycelisTarget(MeshClient mesh, bool replicaReads, int keys)
    {
        this.mesh = mesh;
        this.keys = keys;
        cache = new CacheClient(mesh, replicaReads);
    }

    public string Name => $"Mycelis, {keys} keys{(cache.ReadFromReplicas ? ", replica reads" : "")}";

    public static async Task<MycelisTarget> ConnectAsync(IEnumerable<string> endpoints, int connections, bool replicaReads = false, int keys = 3)
    {
        var mesh = new MeshClient(
            [.. endpoints.Select(NodeAddress.Parse)],
            new MeshClientOptions { PoolSize = connections, RequestTimeout = TimeSpan.FromSeconds(30) });
        await mesh.ConnectAsync().ConfigureAwait(false);
        var target = new MycelisTarget(mesh, replicaReads, keys);

        // A mesh that just started may still be electing its controller.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await target.cache.EnsureCollectionAsync(Collection, keys).ConfigureAwait(false);
                break;
            }
            catch (CacheException) when (attempt < 100)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
        }

        // The new master takes the collection over before it serves.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await target.cache.GetAsync(Collection, -1).ConfigureAwait(false);
                return target;
            }
            catch (CacheException) when (attempt < 50)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    public Task LoadAsync(IReadOnlyList<(long Id, long Customer, long Day, byte[] Value)> items) =>
        cache.PutManyAsync(Collection, [.. items.Select(i => new CacheItem(Keys(i.Id, i.Customer, i.Day), i.Value))]);

    private long[] Keys(long id, long customer, long day) => keys == 2 ? [id, customer] : [id, customer, day];

    public async Task<int> GetAsync(long id) => (await cache.GetAsync(Collection, id).ConfigureAwait(false))?.Length ?? -1;

    public async Task<int> QueryAsync(long customer) => (await cache.QueryAsync(Collection, 1, customer, customer).ConfigureAwait(false)).Count;

    public Task PutAsync(long id, long customer, long day, byte[] value) => cache.PutAsync(Collection, Keys(id, customer, day), value);

    public ValueTask DisposeAsync() => mesh.DisposeAsync();
}

/// <summary>
/// Redis with the usual hand-made index: the value under <c>o:{id}</c>, the ids of a customer in the set
/// <c>c:{customer}</c>; a query is SMEMBERS then MGET (two round trips). One multiplexed connection (pipelining).
/// </summary>
internal sealed class RedisTarget(ConnectionMultiplexer redis) : ITarget
{
    private readonly IDatabase db = redis.GetDatabase();

    public string Name => "Redis";

    public static async Task<RedisTarget> ConnectAsync(string endpoint, string? password)
    {
        var options = ConfigurationOptions.Parse(endpoint);
        options.Password = password;
        options.AbortOnConnectFail = true;
        options.AllowAdmin = true; // FLUSHDB before a load
        options.SyncTimeout = options.AsyncTimeout = 30_000;
        return new RedisTarget(await ConnectionMultiplexer.ConnectAsync(options).ConfigureAwait(false));
    }

    public Task FlushAsync() => db.ExecuteAsync("FLUSHDB");

    public async Task LoadAsync(IReadOnlyList<(long Id, long Customer, long Day, byte[] Value)> items)
    {
        var batch = db.CreateBatch();
        var tasks = new List<Task>(items.Count * 2);
        foreach (var (id, customer, _, value) in items)
        {
            tasks.Add(batch.StringSetAsync(ObjectKey(id), value));
            tasks.Add(batch.SetAddAsync(CustomerKey(customer), id));
        }

        batch.Execute();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public async Task<int> GetAsync(long id) => (await db.StringGetAsync(ObjectKey(id)).ConfigureAwait(false)) is { HasValue: true } v ? ((byte[])v!).Length : -1;

    public async Task<int> QueryAsync(long customer)
    {
        var ids = await db.SetMembersAsync(CustomerKey(customer)).ConfigureAwait(false);
        if (ids.Length == 0)
        {
            return 0;
        }

        var values = await db.StringGetAsync([.. ids.Select(id => ObjectKey((long)id))]).ConfigureAwait(false);
        return values.Count(v => v.HasValue);
    }

    public Task PutAsync(long id, long customer, long day, byte[] value) => db.StringSetAsync(ObjectKey(id), value);

    public async ValueTask DisposeAsync() => await redis.DisposeAsync().ConfigureAwait(false);

    private static RedisKey ObjectKey(long id) => "o:" + id.ToString(CultureInfo.InvariantCulture);

    private static RedisKey CustomerKey(long customer) => "c:" + customer.ToString(CultureInfo.InvariantCulture);
}
