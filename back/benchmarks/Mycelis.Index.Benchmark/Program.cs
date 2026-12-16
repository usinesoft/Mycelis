// Benchmark of the copy-on-write B+tree indexes against read-only layouts, then under writes and mixed load.
//
//   dotnet run -c Release --project benchmarks/Mycelis.Index.Benchmark -- [options]
//
//   --items N            items (default 20000000)
//   --capacity N         B+tree node capacity, 4 to 64 (default 64)
//   --fill F             fill of the nodes built by a feed (default 0.9)
//   --source S           synthetic (default) | frozencache
//   --frozen DIR         FrozenCache version directory for --source frozencache
//   --seconds N          duration of each mixed read/write run (default 10)
//   --readers N          reader threads in the mixed runs (default: processors - 2)
//   --no-baselines       skip the read-only layouts
//
// Server GC: set DOTNET_gcServer=1 before running.

using System.Diagnostics;
using System.Runtime;
using Mycelis.Index;
using Mycelis.Index.Benchmark;

var options = Options.Parse(args);
using var gc = new GcMonitor();

Console.WriteLine("# Mycelis.Index benchmark");
Console.WriteLine();
Console.WriteLine($"- {Environment.ProcessorCount} logical processors, .NET {Environment.Version}, GC {(GCSettings.IsServerGC ? "server" : "workstation")} {GCSettings.LatencyMode}");
Console.WriteLine($"- items {options.Items:N0}, node capacity {options.Capacity}, feed fill {options.Fill:0.##}");

var total = Stopwatch.StartNew();
var clock = Stopwatch.StartNew();
var data = options.Source == "frozencache"
    ? DataSet.FromFrozenCache(options.FrozenDirectory ?? throw new ArgumentException("--frozen DIR is needed"), options.Items)
    : DataSet.Synthetic(options.Items);
Console.WriteLine($"- data: {data.Description}; {data.Count:N0} items loaded in {clock.Elapsed.TotalSeconds:0.0} s");
Console.WriteLine();

// ---------------------------------------------------------------- feed
var before = Managed();
var collection = new IndexedCollection(3, options.Capacity);
clock.Restart();
Feed(collection, data, options.Fill);
var feedSeconds = clock.Elapsed.TotalSeconds;
var btreeBytes = Managed() - before;
var fedView = WeakCurrent(collection);

Console.WriteLine("## Feed (bulk build)");
Console.WriteLine();
Console.WriteLine("| structure | build | managed memory | bytes/item |");
Console.WriteLine("|---|---:|---:|---:|");
Console.WriteLine($"| B+tree collection | {feedSeconds:0.0} s | {Mb(btreeBytes)} | {(double)btreeBytes / data.Count:0.0} |");
PrintTreeShapes(collection);

// ---------------------------------------------------------------- lookups
var random = new Random(1);
var primaryProbes = Enumerable.Range(0, 1_000_000).Select(_ => data.Keys[0][random.Next(data.Count)]).ToArray();
var customerProbes = Enumerable.Range(0, 1_000_000).Select(_ => data.Keys[1][random.Next(data.Count)]).ToArray();
var dayProbes = Enumerable.Range(0, 2_000).Select(_ => data.Keys[2][random.Next(data.Count)]).ToArray();

CompareLookups(collection, data, options.Baselines, primaryProbes, customerProbes, dayProbes);
Managed();

MeasureComponents(collection, data, primaryProbes, random);

// ---------------------------------------------------------------- writes
Console.WriteLine("## Writes (one writer, no readers)");
Console.WriteLine();
Console.WriteLine("Each run lasts up to 3 s or 2M items. Copied = B+tree nodes + document chunks/pages copied per item; reused = share of those taken from the pool of retired nodes; allocated = managed bytes allocated per item.");
Console.WriteLine();
Console.WriteLine("| operation | tx size | items/s | tx/s | copied/item | reused | allocated/item | GC gen0/1/2 | GC pauses (max) |");
Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---|---:|");

var workload = new Workload(data);
foreach (var size in new[] { 1, 100 })
{
    RunWrites("update value (same keys)", size, workload.UpdateValue);
}

foreach (var size in new[] { 1, 10, 100, 1000 })
{
    RunWrites("update keys 1 and 2", size, workload.UpdateKeys);
}

