# FrozenCache OrderedIndex vs Mycelis B+tree (2026-12-23)

Run: `dotnet run -c Release --project benchmarks/Mycelis.FrozenIndex.Benchmark` (FrozenCache at f733826, Mycelis at 8c333b7), i9-12900KF, 64 GB, Windows 11, power throttling off.

- 20,000,000 items; keys as in Mycelis.Index.Benchmark's synthetic set: unique random ids, 1,000,000 customers (skewed, ~20 documents each on average), 3650 days (uniform)

Build: from unsorted keys (the B+tree time includes sorting by key then document). Memory: managed heap growth after a full, compacting collection, the documents' IndexEntry objects excluded. Lookups: random existing keys; each result's IndexEntry is read. ns = per lookup and thread; alloc = bytes allocated per lookup.

| key | docs/key | structure | build | memory | bytes/entry | 1 thread | alloc | 24 threads |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| id (unique) | 1 | FrozenCache OrderedIndex | 2.0 s | 1,831 MB | 96.0 | 525 ns (1,904,909/s) | 88 B | 1363 ns (17,607,021/s) |
| | | OrderedIndex without its build lists | | 305 MB | 16.0 | | | |
| | | OrderedIndex, process growth: working set / private bytes | | 838 / 1,462 MB | | | | |
| id (unique) | 1 | OrderedIndex arrays, read in place |  | (same arrays) |  | 387 ns (2,583,038/s) | 0 B | 1161 ns (20,667,627/s) |
| id (unique) | 1 | Mycelis B+tree | 1.6 s | 281 MB | 14.7 | 533 ns (1,877,666/s) | 0 B | 930 ns (25,803,910/s) |
| customer | 20 | FrozenCache OrderedIndex | 1.9 s | 1,831 MB | 96.0 | 2709 ns (369,087/s) | 2280 B | 14.6 µs (1,646,261/s) |
| | | OrderedIndex without its build lists | | 305 MB | 16.0 | | | |
| | | OrderedIndex, process growth: working set / private bytes | | 1,144 / 1,461 MB | | | | |
| customer | 20 | OrderedIndex arrays, read in place |  | (same arrays) |  | 1214 ns (823,811/s) | 0 B | 6540 ns (3,669,871/s) |
| customer | 20 | Mycelis B+tree | 1.7 s | 281 MB | 14.7 | 1944 ns (514,407/s) | 0 B | 11.0 µs (2,181,566/s) |
| day | 5479.5 | FrozenCache OrderedIndex | 1.8 s | 1,831 MB | 96.0 | 128.0 µs (7,811/s) | 128 KB | 957.7 µs (25,060/s) |
| | | OrderedIndex without its build lists | | 305 MB | 16.0 | | | |
| | | OrderedIndex, process growth: working set / private bytes | | 756 / 979 MB | | | | |
| day | 5479.5 | OrderedIndex arrays, read in place |  | (same arrays) |  | 49.0 µs (20,394/s) | 0 B | 384.8 µs (62,367/s) |
| day | 5479.5 | Mycelis B+tree | 1.7 s | 281 MB | 14.7 | 90.0 µs (11,115/s) | 0 B | 700.6 µs (34,257/s) |

Memory note: OrderedIndex's constructor allocates its build lists with a capacity of 100,000,000 (about 1.6 GB) and PostProcess clears them without trimming, so that capacity stays allocated for the life of the index; the memory column includes it.

## Reading

- **Memory: OrderedIndex keeps ~1.5 GB per index.** Its constructor allocates its build lists with a capacity of 100,000,000 (`new List<long>(100_000_000)` and `new List<IndexEntry>(100_000_000)`), and `PostProcess` clears them without trimming. The managed heap holds 1,831 MB per index where the sorted arrays need 305 MB (16 bytes per entry), and the process grew by 0.8-1.1 GB of working set and 1.0-1.5 GB of private bytes per index. FrozenCache creates one OrderedIndex per secondary key (and for an ordered primary key), on every collection, however small. Setting the lists to null (or creating them in `Add` and dropping them in `PostProcess`) removes it.
- **Lookups: OrderedIndex's cost is mostly its API.** `Get` returns a new `List<IndexEntry>` per call, grown by doubling: 88 B for a unique key, 2.3 KB for 20 documents, 128 KB for 5,480. Read in place, the same arrays are 1.4x (unique) to 2.6x (5,480 documents) faster on one thread, and the GC has nothing to collect.
- **Sorted arrays vs B+tree.** Read in place, the frozen arrays win on one thread: unique key 387 ns against 533 ns, duplicates 1.6-1.8x faster (they hold the IndexEntry references contiguously; the B+tree gives document numbers, each resolved through a 20M-entry array: one more random memory access per document). With 24 threads the B+tree is faster on unique keys (930 ns against 1,161 ns per lookup): its upper levels stay in cache, while a binary search over 160 MB misses at almost every step. Memory: B+tree 14.7 bytes per entry, sorted arrays 16.
- **Build:** about the same (1.6-1.7 s against 1.5-2.1 s from unsorted keys); the B+tree's includes the sort.
- What the B+tree adds and the arrays can not do: changes in place (copy-on-write, readers never wait), and range walks (`[a..b]`, `>=`, ordered and limited), which OrderedIndex's `Get(key)` does not offer.
