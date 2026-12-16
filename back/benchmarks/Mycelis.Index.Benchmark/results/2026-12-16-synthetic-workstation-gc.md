# Mycelis.Index benchmark

- 24 logical processors, .NET 10.0.13, GC workstation Interactive
- items 20,000,000, node capacity 64, feed fill 0.9
- data: synthetic, seed 42: key0 unique random ids, key1 1,000,000 customers (skewed), key2 3650 days (uniform); 20,000,000 items loaded in 0.3 s

## Feed (bulk build)

| structure | build | managed memory | bytes/item |
|---|---:|---:|---:|
| B+tree collection | 3.0 s | 1,797 MB | 94.2 |

| index | entries | height | leaves | leaf fill | estimated bytes |
|---|---:|---:|---:|---:|---:|
| key0 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| key1 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| key2 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| document table | 20,000,000 | | | | 954 MB |

| sorted arrays (frozen) | 1.5 s | 1,144 MB | 60.0 |
| FrozenCache layout | 6.4 s | 1,907 MB | 100.0 |

Memory: managed heap growth after a full collection; the input columns are not counted. The B+tree figure includes the document table (keys and location of every document), which the read-only layouts do not need to update in place.

## Lookups (read only)

Primary: 1 document. Customer (key1): 20 documents on average (skewed). Day (key2): about 5,479 documents. Each lookup also reads every document's location.

| structure | threads | primary | customer | day (docs/s) |
|---|---:|---:|---:|---:|
| B+tree (copy-on-write) | 1 | 1.53 M (654 ns) | 184.8 K (5412 ns) | 115.27 M |
| B+tree (copy-on-write) | 24 | 22.95 M (1046 ns) | 1.41 M (16964 ns) | 135.60 M |
| sorted arrays (frozen) | 1 | 2.78 M (360 ns) | 773.1 K (1293 ns) | 671.95 M |
| sorted arrays (frozen) | 24 | 22.87 M (1049 ns) | 3.68 M (6525 ns) | 408.33 M |
| FrozenCache layout | 1 | 5.81 M (172 ns) | 681.0 K (1469 ns) | 646.77 M |
| FrozenCache layout | 24 | 73.02 M (329 ns) | 3.71 M (6472 ns) | 403.76 M |

## Read components (1 thread, random)

| primary index descent | 368 ns |
|---|---:|
| document table location | 85 ns |
| flat location array (memory latency) | 28 ns |

## Writes (one writer, no readers)

Each run lasts up to 3 s or 2M items. Copied = B+tree nodes + document chunks/pages copied per item; allocated = managed bytes allocated per item.

| operation | tx size | items/s | tx/s | copied/item | allocated/item | GC gen0/1/2 | GC pauses (max) |
|---|---:|---:|---:|---:|---:|---|---:|
| update value (same keys) | 1 | 293.7 K | 293.7 K | 5.0 | 4.5 KB | 260/259/0 | 262 (13.3 ms) |
| update value (same keys) | 100 | 391.2 K | 3.9 K | 2.8 | 2.5 KB | 192/191/1 | 194 (10.4 ms) |
| update keys 1 and 2 | 1 | 65.6 K | 65.6 K | 22.0 | 24.7 KB | 317/316/1 | 319 (7.5 ms) |
| update keys 1 and 2 | 10 | 76.6 K | 7.7 K | 15.6 | 16.8 KB | 253/252/1 | 255 (9.0 ms) |
| update keys 1 and 2 | 100 | 85.2 K | 852 | 12.6 | 13.3 KB | 223/222/2 | 225 (9.7 ms) |
| update keys 1 and 2 | 1000 | 93.8 K | 94 | 9.7 | 10.1 KB | 193/192/2 | 195 (13.0 ms) |
| insert | 100 | 158.0 K | 1.6 K | 8.1 | 9.1 KB | 282/281/2 | 284 (12.0 ms) |
| delete | 100 | 168.7 K | 1.7 K | 8.1 | 9.0 KB | 281/280/1 | 283 (8.9 ms) |

After the writes: 20,000,000 documents, managed heap 2,760 MB (input columns included); heap 2,760 MB, fragmented 0 MB, promoted 2,760 MB: gen0 0 MB (0 MB free), gen1 0 MB (0 MB free), gen2 1,829 MB (0 MB free), LOH 931 MB (0 MB free), POH 0 MB (0 MB free); first view still alive: False.

| index | entries | height | leaves | leaf fill | estimated bytes |
|---|---:|---:|---:|---:|---:|
| key0 | 20,000,000 | 5 | 350,922 | 89% | 280 MB |
| key1 | 20,000,000 | 5 | 357,816 | 87% | 285 MB |
| key2 | 20,000,000 | 5 | 355,618 | 88% | 283 MB |
| document table | 20,474,100 | | | | 977 MB |


## Readers while a writer commits (22 reader threads, 10 s per run)

Readers: 80 % primary lookups, 20 % customer lookups, each on the current view. Writer: transactions of 10 key updates. Latency sampled on every 16th read.

| writer | reads/s | p50 | p99 | p99.9 | max | writer items/s | GC pauses | GC pause total | GC pause max |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| none | 4.78 M | 1.9 µs | 38.7 µs | 347.7 µs | 4440.0 µs | - | 0 | 0 ms | 0.0 ms |
| 20,000 items/s | 3.89 M | 2.0 µs | 47.6 µs | 2930.9 µs | 23532.2 µs | 19.4 K | 215 | 1216 ms | 14.8 ms |
| as fast as possible | 3.37 M | 2.0 µs | 56.9 µs | 7268.3 µs | 33987.8 µs | 46.8 K | 343 | 2041 ms | 19.2 ms |

Total time 01:49.
