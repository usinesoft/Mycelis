// The same workload against a Mycelis cache mesh or a Redis server.
//
//   dotnet run -c Release --project benchmarks/Mycelis.Cache.Benchmark -- --target mycelis --endpoints 127.0.0.1:6300,127.0.0.1:6301,127.0.0.1:6302
//   dotnet run -c Release --project benchmarks/Mycelis.Cache.Benchmark -- --target redis --endpoints myserver:6379   (password: REDIS_PASSWORD)
//
//   --items N         items loaded (default 1000000); ids 0..N-1, customer = N/20 customers (skewed), day = 3650 days
//   --value N         average value size in bytes (default 200, uniform from N/2 to 3N/2)
//   --concurrency N   requests in flight (default 64; Mycelis: one connection each, Redis: one multiplexed connection)
//   --seconds N       duration of each run (default 10)
//   --batch N         items per load batch (default 1000)
//   --no-load         skip the load (the data is already there)
//   --keys N          Mycelis: keys per item, 2 (id, customer) or 3 (id, customer, day; default); the collection is created with it
//   --replica-reads   Mycelis: gets and queries answered by every node from its copy (spread), not only by the master
//
// A Mycelis put is confirmed once the master applied it and a replica holds it; a Redis put once the server has it in
// memory (no replication, no persistence wait).

using System.Diagnostics;
using System.Globalization;
using Mycelis.Cache.Benchmark;
using Mycelis.Mesh;

var options = Options.Parse(args);
await using ITarget target = options.Target switch
{
    "mycelis" => await MycelisTarget.ConnectAsync(await ResolveAsync(options.Endpoints), options.Concurrency, options.ReplicaReads, options.Keys),
    "redis" => await RedisTarget.ConnectAsync(options.Endpoints[0], Environment.GetEnvironmentVariable("REDIS_PASSWORD")),
    _ => throw new ArgumentException("--target mycelis | redis"),
};

var data = new Data(options.Items, options.ValueSize);
Console.WriteLine($"# Cache benchmark: {target.Name}");
Console.WriteLine();
Console.WriteLine($"- {options.Items:N0} items, values {options.ValueSize / 2}-{options.ValueSize * 3 / 2} bytes, {data.Customers:N0} customers (skewed), {options.Concurrency} requests in flight, {options.Seconds} s per run");
Console.WriteLine($"- client: {Environment.ProcessorCount} logical processors, .NET {Environment.Version}, endpoints {string.Join(", ", options.Endpoints)}");
Console.WriteLine();

if (options.Load)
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
Console.WriteLine("| operation | ops/s | items/op | p50 | p99 | p99.9 | max | errors |");
Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|");
await RunAsync("get by id", async (random, _) => await target.GetAsync(random.NextInt64(options.Items)) >= 0 ? 1 : 0);
await RunAsync("query by customer", (random, _) => target.QueryAsync(data.Customer(random.NextInt64(options.Items))));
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

return;

async Task RunAsync(string name, Func<Random, int, Task<int>> operation)
{
    // Warm-up.
    var warm = new Random(0);
    for (var i = 0; i < 200; i++)
    {
        await operation(warm, 0);
    }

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

    public long Day(long id) => 20_000 + (long)(Mix(id ^ 0x5555) % 3650);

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

internal sealed record Options(string Target, string[] Endpoints, int Items, int ValueSize, int Concurrency, int Seconds, int Batch, bool Load, bool ReplicaReads, int Keys)
{
    public static Options Parse(string[] args)
    {
        var options = new Options(string.Empty, [], 1_000_000, 200, 64, 10, 1000, true, false, 3);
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
                "--keys" => options with { Keys = Int() is var keys and (2 or 3) ? keys : throw new ArgumentException("--keys is 2 or 3") },
                _ => throw new ArgumentException($"Unknown option {args[i]}"),
            };
        }

        return options.Endpoints.Length == 0 ? throw new ArgumentException("--endpoints is needed") : options;
    }
}
