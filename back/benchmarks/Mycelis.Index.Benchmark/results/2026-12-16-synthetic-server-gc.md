# Mycelis.Index benchmark

- 24 logical processors, .NET 10.0.13, GC server Interactive
- items 20,000,000, node capacity 64, feed fill 0.9
- data: synthetic, seed 42: key0 unique random ids, key1 1,000,000 customers (skewed), key2 3650 days (uniform); 20,000,000 items loaded in 0.3 s

## Feed (bulk build)

| structure | build | managed memory | bytes/item |
|---|---:|---:|---:|
| B+tree collection | 2.7 s | 1,797 MB | 94.2 |

| index | entries | height | leaves | leaf fill | estimated bytes |
|---|---:|---:|---:|---:|---:|
| key0 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| key1 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| key2 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| document table | 20,000,000 | | | | 954 MB |


Memory: managed heap growth after a full collection; the input columns are not counted. The B+tree figure includes the document table (keys and location of every document), which the read-only layouts do not need to update in place.

## Lookups (read only)

Primary: 1 document. Customer (key1): 20 documents on average (skewed). Day (key2): about 5,479 documents. Each lookup also reads every document's location.

| structure | threads | primary | customer | day (docs/s) |
|---|---:|---:|---:|---:|
| B+tree (copy-on-write) | 1 | 1.58 M (633 ns) | 184.1 K (5431 ns) | 114.11 M |
| B+tree (copy-on-write) | 24 | 23.83 M (1007 ns) | 1.45 M (16519 ns) | 136.31 M |

## Read components (1 thread, random)

| primary index descent | 339 ns |
|---|---:|
| document table location | 83 ns |
| flat location array (memory latency) | 20 ns |

## Writes (one writer, no readers)

Each run lasts up to 3 s or 2M items. Copied = B+tree nodes + document chunks/pages copied per item; allocated = managed bytes allocated per item.

| operation | tx size | items/s | tx/s | copied/item | allocated/item | GC gen0/1/2 | GC pauses (max) |
|---|---:|---:|---:|---:|---:|---|---:|
| update value (same keys) | 1 | 399.9 K | 399.9 K | 5.0 | 4.5 KB | 8/3/1 | 11 (86.6 ms) |
| update value (same keys) | 100 | 611.8 K | 6.1 K | 2.8 | 2.5 KB | 5/0/0 | 7 (51.4 ms) |
| update keys 1 and 2 | 1 | 126.8 K | 126.8 K | 22.0 | 24.6 KB | 12/0/0 | 14 (30.1 ms) |
| update keys 1 and 2 | 10 | 151.6 K | 15.2 K | 15.6 | 16.8 KB | 9/0/0 | 11 (35.5 ms) |
| update keys 1 and 2 | 100 | 166.2 K | 1.7 K | 12.6 | 13.3 KB | 8/0/0 | 10 (40.9 ms) |
| update keys 1 and 2 | 1000 | 178.2 K | 178 | 9.7 | 10.1 KB | 7/0/0 | 9 (49.9 ms) |
| insert | 100 | 324.8 K | 3.2 K | 8.3 | 9.2 KB | 11/0/0 | 13 (27.9 ms) |
| delete | 100 | 321.2 K | 3.2 K | 8.5 | 9.5 KB | 11/0/0 | 13 (30.2 ms) |

After the writes: 20,011,000 documents, managed heap 2,824 MB (input columns included); heap 2,824 MB, fragmented 0 MB, promoted 2,824 MB: gen0 0 MB (0 MB free), gen1 0 MB (0 MB free), gen2 1,893 MB (0 MB free), LOH 931 MB (0 MB free), POH 0 MB (0 MB free); first view still alive: False.

| index | entries | height | leaves | leaf fill | estimated bytes |
|---|---:|---:|---:|---:|---:|
| key0 | 20,011,000 | 5 | 354,163 | 88% | 282 MB |
| key1 | 20,011,000 | 5 | 391,113 | 80% | 314 MB |
| key2 | 20,011,000 | 5 | 361,278 | 87% | 292 MB |
| document table | 20,974,500 | | | | 1,000 MB |


## Readers while a writer commits (22 reader threads, 10 s per run)

Readers: 80 % primary lookups, 20 % customer lookups, each on the current view. Writer: transactions of 10 key updates. Latency sampled on every 16th read.

| writer | reads/s | p50 | p99 | p99.9 | max | writer items/s | GC pauses | GC pause total | GC pause max |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| none | 4.79 M | 1.9 µs | 39.0 µs | 346.2 µs | 16092.2 µs | - | 0 | 0 ms | 0.0 ms |
| 20,000 items/s | 4.49 M | 1.9 µs | 41.2 µs | 376.6 µs | 48416.2 µs | 20.0 K | 4 | 142 ms | 48.2 ms |
| as fast as possible | 4.04 M | 2.0 µs | 45.5 µs | 430.5 µs | 44447.2 µs | 69.8 K | 11 | 377 ms | 43.8 ms |

Total time 01:21.
