# Mycelis cache vs Redis, one PC (2026-12-16)

Setup: one 24-thread Windows 11 PC. Mycelis: 3 `mycelis-cache-server` nodes (Release, JIT, Server GC, memory only) on
localhost 6300-6302; puts are confirmed once the master applied them and a replica holds them. Redis 8.0.5 in WSL2
(Ubuntu), default configuration, one instance, no replication. The client (`Mycelis.Cache.Benchmark`) runs on the same
PC for both; Redis uses one multiplexed StackExchange.Redis connection, Mycelis one pooled connection per request in
flight. Redis index: a set per customer, a query is SMEMBERS then MGET.

Memory after the runs: Redis used_memory 301 MB (RSS 321 MB); each Mycelis node 456-500 MB working set (a full copy each,
values appended by puts included, .NET and ASP.NET runtime included).

# Cache benchmark: Redis

- 1,000,000 items, values 100-300 bytes, 50,000 customers (skewed), 64 requests in flight, 10 s per run
- client: 24 logical processors, .NET 10.0.13, endpoints localhost:6379

Load: 1,000,000 items in 2.5 s (393,795 items/s, batches of 1000, 4 in flight).

Items/op: items found per operation (a query by the customer of a random item favours the big customers).

| operation | ops/s | items/op | p50 | p99 | p99.9 | max | errors |
|---|---:|---:|---:|---:|---:|---:|---:|
| get by id | 213,204 | 1 | 222 us | 490 us | 20.43 ms | 44.61 ms | 0 |
| query by customer | 8,902 | 76.7 | 3.15 ms | 51.47 ms | 55.39 ms | 95.84 ms | 0 |
| put (replace value) | 175,197 | 0 | 229 us | 1.32 ms | 22.84 ms | 44.56 ms | 0 |
| mixed 90 % get / 10 % put | 160,586 | 0.9 | 230 us | 7.48 ms | 23.06 ms | 44.69 ms | 0 |

# Cache benchmark: Mycelis

- 1,000,000 items, values 100-300 bytes, 50,000 customers (skewed), 64 requests in flight, 10 s per run
- client: 24 logical processors, .NET 10.0.13, endpoints localhost:6300, localhost:6301, localhost:6302

Load: 1,000,000 items in 3.6 s (274,883 items/s, batches of 1000, 4 in flight).

Items/op: items found per operation (a query by the customer of a random item favours the big customers).

| operation | ops/s | items/op | p50 | p99 | p99.9 | max | errors |
|---|---:|---:|---:|---:|---:|---:|---:|
| get by id | 449,763 | 1 | 114 us | 688 us | 2.46 ms | 63.84 ms | 0 |
| query by customer | 66,893 | 76.4 | 508 us | 8.41 ms | 27.36 ms | 69.73 ms | 0 |
| put (replace value) | 18,601 | 0 | 3.38 ms | 4.13 ms | 12.98 ms | 15.68 ms | 0 |
| mixed 90 % get / 10 % put | 142,337 | 0.9 | 34 us | 4.57 ms | 5.27 ms | 31.13 ms | 0 |

## Mycelis with group commit (same setup, run after the change)

Load: 1,000,000 items in 4.0 s (247,515 items/s, batches of 1000, 4 in flight).

Items/op: items found per operation (a query by the customer of a random item favours the big customers).

| operation | ops/s | items/op | p50 | p99 | p99.9 | max | errors |
|---|---:|---:|---:|---:|---:|---:|---:|
| get by id | 436,483 | 1 | 120 us | 667 us | 1.72 ms | 54.69 ms | 0 |
| query by customer | 66,515 | 76.4 | 496 us | 8.89 ms | 27.64 ms | 79.73 ms | 0 |
| put (replace value) | 112,865 | 0 | 534 us | 1.03 ms | 12.08 ms | 60.37 ms | 0 |
| mixed 90 % get / 10 % put | 380,426 | 0.9 | 85 us | 907 us | 3.96 ms | 95.75 ms | 0 |

## Mycelis with logs (LogFileMeshStorage), flushed to disk on every change

Load: 1,000,000 items in 5.4 s (186,717 items/s, batches of 1000, 4 in flight).

Items/op: items found per operation (a query by the customer of a random item favours the big customers).

| operation | ops/s | items/op | p50 | p99 | p99.9 | max | errors |
|---|---:|---:|---:|---:|---:|---:|---:|
| get by id | 457,096 | 1 | 112 us | 676 us | 1.79 ms | 53.56 ms | 0 |
| query by customer | 67,618 | 76.4 | 496 us | 8.58 ms | 28.07 ms | 75.96 ms | 0 |
| put (replace value) | 26,823 | 0 | 2.58 ms | 3.43 ms | 13.78 ms | 47.74 ms | 0 |
| mixed 90 % get / 10 % put | 204,782 | 0.9 | 53 us | 2.63 ms | 3.25 ms | 43.59 ms | 0 |

## Mycelis with logs, flushed to the OS only (--Cache:FlushToDisk=false)

Load: 1,000,000 items in 2.6 s (391,206 items/s, batches of 1000, 4 in flight).

Items/op: items found per operation (a query by the customer of a random item favours the big customers).

| operation | ops/s | items/op | p50 | p99 | p99.9 | max | errors |
|---|---:|---:|---:|---:|---:|---:|---:|
| get by id | 467,816 | 1 | 113 us | 673 us | 1.92 ms | 56.82 ms | 0 |
| query by customer | 73,244 | 76.4 | 486 us | 6.57 ms | 23.79 ms | 59.76 ms | 0 |
| put (replace value) | 95,248 | 0 | 631 us | 1.37 ms | 15.29 ms | 54.45 ms | 0 |
| mixed 90 % get / 10 % put | 342,070 | 0.9 | 91 us | 970 us | 5.85 ms | 47.64 ms | 0 |

Restart of the 3 nodes on their logs: 1M items reloaded (372 MB of log compacted to 252 MB per node), served in under 3 s.

## Mycelis with values in memory-mapped files (same day, later)

The PC was much slower than for the runs above: the last commit's server, memory only, also capped at ~103 K gets/s
(it gave ~450 K/s before). So these runs are only compared with each other: alternated, two rounds each (5 s per
operation), the last commit (memory only) against the new code (memory only, mapped values flushed to disk, mapped
values flushed to the OS only). Round 2 below; round 1 within 3 %.

| setup | load items/s | get | query | put | mixed 90/10 |
|---|---:|---:|---:|---:|---:|
| last commit, memory only | 166,403 | 102,425 | 30,024 | 62,380 | 96,217 |
| new code, memory only | 172,785 | 103,414 | 29,789 | 61,973 | 97,272 |
| mapped values, flushed to disk | 128,119 | 103,816 | 26,600 | 24,217 | 69,211 |
| mapped values, flushed to the OS | 137,427 | 102,592 | 26,786 | 57,656 | 94,327 |

In the store alone (no network, one thread, 1M items of 3 keys and 100-300 bytes), a get costs the same with mapped
values as in memory: ~0.73 us including a random number.

Memory per node after loading 1M items and the runs (private bytes): memory only 497-510 MB; mapped values 272-281 MB
on the replicas, 402 MB on the master that served the requests (the values are in the working set as file pages, which
the OS can drop). Cache files: 512 MB per node (two 256 MB segments, created at full size).

Restart of the 3 nodes on their files: all 1M items served at the same version 8.4 s after start (3 s of it the
startup grace, then the masters take over). A 1M-item store alone restores in 0.4-0.8 s.

