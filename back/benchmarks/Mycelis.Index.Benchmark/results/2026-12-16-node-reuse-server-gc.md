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
| B+tree (copy-on-write) | 1 | 1.60 M (625 ns) | 198.7 K (5032 ns) | 122.22 M |
| B+tree (copy-on-write) | 24 | 20.99 M (1143 ns) | 1.49 M (16124 ns) | 131.94 M |

## Read components (1 thread, random)

| primary index descent | 325 ns |
|---|---:|
| document table location | 78 ns |
| flat location array (memory latency) | 20 ns |
| read lease (take and release) | 11 ns |
| read lease, 24 threads | 24 ns per thread |

## Writes (one writer, no readers)

Each run lasts up to 3 s or 2M items. Copied = B+tree nodes + document chunks/pages copied per item; reused = share of those taken from the pool of retired nodes; allocated = managed bytes allocated per item.

| operation | tx size | items/s | tx/s | copied/item | reused | allocated/item | GC gen0/1/2 | GC pauses (max) |
|---|---:|---:|---:|---:|---:|---:|---|---:|
| update value (same keys) | 1 | 603.6 K | 603.6 K | 5.0 | 100.0% | 985 B | 17/0/0 | 19 (4.9 ms) |
| update value (same keys) | 100 | 856.7 K | 8.6 K | 2.8 | 100.0% | 10 B | 0/0/0 | 2 (0.2 ms) |
| update keys 1 and 2 | 1 | 188.5 K | 188.5 K | 22.0 | 100.0% | 984 B | 0/0/0 | 2 (0.0 ms) |
| update keys 1 and 2 | 10 | 237.4 K | 23.7 K | 15.6 | 100.0% | 102 B | 0/0/0 | 2 (0.0 ms) |
| update keys 1 and 2 | 100 | 230.7 K | 2.3 K | 12.6 | 99.9% | 24 B | 0/0/0 | 2 (0.1 ms) |
| update keys 1 and 2 | 1000 | 214.1 K | 214 | 9.8 | 99.6% | 34 B | 0/0/0 | 2 (0.0 ms) |
| insert | 100 | 429.2 K | 4.3 K | 8.4 | 98.6% | 133 B | 0/0/0 | 2 (0.0 ms) |
| delete | 100 | 420.8 K | 4.2 K | 8.5 | 100.0% | 11 B | 0/0/0 | 2 (0.0 ms) |

After the writes: 20,025,100 documents, managed heap 2,911 MB (input columns included); heap 2,912 MB, fragmented 0 MB, promoted 2,911 MB: gen0 0 MB (0 MB free), gen1 0 MB (0 MB free), gen2 1,980 MB (0 MB free), LOH 932 MB (0 MB free), POH 0 MB (0 MB free); first view still alive: False.

| index | entries | height | leaves | leaf fill | estimated bytes |
|---|---:|---:|---:|---:|---:|
| key0 | 20,025,100 | 5 | 364,538 | 86% | 290 MB |
| key1 | 20,025,100 | 5 | 420,289 | 74% | 341 MB |
| key2 | 20,025,100 | 5 | 369,548 | 85% | 299 MB |
| document table | 21,287,600 | | | | 1,015 MB |


## Readers while a writer commits (22 reader threads, 10 s per run)

Readers: 80 % primary lookups, 20 % customer lookups, each under its own read lease. Writer: transactions of 10 key updates. Latency sampled on every 16th read. Reused: share of the writer's new nodes taken from the pool; allocated: by the writer thread, per item.

| writer | reads/s | p50 | p99 | p99.9 | max | writer items/s | reused | allocated/item | GC pauses | GC pause total | GC pause max |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| none | 4.85 M | 1.9 µs | 38.4 µs | 337.1 µs | 4145.4 µs | - | - | - | 0 | 0 ms | 0.0 ms |
| 20,000 items/s | 4.64 M | 1.9 µs | 40.0 µs | 356.0 µs | 15542.4 µs | 20.0 K | 99.8% | 135 B | 0 | 0 ms | 0.0 ms |
| as fast as possible | 4.40 M | 2.0 µs | 42.1 µs | 378.4 µs | 5234.6 µs | 65.7 K | 99.8% | 123 B | 0 | 0 ms | 0.0 ms |

Total time 01:19.