RunWrites("insert", 100, workload.Insert);
RunWrites("delete", 100, workload.Delete, maxItems: workload.Inserted);
Console.WriteLine();

Console.WriteLine($"After the writes: {CurrentCount(collection):N0} documents, managed heap {Mb(Managed())} (input columns included); {HeapInfo()}; first view still alive: {fedView.IsAlive}.");
PrintTreeShapes(collection);
Console.WriteLine();

// ---------------------------------------------------------------- mixed
Console.WriteLine($"## Readers while a writer commits ({options.Readers} reader threads, {options.Seconds} s per run)");
Console.WriteLine();
Console.WriteLine("Readers: 80 % primary lookups, 20 % customer lookups, each under its own read lease. Writer: transactions of 10 key updates. Latency sampled on every 16th read. Reused: share of the writer's new nodes taken from the pool; allocated: by the writer thread, per item.");
Console.WriteLine();
Console.WriteLine("| writer | reads/s | p50 | p99 | p99.9 | max | writer items/s | reused | allocated/item | GC pauses | GC pause total | GC pause max |");
Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
RunMixed("none", writerRate: 0);
RunMixed("20,000 items/s", writerRate: 20_000);
RunMixed("as fast as possible", writerRate: -1);
Console.WriteLine();
Console.WriteLine($"Total time {total.Elapsed:mm\\:ss}.");

return;

