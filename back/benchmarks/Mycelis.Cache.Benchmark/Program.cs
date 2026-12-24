// The same workload against a Mycelis cache mesh, a Redis server or FrozenCache servers.
//
//   dotnet run -c Release --project benchmarks/Mycelis.Cache.Benchmark -- --target mycelis --endpoints 127.0.0.1:6300,127.0.0.1:6301,127.0.0.1:6302
//   dotnet run -c Release --project benchmarks/Mycelis.Cache.Benchmark -- --target redis --endpoints myserver:6379   (password: REDIS_PASSWORD)
//   ... --target redis --redis-wait 1 --endpoints host:7379,host:7380,host:7381   (a primary and its replicas; see linux/bench.sh)
//   dotnet run -c Release --project benchmarks/Mycelis.Cache.Benchmark -- --target frozencache --keys 2 --endpoints localhost:5123,localhost:5124,localhost:5125
//
//   --items N         items loaded (default 1000000); ids 0..N-1, customer = N/20 customers (skewed), day = 3650 days
//   --value N         average value size in bytes (default 200, uniform from N/2 to 3N/2)
//   --concurrency N   requests in flight (default 64; Redis: one multiplexed connection for reads)
//   --connections N   Mycelis: connections per node, each carrying many requests at once (default 4)
//   --tls             Mycelis: connect with TLS (required by a mesh that uses it, Mesh:Tls)
//   --seconds N       duration of each run (default 10)
//   --batch N         items per load batch (default 1000)
//   --no-load         skip the load (the data is already there)
//   --keys N          Mycelis and FrozenCache: keys per item, 2 (id, customer) or 3 (id, customer, day; default); the collection is created with it
//   --replica-reads   gets and queries answered by every node from its copy (Mycelis: spread over the nodes; Redis: replicas preferred)
//   --redis-wait N    Redis: WAIT N after every write (put, load batch): confirmed by N replicas, as Mycelis is by one (default 0)
//   --redis-connections N   Redis with --redis-wait: connections for writes, since WAIT blocks its connection (default 16)
//   --get-many N      ids per call in the "get many" run (default 100, 0 skips it): Mycelis GetManyAsync, Redis MGET, one request each
//   --feed            Mycelis: load by one streamed feed of the whole data set (pages of 4 MiB, switched in at the end), not by batches
//   --no-ranges       skip the range runs (Redis: no day sorted sets at load, as before they existed)
//   --fc-multiplexed N   FrozenCache: multiplexed connections per server for gets (0 = classic connections only; needs
//                     the client built from source: -p:FrozenCacheRoot=<FrozenCache repository>)
//   --fc-inline       FrozenCache: callers of multiplexed gets resume on the connection's read loop (Aggregator.InlineCompletions;
//                     a client built from source)
//
// Range runs (3 keys; FrozenCache has no range reads, so they are skipped there): "days from d, first 100" (day >= d,
// no upper bound, in day order) and "customer + 365 days" (the customer of a random item and a 365-day window).
// Mycelis: one query each (CacheQuery); Redis: sorted sets scored by day, kept at load (d, cd:{customer}), read by
// one script call (ZRANGE BYSCORE [LIMIT], then MGET).
//
// A Mycelis put is confirmed once the master applied it and a replica holds it; a Redis put once the primary has it in
// memory, or with --redis-wait N once N replicas have it (persistence as the servers are configured). FrozenCache is loaded by one feed of the whole data set, streamed to
// every server in parallel (a new version, switched in once complete); it has no puts, so their runs are skipped.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Mycelis.Cache.Benchmark;
using Mycelis.Mesh;

// Windows 11 throttles processes without a visible window (EcoQoS: E-cores, low clocks), which cut every local
// setup to ~90K gets/s here; the servers need the same (see results/).
PowerThrottling.Disable();

var options = Options.Parse(args);

