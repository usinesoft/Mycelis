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

    /// <summary>The number of the ids found, their values read in one request where the target can.</summary>
    async Task<int> GetManyAsync(long[] ids) => (await Task.WhenAll(ids.Select(GetAsync)).ConfigureAwait(false)).Count(length => length >= 0);

    /// <summary>The number of items of the customer, values read.</summary>
    Task<int> QueryAsync(long customer);

    /// <summary>Replaces the value of an item, keys unchanged.</summary>
    Task PutAsync(long id, long customer, long day, byte[] value);

    /// <summary>Whether <see cref="PutAsync"/> exists (else the put and mixed runs are skipped).</summary>
    bool SupportsPuts => true;

    /// <summary>Whether the range runs can run (the day key indexed, range reads), else they are skipped.</summary>
    bool SupportsRanges => false;

    /// <summary>The items of day ≥ <paramref name="day"/> (no upper bound), in day order, the first <paramref name="limit"/>, values read.</summary>
    Task<int> DaysFromAsync(long day, int limit) => throw new NotSupportedException();

    /// <summary>The items of <paramref name="customer"/> with a day in [<paramref name="from"/>, <paramref name="to"/>], values read.</summary>
    Task<int> CustomerDaysAsync(long customer, long from, long to) => throw new NotSupportedException();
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

    /// <param name="multiplexed">
    /// Multiplexed connections per server for gets (a client built from source, see the project file), or null for
    /// the client's default.
    /// </param>
    /// <param name="inline">Callers of multiplexed gets resume on the read loop (a client built from source).</param>
    public static async Task<FrozenCacheTarget> ConnectAsync(IEnumerable<string> endpoints, int connections, int keys, int? multiplexed = null,
        bool inline = false)
    {
        var servers = endpoints.Select(e => e.Split(':') is [var host, var port]
            ? (host, int.Parse(port, CultureInfo.InvariantCulture))
            : throw new ArgumentException($"{e}: host:port expected")).ToArray();
        var aggregator = new Aggregator(connections, servers);
#if FROZENCACHE_SOURCE
        if (multiplexed is { } count)
        {
            aggregator.MultiplexedConnections = count;
        }

        aggregator.InlineCompletions = inline;
#else
        if (multiplexed is not null)
        {
            throw new ArgumentException("--fc-multiplexed needs the client built from source (-p:FrozenCacheRoot=...)");
        }

        if (inline)
        {
            throw new ArgumentException("--fc-inline needs the client built from source (-p:FrozenCacheRoot=...)");
        }
#endif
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

    /// <summary>One request for all the ids, as the other targets do.</summary>
    public async Task<int> GetManyAsync(long[] ids) =>
        (await aggregator.QueryRawDataByPrimaryKey(Collection, ids).ConfigureAwait(false)).Count;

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
internal sealed class MycelisTarget : IFeedTarget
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

    public static async Task<MycelisTarget> ConnectAsync(IEnumerable<string> endpoints, int connections, bool replicaReads = false, int keys = 3, bool tls = false)
    {
        var mesh = new MeshClient(
            [.. endpoints.Select(NodeAddress.Parse)],
            new MeshClientOptions { PoolSize = connections, RequestTimeout = TimeSpan.FromSeconds(30), UseTls = tls });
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

    /// <summary>One streamed feed (<see cref="CacheClient.FeedAsync"/>): pages to the master, which passes each to its replicas.</summary>
    public Task FeedAsync(IEnumerable<(long Id, long Customer, long Day, byte[] Value)> items) =>
        cache.FeedAsync(Collection, items.Select(i => new CacheItem(Keys(i.Id, i.Customer, i.Day), i.Value)));

    private long[] Keys(long id, long customer, long day) => keys == 2 ? [id, customer] : [id, customer, day];

    public async Task<int> GetAsync(long id) => (await cache.GetAsync(Collection, id).ConfigureAwait(false))?.Length ?? -1;

    public async Task<int> GetManyAsync(long[] ids) => (await cache.GetManyAsync(Collection, ids).ConfigureAwait(false)).Count(value => value is not null);

    public async Task<int> QueryAsync(long customer) => (await cache.QueryAsync(Collection, 1, customer, customer).ConfigureAwait(false)).Count;

    public bool SupportsRanges => keys == 3;

    public async Task<int> DaysFromAsync(long day, int limit) =>
        (await cache.QueryAsync(Collection, new CacheQuery([KeyRange.AtLeast(2, day)], limit)).ConfigureAwait(false)).Count;

    // The customer first: its index is the narrower one, and the answer comes in customer order (one customer).
    public async Task<int> CustomerDaysAsync(long customer, long from, long to) =>
        (await cache.QueryAsync(Collection, new CacheQuery(KeyRange.Equal(1, customer), KeyRange.Between(2, from, to))).ConfigureAwait(false)).Count;

    public Task PutAsync(long id, long customer, long day, byte[] value) => cache.PutAsync(Collection, Keys(id, customer, day), value);

    public ValueTask DisposeAsync() => mesh.DisposeAsync();
}

/// <summary>
/// Redis: one primary, optionally with replicas (all endpoints given; StackExchange.Redis finds the primary). Items are
/// strings <c>o:{id}</c>, and a set <c>c:{customer}</c> of ids per customer. A query is one call (a read-only Lua
/// script: SMEMBERS, then MGET by chunks). With <c>wait</c> > 0 every write is followed by <c>WAIT wait</c> (the put fails
/// if fewer replicas confirm it within 2 s), like a Mycelis change confirmed by a replica; WAIT blocks its connection,
/// so writes go over a pool of connections, reads over another one. With replica reads, gets and queries prefer the
/// replicas. With ranges, the load also keeps sorted sets scored by day: <c>d</c> (every id) and <c>cd:{customer}</c>
/// (the customer's ids), read by one script call per range (ZRANGE BYSCORE, then MGET).
/// </summary>
internal sealed class RedisTarget(ConnectionMultiplexer reads, ConnectionMultiplexer[] writes, int wait, bool replicaReads, bool ranges) : ITarget
{
    private const string RangeScript = """
        local ids
        if tonumber(ARGV[3]) > 0 then
          ids = redis.call('ZRANGE', KEYS[1], ARGV[1], ARGV[2], 'BYSCORE', 'LIMIT', 0, ARGV[3])
        else
          ids = redis.call('ZRANGE', KEYS[1], ARGV[1], ARGV[2], 'BYSCORE')
        end
        local out = {}
        for i = 1, #ids, 1000 do
          local keys = {}
          for j = i, math.min(i + 999, #ids) do keys[#keys + 1] = 'o:' .. ids[j] end
          local values = redis.call('MGET', unpack(keys))
          for j = 1, #keys do out[#out + 1] = values[j] end
        end
        return out
        """;

    private const string QueryScript = """
        local ids = redis.call('SMEMBERS', KEYS[1])
        local out = {}
        for i = 1, #ids, 1000 do
          local keys = {}
          for j = i, math.min(i + 999, #ids) do keys[#keys + 1] = 'o:' .. ids[j] end
          local values = redis.call('MGET', unpack(keys))
          for j = 1, #keys do out[#out + 1] = values[j] end
        end
        return out
        """;

    // Milliseconds a write waits for its replicas, as Mycelis's default ForwardTimeout.
    private const int WaitTimeout = 2000;

    private readonly CommandFlags readFlags = replicaReads ? CommandFlags.PreferReplica : CommandFlags.PreferMaster;
    private int next;

    public string Name => $"Redis{(wait > 0 ? $", WAIT {wait}" : "")}{(replicaReads ? ", replica reads" : "")}{(ranges ? ", day sorted sets" : "")}";

    public bool SupportsRanges => ranges;

    public static async Task<RedisTarget> ConnectAsync(
        IReadOnlyList<string> endpoints, string? password, int wait, bool replicaReads, int writeConnections, bool ranges)
    {
        async Task<ConnectionMultiplexer> ConnectOneAsync()
        {
            var options = ConfigurationOptions.Parse(string.Join(',', endpoints));
            options.Password = password;
            options.AbortOnConnectFail = true;
            options.AllowAdmin = true; // FLUSHALL before a load
            options.SyncTimeout = options.AsyncTimeout = 30_000;
            return await ConnectionMultiplexer.ConnectAsync(options).ConfigureAwait(false);
        }

        var reads = await ConnectOneAsync().ConfigureAwait(false);
        var writes = new ConnectionMultiplexer[wait > 0 ? Math.Max(1, writeConnections) : 1];
        for (var i = 0; i < writes.Length; i++)
        {
            writes[i] = await ConnectOneAsync().ConfigureAwait(false);
        }

        return new RedisTarget(reads, writes, wait, replicaReads, ranges);
    }

    public Task FlushAsync() => Writer().ExecuteAsync("FLUSHALL", [], CommandFlags.DemandMaster);

    public async Task LoadAsync(IReadOnlyList<(long Id, long Customer, long Day, byte[] Value)> items)
    {
        var db = Writer();
        var batch = db.CreateBatch();
        var tasks = new List<Task>(items.Count * (ranges ? 4 : 2));
        foreach (var (id, customer, day, value) in items)
        {
            tasks.Add(batch.StringSetAsync(ObjectKey(id), value));
            tasks.Add(batch.SetAddAsync(CustomerKey(customer), id));
            if (ranges)
            {
                tasks.Add(batch.SortedSetAddAsync(DaysKey, id, day));
                tasks.Add(batch.SortedSetAddAsync(CustomerDaysKey(customer), id, day));
            }
        }

        var confirmed = wait > 0 ? batch.ExecuteAsync("WAIT", [wait, WaitTimeout], CommandFlags.DemandMaster) : null;
        batch.Execute();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        await CheckAsync(confirmed).ConfigureAwait(false);
    }

    public async Task<int> GetAsync(long id) =>
        (await reads.GetDatabase().StringGetAsync(ObjectKey(id), readFlags).ConfigureAwait(false)) is { HasValue: true } v ? ((byte[])v!).Length : -1;

    public async Task<int> GetManyAsync(long[] ids) =>
        (await reads.GetDatabase().StringGetAsync([.. ids.Select(ObjectKey)], readFlags).ConfigureAwait(false)).Count(value => value.HasValue);

    public async Task<int> QueryAsync(long customer)
    {
        var result = await reads.GetDatabase().ExecuteAsync("EVAL_RO", [QueryScript, 1, CustomerKey(customer)], readFlags).ConfigureAwait(false);
        return result.IsNull ? 0 : ((RedisResult[])result!).Count(v => !v.IsNull);
    }

    public Task<int> DaysFromAsync(long day, int limit) => RangeAsync(DaysKey, day.ToString(CultureInfo.InvariantCulture), "+inf", limit);

    public Task<int> CustomerDaysAsync(long customer, long from, long to) =>
        RangeAsync(CustomerDaysKey(customer), from.ToString(CultureInfo.InvariantCulture), to.ToString(CultureInfo.InvariantCulture), 0);

    private async Task<int> RangeAsync(RedisKey key, string min, string max, int limit)
    {
        var result = await reads.GetDatabase().ExecuteAsync("EVAL_RO", [RangeScript, 1, key, min, max, limit], readFlags).ConfigureAwait(false);
        return result.IsNull ? 0 : ((RedisResult[])result!).Count(v => !v.IsNull);
    }

    public async Task PutAsync(long id, long customer, long day, byte[] value)
    {
        var db = Writer();
        var set = db.StringSetAsync(ObjectKey(id), value);
        var confirmed = wait > 0 ? db.ExecuteAsync("WAIT", [wait, WaitTimeout], CommandFlags.DemandMaster) : null;
        await set.ConfigureAwait(false);
        await CheckAsync(confirmed).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await reads.DisposeAsync().ConfigureAwait(false);
        foreach (var connection in writes)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private IDatabase Writer() => writes[(int)((uint)Interlocked.Increment(ref next) % (uint)writes.Length)].GetDatabase();

    private async Task CheckAsync(Task<RedisResult>? confirmed)
    {
        if (confirmed is not null && (long)await confirmed.ConfigureAwait(false) < wait)
        {
            throw new InvalidOperationException($"Fewer than {wait} replica(s) confirmed the write within {WaitTimeout} ms.");
        }
    }

    private static RedisKey ObjectKey(long id) => "o:" + id.ToString(CultureInfo.InvariantCulture);

    private static RedisKey CustomerKey(long customer) => "c:" + customer.ToString(CultureInfo.InvariantCulture);

    private static readonly RedisKey DaysKey = "d";

    private static RedisKey CustomerDaysKey(long customer) => "cd:" + customer.ToString(CultureInfo.InvariantCulture);
}