[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static void PrintTreeShapes(IndexedCollection collection)
{
    var view = collection.Current;
    Console.WriteLine();
    Console.WriteLine("| index | entries | height | leaves | leaf fill | estimated bytes |");
    Console.WriteLine("|---|---:|---:|---:|---:|---:|");
    for (var k = 0; k < view.KeyCount; k++)
    {
        var s = view.Index(k).GetStats();
        Console.WriteLine($"| key{k} | {s.Entries:N0} | {s.Height} | {s.Leaves:N0} | {s.LeafFill:P0} | {Mb(s.Bytes)} |");
    }

    Console.WriteLine($"| document table | {view.Docs.Count:N0} | | | | {Mb(view.Docs.Bytes)} |");
    Console.WriteLine();
}

void RunWrites(string name, int size, Action<CollectionTransaction, Random> operation, long maxItems = 2_000_000)
{
    var rng = new Random(size);
    Managed();
    gc.Take();
    var g0 = GC.CollectionCount(0);
    var g1 = GC.CollectionCount(1);
    var g2 = GC.CollectionCount(2);
    var allocated = GC.GetTotalAllocatedBytes(true);
    var pool = collection.Pool;
    long items = 0, transactions = 0, copied = 0;
    var watch = Stopwatch.StartNew();
    while (items < maxItems && watch.Elapsed.TotalSeconds < 3)
    {
        using var tx = collection.Begin();
        var count = (int)Math.Min(size, maxItems - items);
        for (var i = 0; i < count; i++)
        {
            operation(tx, rng);
        }

        copied += tx.BlocksCopied;
        tx.Commit();
        items += count;
        transactions++;
    }

    var seconds = watch.Elapsed.TotalSeconds;
    allocated = GC.GetTotalAllocatedBytes(true) - allocated;
    var pauses = gc.Take();
    Console.WriteLine($"| {name} | {size} | {Rate(items / seconds)} | {Rate(transactions / seconds)} | {(double)copied / items:0.0} | {Reuse(pool, collection.Pool)} | {Bytes((double)allocated / items)} | {GC.CollectionCount(0) - g0}/{GC.CollectionCount(1) - g1}/{GC.CollectionCount(2) - g2} | {pauses.Count} ({pauses.MaxMs:0.0} ms) |");
}

void RunMixed(string label, int writerRate)
{
    Managed();
    gc.Take();
    var pool = collection.Pool;
    long writerAllocated = 0;
    using var stop = new CancellationTokenSource();
    var reads = new long[options.Readers];
    var samples = new List<long>[options.Readers];
    var threads = new List<Thread>();
    for (var r = 0; r < options.Readers; r++)
    {
        var id = r;
        samples[id] = new List<long>(4_000_000);
        threads.Add(new Thread(() =>
        {
            var rng = new Random(100 + id);
            var scratch = new List<int>();
            var reader = new BTreeIndexes(collection);
            long count = 0, sink = 0;
            while (!stop.IsCancellationRequested)
            {
                for (var i = 0; i < 16; i++)
                {
                    var timed = i == 0;
                    var start = timed ? Stopwatch.GetTimestamp() : 0;
                    var n = rng.Next();
                    sink += n % 5 != 0
                        ? reader.Primary(primaryProbes[n % primaryProbes.Length])
                        : reader.Secondary(1, customerProbes[n % customerProbes.Length], scratch);
                    if (timed)
                    {
                        samples[id].Add(Stopwatch.GetTimestamp() - start);
                    }
                }

                count += 16;
            }

            reads[id] = count;
            GC.KeepAlive(sink);
        }) { IsBackground = true });
    }

    long written = 0;
    var writer = new Thread(() =>
    {
        if (writerRate == 0)
        {
            return;
        }

        var rng = new Random(7);
        var watch = Stopwatch.StartNew();
        var start = GC.GetAllocatedBytesForCurrentThread();
        while (!stop.IsCancellationRequested)
        {
            using (var tx = collection.Begin())
            {
                for (var i = 0; i < 10; i++)
                {
                    workload.UpdateKeys(tx, rng);
                }

                tx.Commit();
            }

            written += 10;
            if (writerRate > 0)
            {
                while (written / watch.Elapsed.TotalSeconds > writerRate && !stop.IsCancellationRequested)
                {
                    Thread.Sleep(0);
                }
            }
        }

        writerAllocated = GC.GetAllocatedBytesForCurrentThread() - start;
    }) { IsBackground = true };

    var clockMixed = Stopwatch.StartNew();
    threads.ForEach(t => t.Start());
    writer.Start();
    Thread.Sleep(TimeSpan.FromSeconds(options.Seconds));
    stop.Cancel();
    threads.ForEach(t => t.Join());
    writer.Join();
    var seconds = clockMixed.Elapsed.TotalSeconds;
    var pauses = gc.Take();

    var all = samples.SelectMany(s => s).Order().ToArray();
    string P(double q) => Micros(all[Math.Min(all.Length - 1, (int)(all.Length * q))]);
    Console.WriteLine($"| {label} | {Rate(reads.Sum() / seconds)} | {P(0.5)} | {P(0.99)} | {P(0.999)} | {Micros(all[^1])} | {(writerRate == 0 ? "-" : Rate(written / seconds))} | {(writerRate == 0 ? "-" : Reuse(pool, collection.Pool))} | {(writerRate == 0 ? "-" : Bytes((double)writerAllocated / written))} | {pauses.Count} | {pauses.TotalMs:0} ms | {pauses.MaxMs:0.0} ms |");
}

// The read-only layouts live only in this method, so they are collected before the write phases.
[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static void CompareLookups(IndexedCollection collection, DataSet data, bool baselines, long[] primaryProbes, long[] customerProbes, long[] dayProbes)
{
    var structures = new List<IReadIndexes> { new BTreeIndexes(collection) };
    if (baselines)
    {
        foreach (var make in new Func<IReadIndexes>[] { () => new SortedArrayIndexes(data), () => new FrozenCacheIndexes(data) })
        {
            var before = Managed();
            var clock = Stopwatch.StartNew();
            var structure = make();
            var seconds = clock.Elapsed.TotalSeconds;
            var bytes = Managed() - before;
            structures.Add(structure);
            Console.WriteLine($"| {structure.Name} | {seconds:0.0} s | {Mb(bytes)} | {(double)bytes / data.Count:0.0} |");
        }
    }

    Console.WriteLine();
    Console.WriteLine("Memory: managed heap growth after a full collection; the input columns are not counted. The B+tree figure includes the document table (keys and location of every document), which the read-only layouts do not need to update in place.");
    Console.WriteLine();

    Console.WriteLine("## Lookups (read only)");
    Console.WriteLine();
    Console.WriteLine($"Primary: 1 document. Customer (key1): {(double)data.Count / Math.Max(1, data.Count / 20):0} documents on average (skewed). Day (key2): about {data.Count / 3650:N0} documents. Each lookup also reads every document's location.");
    Console.WriteLine();
    Console.WriteLine("| structure | threads | primary | customer | day (docs/s) |");
    Console.WriteLine("|---|---:|---:|---:|---:|");
    foreach (var structure in structures)
    {
        foreach (var threads in new[] { 1, Environment.ProcessorCount })
        {
            var p = Throughput(threads, 2_000_000L * threads, (_, i, _) => structure.Primary(primaryProbes[i % primaryProbes.Length]));
            var c = Throughput(threads, 500_000L * threads, (_, i, s) => structure.Secondary(1, customerProbes[i % customerProbes.Length], s));
            long dayDocs = 0;
            var d = Throughput(threads, 200L * threads, (_, i, s) =>
            {
                var sum = structure.Secondary(2, dayProbes[i % dayProbes.Length], s);
                Interlocked.Add(ref dayDocs, data.Count / 3650);
                return sum;
            });
            Console.WriteLine($"| {structure.Name} | {threads} | {Rate(p.OpsPerSecond)} ({p.NsPerOp:0} ns) | {Rate(c.OpsPerSecond)} ({c.NsPerOp:0} ns) | {Rate(dayDocs / d.Seconds)} |");
        }
    }

    Console.WriteLine();
}

// No view may live in a local or temporary of the top-level code: the JIT may keep it alive until the program ends.
[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static void Feed(IndexedCollection collection, DataSet data, double fill) => collection.Feed(data.Keys, data.Locations, fill);

[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static WeakReference WeakCurrent(IndexedCollection collection) => new(collection.Current);

[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static int CurrentCount(IndexedCollection collection) => collection.Current.Count;
// Where a B+tree read spends its time: the index descent, the document table, or memory itself (a flat array).
// A method of its own: a view held in a local of the long-running top-level code would stay alive to the end.
[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static void MeasureComponents(IndexedCollection collection, DataSet data, long[] primaryProbes, Random random)
{
    var view = collection.Current;
    var docProbes = Enumerable.Range(0, 1_000_000).Select(_ => random.Next(data.Count)).ToArray();
    var flat = data.Locations;
    var descent = Throughput(1, 2_000_000, (_, i, _) => view.TryGet(primaryProbes[i % primaryProbes.Length], out var doc) ? doc : 0);
    var table = Throughput(1, 2_000_000, (_, i, _) => view.GetLocation(docProbes[i % docProbes.Length]).Length);
    var array = Throughput(1, 2_000_000, (_, i, _) => flat[docProbes[i % docProbes.Length]].Length);
    var lease = Throughput(1, 10_000_000, (_, _, _) =>
    {
        using var held = collection.Read();
        return held.View.Count;
    });
    var leases = Throughput(Environment.ProcessorCount, 10_000_000L * Environment.ProcessorCount, (_, _, _) =>
    {
        using var held = collection.Read();
        return held.View.Count;
    });
    Console.WriteLine("## Read components (1 thread, random)");
    Console.WriteLine();
    Console.WriteLine($"| primary index descent | {descent.NsPerOp:0} ns |");
    Console.WriteLine("|---|---:|");
    Console.WriteLine($"| document table location | {table.NsPerOp:0} ns |");
    Console.WriteLine($"| flat location array (memory latency) | {array.NsPerOp:0} ns |");
    Console.WriteLine($"| read lease (take and release) | {lease.NsPerOp:0} ns |");
    Console.WriteLine($"| read lease, {Environment.ProcessorCount} threads | {leases.NsPerOp:0} ns per thread |");
    Console.WriteLine();
}
static (double OpsPerSecond, double NsPerOp, double Seconds) Throughput(int threads, long totalOps, Func<int, int, List<int>, long> operation)
{
    // Warm-up (JIT, caches).
    var warm = new List<int>();
    for (var i = 0; i < 1000; i++)
    {
        operation(0, i, warm);
    }

    long sink = 0;
    var perThread = totalOps / threads;
    using var go = new ManualResetEventSlim();
    var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
    {
        var scratch = new List<int>();
        long local = 0;
        go.Wait();
        var offset = t * 7919;
        for (long i = 0; i < perThread; i++)
        {
            local += operation(t, (int)((i + offset) & 0x7FFFFFFF), scratch);
        }

        Interlocked.Add(ref sink, local);
    })).ToList();
    workers.ForEach(w => w.Start());
    var watch = Stopwatch.StartNew();
    go.Set();
    workers.ForEach(w => w.Join());
    var seconds = watch.Elapsed.TotalSeconds;
    GC.KeepAlive(sink);
    return (perThread * threads / seconds, seconds * 1e9 * threads / (perThread * threads), seconds);
}

static long Managed()
{
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    return GC.GetTotalMemory(false);
}

static string HeapInfo()
{
    var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
    var generations = string.Join(", ", info.GenerationInfo.ToArray().Select((g, i) => $"{(i < 3 ? $"gen{i}" : i == 3 ? "LOH" : "POH")} {Mb(g.SizeAfterBytes)} ({Mb(g.FragmentationAfterBytes)} free)"));
    return $"heap {Mb(info.HeapSizeBytes)}, fragmented {Mb(info.FragmentedBytes)}, promoted {Mb(info.PromotedBytes)}: {generations}";
}

static string Reuse(PoolStats before, PoolStats after)
{
    var reused = after.Reused - before.Reused;
    var made = reused + after.Allocated - before.Allocated;
    return made == 0 ? "-" : $"{(double)reused / made:P1}";
}

static string Mb(long bytes) => $"{bytes / (1024.0 * 1024):N0} MB";

static string Bytes(double bytes) => bytes >= 1024 ? $"{bytes / 1024:0.0} KB" : $"{bytes:0} B";

static string Rate(double perSecond) => perSecond >= 1e6 ? $"{perSecond / 1e6:0.00} M" : perSecond >= 1e3 ? $"{perSecond / 1e3:0.0} K" : $"{perSecond:0}";

static string Micros(long ticks) => $"{ticks * 1e6 / Stopwatch.Frequency:0.0} µs";

/// <summary>The writes of the benchmark, on the data set's keys (kept up to date as keys change).</summary>
internal sealed class Workload(DataSet data)
{
    private readonly long[] keys = new long[3];
    private long inserted;
    private long deleted;

    public long Inserted => inserted;

    public void UpdateValue(CollectionTransaction tx, Random random)
    {
        var i = random.Next(data.Count);
        keys[0] = data.Keys[0][i];
        keys[1] = data.Keys[1][i];
        keys[2] = data.Keys[2][i];
        tx.Put(keys, 1000, random.Next(1_000_000_000), random.Next(100, 2001));
    }

    public void UpdateKeys(CollectionTransaction tx, Random random)
    {
        var i = random.Next(data.Count);
        var u = random.NextDouble();
        keys[0] = data.Keys[0][i];
        keys[1] = data.Keys[1][i] = (long)(Math.Max(1, data.Count / 20) * u * u);
        keys[2] = data.Keys[2][i] = 20_000 + random.Next(3650);
        tx.Put(keys, 1000, random.Next(1_000_000_000), random.Next(100, 2001));
    }

    public void Insert(CollectionTransaction tx, Random random)
    {
        var u = random.NextDouble();
        keys[0] = DataSet.Id(data.Count + inserted++);
        keys[1] = (long)(Math.Max(1, data.Count / 20) * u * u);
        keys[2] = 20_000 + random.Next(3650);
        tx.Put(keys, 1001, random.Next(1_000_000_000), random.Next(100, 2001));
    }

    public void Delete(CollectionTransaction tx, Random random)
    {
        if (deleted < inserted)
        {
            tx.Delete(DataSet.Id(data.Count + deleted++));
        }
    }
}

internal sealed record Options(int Items, int Capacity, double Fill, string Source, string? FrozenDirectory, int Seconds, int Readers, bool Baselines)
{
    public static Options Parse(string[] args)
    {
        var options = new Options(20_000_000, 64, 0.9, "synthetic", null, 10, Math.Max(1, Environment.ProcessorCount - 2), true);
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            options = args[i] switch
            {
                "--items" => options with { Items = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                "--capacity" => options with { Capacity = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                "--fill" => options with { Fill = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                "--source" => options with { Source = Next() },
                "--frozen" => options with { FrozenDirectory = Next() },
                "--seconds" => options with { Seconds = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                "--readers" => options with { Readers = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                "--no-baselines" => options with { Baselines = false },
                _ => throw new ArgumentException($"Unknown option {args[i]}"),
            };
        }

        return options;
    }
}