// Linux: socket continuations on the polling thread, as the Mycelis servers do (DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=0 to compare).
// Not for FrozenCache: its client reads and writes sockets synchronously (feeds, connection setup), which stalls for good
// on a polling thread (a 20M-item feed hung on Linux).
if (options.Target != "frozencache")
{
    SocketTuning.EnableInlineCompletions();
}
await using ITarget target = options.Target switch
{
    "mycelis" => await MycelisTarget.ConnectAsync(await ResolveAsync(options.Endpoints), options.Connections, options.ReplicaReads, options.Keys, options.Tls),
    "redis" => await RedisTarget.ConnectAsync(
        options.Endpoints, Environment.GetEnvironmentVariable("REDIS_PASSWORD"), options.RedisWait, options.ReplicaReads, options.RedisConnections, options.Ranges),
    "frozencache" => await FrozenCacheTarget.ConnectAsync(options.Endpoints, options.Concurrency, options.Keys, options.FrozenCacheMultiplexed, options.FrozenCacheInline),
    _ => throw new ArgumentException("--target mycelis | redis | frozencache"),
};

var data = new Data(options.Items, options.ValueSize);
Console.WriteLine($"# Cache benchmark: {target.Name}");
Console.WriteLine();
Console.WriteLine($"- {options.Items:N0} items, values {options.ValueSize / 2}-{options.ValueSize * 3 / 2} bytes, {data.Customers:N0} customers (skewed), {options.Concurrency} requests in flight, {options.Seconds} s per run");
Console.WriteLine($"- client: {Environment.ProcessorCount} logical processors, .NET {Environment.Version}, endpoints {string.Join(", ", options.Endpoints)}");
Console.WriteLine();

