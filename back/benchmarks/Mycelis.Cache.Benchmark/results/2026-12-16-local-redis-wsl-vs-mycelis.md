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
