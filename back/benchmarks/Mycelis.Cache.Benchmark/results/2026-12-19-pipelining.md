# Pipelined client connections

2026-12-19, the Linux server of `2026-12-19-linux-redis-20m.md` (Xeon E3-1240 v6, 4 cores / 8 threads): Mycelis only,
`bench.sh --targets mycelis --items 1000000 --keys 2 --mode memory`, 3 nodes and the client on the same machine. Both
versions published with the JIT (`make-bundle.ps1 -JitServer`), so they compare with each other, not with the AOT runs.

- **old** (5f022c3): one request at a time per connection, `PoolSize` = 64 connections per node for 64 in flight.
- **pipelined, first try**: `MYCM` connections with request ids, 4 per node, batched writes; the node runs every request on the thread pool.
- **pipelined**: the same, but the node runs a request on its read loop when no more input is buffered (thread pool otherwise).

## One caller (concurrency 1)

| | old | first try | pipelined |
|---|---|---|---|
| get by id | 29.9-30.6K/s, p50 32-33 us | 25.5-25.7K, p50 37 us | 31.1-31.5K, p50 31 us |
| get many (100 ids) | 5.4-5.6K/s | 5.2-5.3K | 5.75-5.8K |
| query by customer | 7.7-8.2K/s | 7.3K | 8.1-8.3K |
| put | 7.0-7.1K/s | 7.1K | 7.4-7.5K |
| mix 90/10 | 17.8-18.0K/s | 16.2-16.3K | 18.3-18.5K |

The first try cost a lone caller ~5 us per request: a thread hop on the node (and one in the client, which remains).
Running the request on the read loop when nothing else is waiting removed the loss.

## 64 in flight

| | old | first try | pipelined |
|---|---|---|---|
| get by id | 68.6-71.3K/s, p50 0.85-0.93 ms | 80.2-82.4K | 83.0-85.6K, p50 0.62-0.65 ms |
| get many (100 ids) | 23.4-23.8K/s | 28.0-28.8K | 27.7-31.5K |
| query by customer | 30.4K/s | 34.5-36.0K | 35.1-35.4K |
| put | 57.8-59.8K/s | 64.2K | 66.6-67.7K |
| mix 90/10 | 63.7-64.4K/s | 74.9-75.1K | 74.2-76.0K |

+15-20 % throughput and lower tails (mix p99.9 15 ms to 5 ms), with 4 connections per node instead of 64. Redis did
~400K gets/s on this machine (AOT runs): pipelining is not what separates them; the cost per request on the node is.
No errors in any run.
