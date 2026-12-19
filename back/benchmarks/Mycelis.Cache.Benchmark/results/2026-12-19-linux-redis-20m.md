# Mycelis against Redis on one Linux server, 20M items

2026-12-19, `linux/bench.sh --items 20000000 --keys 2 --mode memory --rounds 2` (commit 9b7b5b6, AOT server from CI).

## Setup

- Intel Xeon E3-1240 v6 (4 cores, 8 threads, 3.7 GHz), 60 GB RAM, Ubuntu 26.04, kernel 7.0.
- Servers pinned to CPUs 0-5, the client to CPUs 6-7 (hyper-thread siblings of 2 and 3): everything on one machine, over loopback.
- Mycelis: 3 nodes, values in memory (`--Mesh:DataDirectory=`). Redis 8.12.2 (built from source): a primary and 2 replicas, no AOF and no RDB; every put waits for one replica (`WAIT 1`), like a Mycelis change.
- Reads go to the master or primary on both (no replica reads). The Redis query is one `EVAL_RO` script (SMEMBERS + MGET).
- 64 requests in flight, 10 s per operation, items of 100-300 bytes, rounds alternated (Mycelis, Redis, Redis, Mycelis).

## Results (the two rounds of each)

| | Mycelis | Redis | Mycelis / Redis |
|---|---|---|---|
| load (batches of 1000) | 165-166K items/s (121 s) | 283-285K items/s (70 s) | 0.58 |
| get by id | 67-69K/s, p50 0.91 ms, p99 3.5-4.5 ms | 398-426K/s, p50 0.12 ms, p99 0.65-0.68 ms | 0.17 |
| query by customer (~90 items) | 18.4-18.8K/s, p50 2.2 ms, p99.9 190-200 ms | 6.35-6.37K/s, p50 7.1 ms, p99.9 74-79 ms | 2.9 |
| put | 45-47K/s, p50 1.3 ms | 85-102K/s, p50 0.6-0.7 ms | 0.5 |
| mix 90 % get / 10 % put | 62-64K/s, p50 1.0 ms | 221-244K/s, p50 0.25 ms | 0.27 |
| resident memory, 3 copies | 18.7-19.0 GB | 16.5 GB | 1.15 |

No errors in any round.

## Findings

- Opposite of the local results for gets and the mix (there Mycelis was ~2× faster than Redis in WSL2). On this 4-core machine the cost per request decides: during gets the master node used ~3.8 of its 6 CPUs, with ~22 % system and ~10 % soft-interrupt time, and the client its 2 CPUs fully. Every Mycelis request is its own send and receive on a pooled connection, both in the client and on the node; the Redis client pipelines many commands on one connection, and a single-threaded Redis answers them in batches.
- Queries stay ~3× faster: an index range plus one read per item beats SMEMBERS + MGET even here. Their p99.9 (~200 ms) is long: probably GC pauses with a ~6 GB heap, to check.
- Memory is now close: Mycelis keeps the values in 64 MiB segments, Redis per key.
- The raw files of this run were deleted on the server by mistake; the numbers above are copied from them.

## Second run: get many, and values in files

Same setup, with the "get many" run added (`--get-many 100`: 100 random ids per call, Mycelis `GetManyAsync`, Redis `MGET`, one request each); work folder on a separate disk (`/data`). First memory mode again, then `--mode os` (Mycelis: mapped value files flushed to the OS only; Redis: AOF with `appendfsync no`). Two rounds each, no errors.

| | Mycelis memory | Redis memory | Mycelis os | Redis os |
|---|---|---|---|---|
| load | 168K items/s | 277-288K | 160-161K | 192-193K |
| get by id | 65K/s | 450-456K | 67-68K | 265-328K |
| get many (100 ids) | 20.8-21.3K calls/s (2.1M items/s) | 18.7-18.9K (1.9M items/s) | 19.8-20.7K (2.0M items/s) | 9.8-13.8K (1.0-1.4M items/s) |
| query by customer | 18.5-19.2K/s | 6.3-6.4K | 17.3-17.4K | 4.8-5.3K |
| put | 47K/s | 90-92K | 45-46K | 71-78K |
| mix 90/10 | 67K/s | 236-244K | 62-63K | 197-229K |
| resident memory, 3 copies | 19.3-19.4 GB | 16.5 GB | 12.2 GB | 16.9 GB |
| data on disk | - | - | 13.5 GB | 13.3-13.9 GB |

- With 100 ids per request Mycelis reads more items per second than Redis (memory: +12 %; os: 1.5-2×; Redis's MGET loses a third to a half with the AOF on, cause not checked). The work per item is not the gap: the cost per request is.
- With mapped values the replicas hold ~2.4 GB each (the master ~7.2 GB after serving the reads), against ~5.6 GB per Redis instance.

## Next

- Next for Mycelis: batch requests per connection (several frames per write, a read loop answering several requests), in the client and on the node, then run this again. A client on its own machine, next to the server, would also give a fairer picture.
