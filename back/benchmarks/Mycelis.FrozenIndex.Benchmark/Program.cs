// FrozenCache's OrderedIndex (sorted long[] + IndexEntry[], binary search; the real class) against the Mycelis B+tree
// (copy-on-write, mutable), one index each, on the same keys. The B+tree maps a key to a document number, resolved to the
// document's IndexEntry through a flat array, so both answer with the same IndexEntry objects.
//
//   dotnet run -c Release --project benchmarks/Mycelis.FrozenIndex.Benchmark -- [--items N] [--threads N]
//
// Needs a FrozenCache checkout next to this repository (or -p:FrozenCacheRoot=<dir>).

using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using Mycelis.Index;
using PersistentStore;

PowerThrottling.Disable();
var items = Option("--items", 20_000_000);
var threads = Option("--threads", Environment.ProcessorCount);

Console.WriteLine("# FrozenCache OrderedIndex vs Mycelis B+tree");
Console.WriteLine();
Console.WriteLine($"- {Environment.ProcessorCount} logical processors, .NET {Environment.Version}, GC {(GCSettings.IsServerGC ? "server" : "workstation")}");
Console.WriteLine($"- {items:N0} items; keys as in Mycelis.Index.Benchmark's synthetic set: unique random ids, {items / 20:N0} customers (skewed, ~20 documents each on average), 3650 days (uniform)");
Console.WriteLine();

// The documents: one IndexEntry each, shared by every index (as in FrozenCache), not counted in either index's memory.
var random = new Random(42);
var ids = new long[items];
var customers = new long[items];
var days = new long[items];
var entries = new IndexEntry[items];
var distinctCustomers = Math.Max(1, items / 20);
for (var i = 0; i < items; i++)
{
    ids[i] = unchecked((long)((ulong)(i + 1) * 0x9E3779B97F4A7C15UL >> 1));
    var u = random.NextDouble();
    customers[i] = (long)(distinctCustomers * u * u);
    days[i] = 20_000 + random.Next(3650);
    entries[i] = new IndexEntry { PrimaryKey = ids[i], FileIndex = i >> 20, OffsetInFile = (i & 0xFFFFF) * 1000, Length = 100 + (i % 1900) };
}

Console.WriteLine("Build: from unsorted keys (the B+tree time includes sorting by key then document). Memory: managed heap growth after a full, compacting collection, the documents' IndexEntry objects excluded. Lookups: random existing keys; each result's IndexEntry is read. ns = per lookup and thread; alloc = bytes allocated per lookup.");
Console.WriteLine();
Console.WriteLine("| key | docs/key | structure | build | memory | bytes/entry | 1 thread | alloc | " + threads + " threads |");
Console.WriteLine("|---|---:|---|---:|---:|---:|---:|---:|---:|");

foreach (var (name, keys, probeCount) in new[] { ("id (unique)", ids, 1_000_000), ("customer", customers, 1_000_000), ("day", days, 2_000) })
{
    var probes = new long[probeCount];
    var pick = new Random(7);
    for (var i = 0; i < probes.Length; i++)
    {
        probes[i] = keys[pick.Next(items)];
    }

    var perKey = (double)items / keys.Distinct().Count();

    // ---- FrozenCache OrderedIndex
    var before = Heap();
    var (workingBefore, privateBefore) = ProcessMemory();
    var clock = Stopwatch.StartNew();
    OrderedIndex? ordered = new OrderedIndex();
    for (var i = 0; i < items; i++)
    {
        ordered.Add(keys[i], entries[i]);
    }

    ordered.PostProcess();
    var build = clock.Elapsed.TotalSeconds;
    var memory = Heap() - before;
    var lists = BuildListBytes(ordered);
    var (workingAfter, privateAfter) = ProcessMemory();
    Row(name, perKey, "FrozenCache OrderedIndex", build, memory, probes, key =>
    {
        long sum = 0;
        foreach (var entry in ordered!.Get(key))
        {
            sum += entry.Length;
        }

        return sum;
    });
    Console.WriteLine($"| | | OrderedIndex without its build lists | | {(memory - lists) / (1024.0 * 1024):N0} MB | {(double)(memory - lists) / items:0.0} | | | |");
    Console.WriteLine($"| | | OrderedIndex, process growth: working set / private bytes | | {(workingAfter - workingBefore) / (1024.0 * 1024):N0} / {(privateAfter - privateBefore) / (1024.0 * 1024):N0} MB | | | | |");

    // The same sorted arrays read in place, no list per lookup: what OrderedIndex costs without its API's allocation.
    var sortedKeys = (long[])Field(ordered, "_keys");
    var sortedValues = (IndexEntry[])Field(ordered, "_values");
    Row(name, perKey, "OrderedIndex arrays, read in place", 0, 0, probes, key =>
    {
        var i = Array.BinarySearch(sortedKeys, key);
        if (i < 0)
        {
            return 0;
        }

        while (i > 0 && sortedKeys[i - 1] == key)
        {
            i--;
        }

        long sum = 0;
        for (; i < sortedKeys.Length && sortedKeys[i] == key; i++)
        {
            sum += sortedValues[i].Length;
        }

        return sum;
    });
    GC.KeepAlive(ordered);
    ordered = null;

    // ---- Mycelis B+tree (+ document number → IndexEntry array, which FrozenCache keeps anyway)
    before = Heap();
    clock.Restart();
    BTree? tree = BuildTree(keys);
    build = clock.Elapsed.TotalSeconds;
    memory = Heap() - before;
    var unique = perKey == 1;
    Row(name, perKey, "Mycelis B+tree", build, memory, probes, unique
        ? key => tree!.TryGetFirst(key, out var doc) ? entries[doc].Length : 0
        : key =>
        {
            var found = Scratch.Docs;
            found.Clear();
            tree!.Find(key, found);
            long sum = 0;
            foreach (var doc in found)
            {
                sum += entries[doc].Length;
            }

            return sum;
        });
    GC.KeepAlive(tree);
    tree = null;
    Heap();
}

