# Mycelis.Index benchmark

- 24 logical processors, .NET 10.0.13, GC workstation Interactive
- items 20,000,000, node capacity 64, feed fill 0.9
- data: synthetic, seed 42: key0 unique random ids, key1 1,000,000 customers (skewed), key2 3650 days (uniform); 20,000,000 items loaded in 0.3 s

## Feed (bulk build)

| structure | build | managed memory | bytes/item |
|---|---:|---:|---:|
| B+tree collection | 2.9 s | 1,797 MB | 94.2 |

| index | entries | height | leaves | leaf fill | estimated bytes |
|---|---:|---:|---:|---:|---:|
| key0 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| key1 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| key2 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| document table | 20,000,000 | | | | 954 MB |

| sorted arrays (frozen) | 1.5 s | 1,144 MB | 60.0 |
| FrozenCache layout | 6.1 s | 1,907 MB | 100.0 |

Memory: managed heap growth after a full collection; the input columns are not counted. The B+tree figure includes the document table (keys and location of every document), which the read-only layouts do not need to update in place.

## Lookups (read only)

Primary: 1 document. Customer (key1): 20 documents on average (skewed). Day (key2): about 5,479 documents. Each lookup also reads every document's location.

| structure | threads | primary | customer | day (docs/s) |
|---|---:|---:|---:|---:|
| B+tree (copy-on-write) | 1 | 1.49 M (670 ns) | 189.9 K (5266 ns) | 120.41 M |
| B+tree (copy-on-write) | 24 | 23.41 M (1025 ns) | 1.50 M (15981 ns) | 137.79 M |
| sorted arrays (frozen) | 1 | 2.83 M (354 ns) | 762.9 K (1311 ns) | 679.29 M |
| sorted arrays (frozen) | 24 | 23.10 M (1039 ns) | 3.71 M (6469 ns) | 425.14 M |
| FrozenCache layout | 1 | 5.47 M (183 ns) | 687.7 K (1454 ns) | 687.21 M |
| FrozenCache layout | 24 | 84.31 M (285 ns) | 3.77 M (6368 ns) | 406.72 M |

## Read components (1 thread, random)

| primary index descent | 333 ns |
|---|---:|
| document table location | 79 ns |
| flat location array (memory latency) | 27 ns |
| read lease (take and release) | 12 ns |
| read lease, 24 threads | 22 ns per thread |

## Writes (one writer, no readers)

Each run lasts up to 3 s or 2M items. Copied = B+tree nodes + document chunks/pages copied per item; reused = share of those taken from the pool of retired nodes; allocated = managed bytes allocated per item.

| operation | tx size | items/s | tx/s | copied/item | reused | allocated/item | GC gen0/1/2 | GC pauses (max) |
|---|---:|---:|---:|---:|---:|---:|---|---:|
| update value (same keys) | 1 | 542.4 K | 542.4 K | 5.0 | 100.0% | 984 B | 102/0/0 | 104 (38.6 ms) |
| update value (same keys) | 100 | 841.6 K | 8.4 K | 2.8 | 100.0% | 10 B | 1/0/0 | 3 (46.9 ms) |
| update keys 1 and 2 | 1 | 185.7 K | 185.7 K | 22.0 | 100.0% | 985 B | 34/0/0 | 36 (29.2 ms) |
| update keys 1 and 2 | 10 | 232.4 K | 23.2 K | 15.6 | 100.0% | 102 B | 4/0/0 | 6 (25.1 ms) |
| update keys 1 and 2 | 100 | 228.3 K | 2.3 K | 12.6 | 99.9% | 23 B | 1/0/0 | 3 (29.8 ms) |
| update keys 1 and 2 | 1000 | 211.8 K | 212 | 9.8 | 99.6% | 34 B | 1/0/0 | 3 (29.2 ms) |
| insert | 100 | 398.8 K | 4.0 K | 8.4 | 98.6% | 129 B | 9/8/0 | 11 (36.6 ms) |
| delete | 100 | 426.6 K | 4.3 K | 8.5 | 100.0% | 11 B | 0/0/0 | 2 (0.0 ms) |

After the writes: 20,000,000 documents, managed heap 2,896 MB (input columns included); heap 2,896 MB, fragmented 0 MB, promoted 2,896 MB: gen0 0 MB (0 MB free), gen1 0 MB (0 MB free), gen2 1,965 MB (0 MB free), LOH 932 MB (0 MB free), POH 0 MB (0 MB free); first view still alive: False.

| index | entries | height | leaves | leaf fill | estimated bytes |
|---|---:|---:|---:|---:|---:|
| key0 | 20,000,000 | 5 | 360,447 | 87% | 287 MB |
| key1 | 20,000,000 | 5 | 414,251 | 75% | 335 MB |
| key2 | 20,000,000 | 5 | 368,525 | 85% | 298 MB |
| document table | 21,196,500 | | | | 1,011 MB |


## Readers while a writer commits (22 reader threads, 10 s per run)

Readers: 80 % primary lookups, 20 % customer lookups, each under its own read lease. Writer: transactions of 10 key updates. Latency sampled on every 16th read. Reused: share of the writer's new nodes taken from the pool; allocated: by the writer thread, per item.

| writer | reads/s | p50 | p99 | p99.9 | max | writer items/s | reused | allocated/item | GC pauses | GC pause total | GC pause max |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| none | 4.88 M | 1.9 µs | 37.9 µs | 331.5 µs | 4236.5 µs | - | - | - | 0 | 0 ms | 0.0 ms |
| 20,000 items/s | 4.70 M | 1.9 µs | 39.5 µs | 348.7 µs | 35748.8 µs | 20.0 K | 99.9% | 116 B | 1 | 33 ms | 33.4 ms |
| as fast as possible | 4.41 M | 2.0 µs | 41.8 µs | 375.3 µs | 34236.3 µs | 65.9 K | 99.9% | 105 B | 4 | 75 ms | 34.2 ms |

Total time 01:44.
