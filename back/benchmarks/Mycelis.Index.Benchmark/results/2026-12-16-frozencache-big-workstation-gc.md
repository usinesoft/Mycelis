# Mycelis.Index benchmark

- 24 logical processors, .NET 10.0.13, GC workstation Interactive
- items 20,000,000, node capacity 64, feed fill 0.9
- data: FrozenCache headers from C:\git\FrozenCache\FrozenCache\FrozenCache\data\big\v1 (2 keys in the files; key2 = key0 % 3650); 20,000,000 items loaded in 1.5 s

## Feed (bulk build)

| structure | build | managed memory | bytes/item |
|---|---:|---:|---:|
| B+tree collection | 2.6 s | 1,797 MB | 94.2 |

| index | entries | height | leaves | leaf fill | estimated bytes |
|---|---:|---:|---:|---:|---:|
| key0 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| key1 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| key2 | 20,000,000 | 5 | 350,878 | 89% | 280 MB |
| document table | 20,000,000 | | | | 954 MB |

| sorted arrays (frozen) | 0.6 s | 1,144 MB | 60.0 |
| FrozenCache layout | 2.8 s | 1,907 MB | 100.0 |

Memory: managed heap growth after a full collection; the input columns are not counted. The B+tree figure includes the document table (keys and location of every document), which the read-only layouts do not need to update in place.

## Lookups (read only)

Primary: 1 document. Customer (key1): 20 documents on average (skewed). Day (key2): about 5,479 documents. Each lookup also reads every document's location.

| structure | threads | primary | customer | day (docs/s) |
|---|---:|---:|---:|---:|
| B+tree (copy-on-write) | 1 | 1.45 M (689 ns) | 1.41 M (708 ns) | 109.20 M |
| B+tree (copy-on-write) | 24 | 24.16 M (993 ns) | 22.35 M (1074 ns) | 137.58 M |
| sorted arrays (frozen) | 1 | 2.50 M (400 ns) | 2.67 M (375 ns) | 657.66 M |
| sorted arrays (frozen) | 24 | 21.78 M (1102 ns) | 21.06 M (1139 ns) | 408.01 M |
| FrozenCache layout | 1 | 8.93 M (112 ns) | 1.65 M (605 ns) | 670.44 M |
| FrozenCache layout | 24 | 100.64 M (238 ns) | 21.06 M (1139 ns) | 366.87 M |

## Read components (1 thread, random)

| primary index descent | 334 ns |
|---|---:|
| document table location | 77 ns |
| flat location array (memory latency) | 19 ns |

## Writes (one writer, no readers)

Each run lasts up to 3 s or 2M items. Copied = B+tree nodes + document chunks/pages copied per item; allocated = managed bytes allocated per item.

| operation | tx size | items/s | tx/s | copied/item | allocated/item | GC gen0/1/2 | GC pauses (max) |
|---|---:|---:|---:|---:|---:|---|---:|
| update value (same keys) | 1 | 303.4 K | 303.4 K | 5.0 | 4.5 KB | 269/268/0 | 271 (13.4 ms) |
| update value (same keys) | 100 | 423.9 K | 4.2 K | 2.8 | 2.5 KB | 208/207/1 | 210 (14.5 ms) |
| update keys 1 and 2 | 1 | 81.6 K | 81.6 K | 22.0 | 24.7 KB | 396/198/1 | 398 (6.6 ms) |
| update keys 1 and 2 | 10 | 88.0 K | 8.8 K | 14.7 | 15.6 KB | 270/269/1 | 272 (8.1 ms) |
| update keys 1 and 2 | 100 | 94.1 K | 941 | 12.0 | 12.5 KB | 232/231/2 | 234 (9.9 ms) |
| update keys 1 and 2 | 1000 | 105.1 K | 105 | 8.9 | 9.0 KB | 188/187/2 | 190 (11.9 ms) |
| insert | 100 | 309.0 K | 3.1 K | 6.2 | 6.6 KB | 400/393/1 | 402 (8.0 ms) |
| delete | 100 | 265.5 K | 2.7 K | 6.6 | 7.0 KB | 365/364/0 | 367 (6.4 ms) |

After the writes: 20,130,800 documents, managed heap 2,837 MB (input columns included); heap 2,839 MB, fragmented 2 MB, promoted 2,837 MB: gen0 0 MB (0 MB free), gen1 0 MB (0 MB free), gen2 1,908 MB (2 MB free), LOH 931 MB (0 MB free), POH 0 MB (0 MB free); first view still alive: False.

| index | entries | height | leaves | leaf fill | estimated bytes |
|---|---:|---:|---:|---:|---:|
| key0 | 20,130,800 | 5 | 355,946 | 88% | 284 MB |
| key1 | 20,130,800 | 5 | 395,803 | 79% | 316 MB |
| key2 | 20,130,800 | 5 | 380,368 | 83% | 304 MB |
| document table | 20,927,400 | | | | 998 MB |


## Readers while a writer commits (22 reader threads, 5 s per run)

Readers: 80 % primary lookups, 20 % customer lookups, each on the current view. Writer: transactions of 10 key updates. Latency sampled on every 16th read.

| writer | reads/s | p50 | p99 | p99.9 | max | writer items/s | GC pauses | GC pause total | GC pause max |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| none | 18.53 M | 1.2 µs | 2.6 µs | 7.5 µs | 1076.1 µs | - | 0 | 0 ms | 0.0 ms |
| 20,000 items/s | 15.64 M | 1.3 µs | 2.7 µs | 16.0 µs | 15043.8 µs | 19.9 K | 110 | 595 ms | 13.3 ms |
| as fast as possible | 12.03 M | 1.4 µs | 2.9 µs | 2659.6 µs | 8515.3 µs | 61.9 K | 253 | 1357 ms | 8.5 ms |

Total time 01:13.