Console.WriteLine();
Console.WriteLine("Memory note: OrderedIndex's constructor allocates its build lists with a capacity of 100,000,000 (about 1.6 GB) and PostProcess clears them without trimming, so that capacity stays allocated for the life of the index; the memory column includes it.");

void Row(string key, double perKey, string structure, double build, long memory, long[] probes, Func<long, long> lookup)
{
    // Warm up (tiering), then one thread with its allocation, then every thread over the probes from its own offset.
    for (var i = 0; i < Math.Min(probes.Length, 200_000); i++)
    {
        lookup(probes[i]);
    }

    var allocated = GC.GetAllocatedBytesForCurrentThread();
    var clock = Stopwatch.StartNew();
    long check = 0;
    var rounds = 0;
    do
    {
        foreach (var probe in probes)
        {
            check += lookup(probe);
        }

        rounds++;
    }
    while (clock.Elapsed.TotalSeconds < 2);

    var lookups = (long)rounds * probes.Length;
    var oneThread = clock.Elapsed.TotalNanoseconds / lookups;
    var perLookup = (double)(GC.GetAllocatedBytesForCurrentThread() - allocated) / lookups;

    long total = 0;
    clock.Restart();
    Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
    {
        long mine = 0;
        var sum = 0L;
        var watch = Stopwatch.StartNew();
        var at = (int)((long)t * probes.Length / threads);
        while (watch.Elapsed.TotalSeconds < 2)
        {
            for (var i = 0; i < 1024; i++)
            {
                sum += lookup(probes[at]);
                at = at + 1 == probes.Length ? 0 : at + 1;
            }

            mine += 1024;
        }

        Interlocked.Add(ref total, mine);
        GC.KeepAlive(sum);
    });
    var allThreads = clock.Elapsed.TotalNanoseconds * threads / total;
    GC.KeepAlive(check);

    Console.WriteLine(
        $"| {key} | {perKey:0.#} | {structure} | {(memory == 0 ? "" : $"{build:0.0} s")} | {(memory == 0 ? "(same arrays)" : $"{memory / (1024.0 * 1024):N0} MB")} | {(memory == 0 ? "" : $"{(double)memory / items:0.0}")} | " +
        $"{Ns(oneThread)} ({1e9 / oneThread:N0}/s) | {Bytes(perLookup)} | {Ns(allThreads)} ({total / clock.Elapsed.TotalSeconds:N0}/s) |");
}

static object Field(OrderedIndex index, string name) =>
    typeof(OrderedIndex).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(index)!;

// The capacity OrderedIndex's cleared build lists keep (List<long> and List<IndexEntry>: 8 bytes per slot each).
static long BuildListBytes(OrderedIndex index)
{
    long bytes = 0;
    foreach (var name in new[] { "_temporaryKeysList", "_temporaryValuesList" })
    {
        var list = typeof(OrderedIndex).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(index);
        bytes += 8L * ((int?)list?.GetType().GetProperty("Capacity")?.GetValue(list) ?? 0);
    }

    return bytes;
}

static (long WorkingSet, long PrivateBytes) ProcessMemory()
{
    using var process = Process.GetCurrentProcess();
    return (process.WorkingSet64, process.PrivateMemorySize64);
}

static string Ns(double ns) => ns >= 10_000 ? $"{ns / 1000:N1} µs" : $"{ns:0} ns";

static string Bytes(double bytes) => bytes >= 10_000 ? $"{bytes / 1024:N0} KB" : $"{bytes:0} B";

static long Heap()
{
    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    return GC.GetTotalMemory(false);
}

// In its own method, so the sorted copies are garbage once it returns (nulling locals is a dead store the JIT drops).
static BTree BuildTree(long[] keys)
{
    var sorted = (long[])keys.Clone();
    var docs = new int[keys.Length];
    for (var i = 0; i < docs.Length; i++)
    {
        docs[i] = i;
    }

    Array.Sort(sorted, docs);
    SortDocsWithinKeys(sorted, docs);
    return BTree.Build(sorted, docs);
}

// Array.Sort is not stable: order the documents of each key, as the B+tree needs (key, then document).
static void SortDocsWithinKeys(long[] keys, int[] docs)
{
    for (var start = 0; start < keys.Length;)
    {
        var end = start + 1;
        while (end < keys.Length && keys[end] == keys[start])
        {
            end++;
        }

        if (end - start > 1)
        {
            Array.Sort(docs, start, end - start);
        }

        start = end;
    }
}

int Option(string name, int fallback)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? int.Parse(args[at + 1], System.Globalization.CultureInfo.InvariantCulture) : fallback;
}

/// <summary>A reusable result list per thread for the B+tree's duplicate lookups (no allocation per lookup).</summary>
internal static class Scratch
{
    [ThreadStatic]
    private static List<int>? docs;

    public static List<int> Docs => docs ??= new List<int>(8192);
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
