using Mycelis.Index;

namespace Mycelis.Index.Benchmark;

/// <summary>Items with three keys (column arrays) and a location each.</summary>
internal sealed class DataSet
{
    public required long[][] Keys { get; init; }

    public required DocLocation[] Locations { get; init; }

    public required string Description { get; init; }

    public int Count => Locations.Length;

    /// <summary>
    /// Key 0: unique 64-bit ids in random order (splitmix64 of the item number, a bijection). Key 1: a "customer",
    /// count / 20 distinct values, skewed (u² distribution: low numbers are frequent). Key 2: a "day", 3650 distinct
    /// values, uniform (thousands of items each). Values 100 to 2000 bytes, laid out in 1 GB segments.
    /// </summary>
    public static DataSet Synthetic(int count, int seed = 42)
    {
        var random = new Random(seed);
        var ids = new long[count];
        var customers = new long[count];
        var days = new long[count];
        var locations = new DocLocation[count];
        var distinctCustomers = Math.Max(1, count / 20);
        int segment = 0, offset = 0;
        for (var i = 0; i < count; i++)
        {
            ids[i] = Id(i);
            var u = random.NextDouble();
            customers[i] = (long)(distinctCustomers * u * u);
            days[i] = 20_000 + random.Next(3650);
            var length = random.Next(100, 2001);
            if (offset + length > 1_000_000_000)
            {
                segment++;
                offset = 0;
            }

            locations[i] = new DocLocation(segment, offset, length, 0);
            offset += length;
        }

        return new DataSet
        {
            Keys = [ids, customers, days],
            Locations = locations,
            Description = $"synthetic, seed {seed}: key0 unique random ids, key1 {distinctCustomers:N0} customers (skewed), key2 3650 days (uniform)",
        };
    }

    /// <summary>The unique id of item <paramref name="i"/> (also for items inserted later, numbered past the data set).</summary>
    public static long Id(long i)
    {
        // splitmix64 finalizer: a bijection on 64 bits, so ids are unique and look random.
        var z = unchecked((ulong)i + 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return (long)(z ^ (z >> 31));
    }

    /// <summary>
    /// The headers of a FrozenCache collection version directory (segment files *.bin, 1M headers each:
    /// offset int32, length int32, then one int64 per key). FrozenCache's "big" collection has two keys; a third one
    /// is derived (key0 % 3650) so the shape matches the synthetic data.
    /// </summary>
    public static DataSet FromFrozenCache(string directory, int count, int maxDocumentsPerFile = 1_000_000)
    {
        var files = Directory.EnumerateFiles(directory, "*.bin").Order(StringComparer.Ordinal).ToArray();
        var columns = new List<long>[3] { [], [], [] };
        var locations = new List<DocLocation>(count);
        int? keysInFile = null;

        for (var f = 0; f < files.Length && locations.Count < count; f++)
        {
            using var stream = File.OpenRead(files[f]);
            using var reader = new BinaryReader(stream);
            for (var i = 0; i < maxDocumentsPerFile && locations.Count < count; i++)
            {
                var offset = reader.ReadInt32();
                var length = reader.ReadInt32();
                if (length == 0)
                {
                    break; // end marker
                }

                keysInFile ??= Math.Max(1, (offset / maxDocumentsPerFile - 8) / 8);
                var key0 = reader.ReadInt64();
                var key1 = keysInFile > 1 ? reader.ReadInt64() : key0;
                for (var k = 2; k < keysInFile; k++)
                {
                    reader.ReadInt64();
                }

                columns[0].Add(key0);
                columns[1].Add(key1);
                columns[2].Add(key0 % 3650);
                locations.Add(new DocLocation(f, offset, length, 0));
            }
        }

        return new DataSet
        {
            Keys = [.. columns.Select(c => c.ToArray())],
            Locations = [.. locations],
            Description = $"FrozenCache headers from {directory} ({keysInFile} keys in the files; key2 = key0 % 3650)",
        };
    }
}