if (options.Load && target is IFeedTarget feeder && (options.Feed || !target.SupportsPuts))
{
    var clock = Stopwatch.StartNew();
    await feeder.FeedAsync(Enumerable.Range(0, options.Items).Select(data.Item));
    Console.WriteLine($"Feed: {options.Items:N0} items in {clock.Elapsed.TotalSeconds:0.0} s ({options.Items / clock.Elapsed.TotalSeconds:N0} items/s, one streamed feed to every server).");
    Console.WriteLine();
}
else if (options.Load)
{
    if (target is RedisTarget redis)
    {
        await redis.FlushAsync();
    }

    var clock = Stopwatch.StartNew();
    using var gate = new SemaphoreSlim(4);
    var loads = new List<Task>();
    for (var start = 0; start < options.Items; start += options.Batch)
    {
        var batch = Enumerable.Range(start, Math.Min(options.Batch, options.Items - start)).Select(data.Item).ToList();
        await gate.WaitAsync();
        loads.Add(Task.Run(async () =>
        {
            try
            {
                await target.LoadAsync(batch);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    await Task.WhenAll(loads);
    Console.WriteLine($"Load: {options.Items:N0} items in {clock.Elapsed.TotalSeconds:0.0} s ({options.Items / clock.Elapsed.TotalSeconds:N0} items/s, batches of {options.Batch}, 4 in flight).");
    Console.WriteLine();
}

Console.WriteLine("Items/op: items found per operation (a query by the customer of a random item favours the big customers).");
Console.WriteLine();
var clientGc = new List<string>();
Console.WriteLine("| operation | ops/s | items/op | p50 | p99 | p99.9 | max | errors |");
Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|");
await RunAsync("get by id", async (random, _) => await target.GetAsync(random.NextInt64(options.Items)) >= 0 ? 1 : 0);
if (options.GetMany > 0)
{
    await RunAsync($"get many ({options.GetMany} ids)", (random, _) =>
    {
        var ids = new long[options.GetMany];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = random.NextInt64(options.Items);
        }

        return target.GetManyAsync(ids);
    });
}

await RunAsync("query by customer", (random, _) => target.QueryAsync(data.Customer(random.NextInt64(options.Items))));
if (options.Ranges && target.SupportsRanges)
{
    await RunAsync("range: days from d, first 100", (random, _) => target.DaysFromAsync(Data.FirstDay + random.Next(Data.DayCount), 100));
    await RunAsync("range: customer + 365 days", (random, _) =>
    {
        var from = Data.FirstDay + random.Next(Data.DayCount);
        return target.CustomerDaysAsync(data.Customer(random.NextInt64(options.Items)), from, from + 364);
    });
}

if (!target.SupportsPuts)
{
    PrintClientGc();
    return;
}

await RunAsync("put (replace value)", async (random, _) =>
{
    var id = random.NextInt64(options.Items);
    await target.PutAsync(id, data.Customer(id), data.Day(id), data.Value(random));
    return 0;
});
await RunAsync("mixed 90 % get / 10 % put", async (random, _) =>
{
    var id = random.NextInt64(options.Items);
    if (random.Next(10) != 0)
    {
        return await target.GetAsync(id) >= 0 ? 1 : 0;
    }

    await target.PutAsync(id, data.Customer(id), data.Day(id), data.Value(random));
    return 0;
});

PrintClientGc();
return;

// The load client's own collections during each run: its pauses delay every request in flight, whatever the target.
void PrintClientGc()
{
    Console.WriteLine();
    Console.WriteLine("Client GC during each run (the client's own pauses delay its requests, whatever the target):");
    Console.WriteLine();
    foreach (var note in clientGc)
    {
        Console.WriteLine($"- {note}");
    }
}

async Task RunAsync(string name, Func<Random, int, Task<int>> operation)
{
    // Warm-up.
    var warm = new Random(0);
    for (var i = 0; i < 200; i++)
    {
        await operation(warm, 0);
    }

    using var gc = new GcWatch();
    var stop = Stopwatch.StartNew();
    var duration = TimeSpan.FromSeconds(options.Seconds);
    var latencies = new List<long>[options.Concurrency];
    var errors = 0L;
    var found = 0L;
    string? firstError = null;
    var workers = Enumerable.Range(0, options.Concurrency).Select(w => Task.Run(async () =>
    {
        var random = new Random(1000 + w);
        var mine = latencies[w] = new List<long>(100_000);
        while (stop.Elapsed < duration)
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                Interlocked.Add(ref found, await operation(random, w));
                mine.Add(Stopwatch.GetTimestamp() - start);
            }
            catch (Exception e)
            {
                Interlocked.Increment(ref errors);
                Interlocked.CompareExchange(ref firstError, e.Message, null);
            }
        }
    })).ToArray();
    await Task.WhenAll(workers);
    var seconds = stop.Elapsed.TotalSeconds;
    var all = latencies.SelectMany(l => l).Order().ToArray();
    string P(double q) => all.Length == 0 ? "-" : Micros(all[Math.Min(all.Length - 1, (int)(all.Length * q))]);
    clientGc.Add($"{name}: {gc.Summary()}");
    Console.WriteLine($"| {name} | {all.Length / seconds:N0} | {(double)found / Math.Max(1, all.Length):0.#} | {P(0.5)} | {P(0.99)} | {P(0.999)} | {(all.Length == 0 ? "-" : Micros(all[^1]))} | {errors}{(firstError is null ? "" : $" ({firstError})")} |");
}

static string Micros(long ticks)
{
    var us = ticks * 1e6 / Stopwatch.Frequency;
    return us >= 1000 ? $"{us / 1000:0.00} ms" : $"{us:0} us";
}

static async Task<string[]> ResolveAsync(string[] endpoints)
{
    var resolved = new List<string>();
    foreach (var endpoint in endpoints)
    {
        resolved.Add((await NodeAddressResolver.ResolveAsync(endpoint)).ToString());
    }

    return [.. resolved];
}

/// <summary>The data set, computed from the item number (so every run and target uses the same items).</summary>
internal sealed class Data(int items, int valueSize)
{
    private readonly byte[] pool = Enumerable.Range(0, 1 << 20).Select(i => (byte)(i * 31)).ToArray();

    public long Customers { get; } = Math.Max(1, items / 20);

    public long Customer(long id)
    {
        var u = Mix(id) / (double)ulong.MaxValue;
        return (long)(Customers * u * u);
    }

    public const long FirstDay = 20_000;

    public const int DayCount = 3650;

    public long Day(long id) => FirstDay + (long)(Mix(id ^ 0x5555) % DayCount);

    public (long Id, long Customer, long Day, byte[] Value) Item(int id) => (id, Customer(id), Day(id), Value(new Random(id)));

    public byte[] Value(Random random)
    {
        var length = random.Next(valueSize / 2, (valueSize * 3 / 2) + 1);
        return pool.AsSpan(random.Next(pool.Length - length), length).ToArray();
    }

    private static ulong Mix(long id)
    {
        var z = (ulong)id + 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

internal sealed record Options(
    string Target, string[] Endpoints, int Items, int ValueSize, int Concurrency, int Seconds, int Batch, bool Load, bool ReplicaReads, int Keys, bool Feed,
    int RedisWait, int RedisConnections, int GetMany, int Connections, bool Ranges = true, int? FrozenCacheMultiplexed = null, bool Tls = false,
    bool FrozenCacheInline = false)
{
    public static Options Parse(string[] args)
    {
        var options = new Options(string.Empty, [], 1_000_000, 200, 64, 10, 1000, true, false, 3, false, 0, 16, 100, 4);
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            int Int() => int.Parse(Next(), CultureInfo.InvariantCulture);
            options = args[i] switch
            {
                "--target" => options with { Target = Next() },
                "--endpoints" => options with { Endpoints = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) },
                "--items" => options with { Items = Int() },
                "--value" => options with { ValueSize = Int() },
                "--concurrency" => options with { Concurrency = Int() },
                "--seconds" => options with { Seconds = Int() },
                "--batch" => options with { Batch = Int() },
                "--no-load" => options with { Load = false },
                "--replica-reads" => options with { ReplicaReads = true },
                "--feed" => options with { Feed = true },
                "--no-ranges" => options with { Ranges = false },
                "--tls" => options with { Tls = true },
                "--redis-wait" => options with { RedisWait = Int() },
                "--connections" => options with { Connections = Int() },
                "--fc-multiplexed" => options with { FrozenCacheMultiplexed = Int() },
                "--fc-inline" => options with { FrozenCacheInline = true },
                "--get-many" => options with { GetMany = Int() },
                "--redis-connections" => options with { RedisConnections = Int() },
                "--keys" => options with { Keys = Int() is var keys and (2 or 3) ? keys : throw new ArgumentException("--keys is 2 or 3") },
                _ => throw new ArgumentException($"Unknown option {args[i]}"),
            };
        }

        return options.Endpoints.Length == 0 ? throw new ArgumentException("--endpoints is needed") : options;
    }
}

/// <summary>Opts this process out of Windows power throttling (EcoQoS), so it is not moved to efficiency cores.</summary>
internal static partial class PowerThrottling
{
    public static void Disable()
    {
        if (OperatingSystem.IsWindows())
        {
            // ProcessPowerThrottling = 4; control execution speed (1) and timer resolution (4); state 0 = never throttle.
            var state = new State { Version = 1, ControlMask = 5, StateMask = 0 };
            _ = SetProcessInformation(GetCurrentProcess(), 4, ref state, (uint)Marshal.SizeOf<State>());
        }
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(nint process, int informationClass, ref State information, uint size);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }
}

/// <summary>
/// The collections of this process while it lives: count per generation, total pause, longest pause (sampled every
/// 5 ms; two collections within one sample count as one for the longest).
/// </summary>
internal sealed class GcWatch : IDisposable
{
    private readonly int[] counts = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
    private readonly TimeSpan pause = GC.GetTotalPauseDuration();
    private readonly Timer timer;
    private long lastIndex = GC.GetGCMemoryInfo(GCKind.Any).Index;
    private double longest;
    private int longestGeneration;

    public GcWatch() => timer = new Timer(_ => Sample(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(5));

    private void Sample()
    {
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        lock (timer)
        {
            if (info.Index == lastIndex)
            {
                return;
            }

            lastIndex = info.Index;
            var total = 0.0;
            foreach (var duration in info.PauseDurations)
            {
                total += duration.TotalMilliseconds;
            }

            if (total > longest)
            {
                longest = total;
                longestGeneration = info.Generation;
            }
        }
    }

    public string Summary()
    {
        Sample();
        lock (timer)
        {
            return $"gen0 {GC.CollectionCount(0) - counts[0]}, gen1 {GC.CollectionCount(1) - counts[1]}, gen2 {GC.CollectionCount(2) - counts[2]}, " +
                $"paused {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:0} ms, longest {longest:0.0} ms (gen{longestGeneration})";
        }
    }

    public void Dispose() => timer.Dispose();
}
