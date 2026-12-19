# Client get path: profile, allocations, read-loop completions (2026-12-19)

Follows `2026-12-19-get-profile.md` (the node side). There the client was the limit on the 4-core Linux server:
~14 µs of CPU per get, against ~4.5 µs for the Redis client.

## Profile (PC, 3 nodes, 64 in flight, ~850K gets/s; dotnet-trace on the benchmark client)

~17 µs of client CPU per get (13 cores), 4.4 KB allocated per get, 7 % of the time in GC pauses.

| where | share | per get |
|---|---|---|
| thread-pool workers spinning for work | 32 % | 5.6 µs |
| request path (caller resumed → next request sent) | 38 % | 6.6 µs |
| of which the send system call | 13 % | 2.3 µs |
| I/O completion threads | 12 % | 2.0 µs |
| read loop (receive, parse, complete) | 8 % | 1.4 µs |
| dispatch, GC | ~10 % | 1.7 µs |

Two causes: a thread-pool hop for every answer (the waiter completed asynchronously), and one send per request.

## 1. Allocations (`ea96a56`)

Measured with a harness (`GC.GetTotalAllocatedBytes` over 200K gets of 200-byte values): 4,250 → 1,456 bytes per get,
sequential and 64 in flight alike. Known master straight to its pool; request sized exactly; answer read into its own
array; pooled async state for the methods awaited once; last decoded address reused; `GetAsync` not through `GetManyAsync`.

PC, 64 in flight: 874K → 957K gets/s, client CPU per get 14.8 → 12.3 µs, GC pauses 7 % → 3 %.

## 2. Read-loop completions (`MeshClientOptions.InlineCompletions`, default on)

The answers that came together resume their callers on the read loop, the writer held so their next requests go out in
one write; after 50 µs the rest go to the thread pool. PC, 64 in flight: same throughput (the node is the limit there),
client CPU per get 12.3 → 4.6 µs.

### Linux server (4 cores, 3 nodes and the client together, 1M items, 2 keys, memory only, JIT bundles)

`base` = `ea96a56` (allocations only), `inline` = with read-loop completions. 64 in flight, two runs each:

| | base | inline |
|---|---|---|
| get by id | 169-195K/s, p50 0.29-0.34 ms, p99 1.1 ms, p99.9 2.2 ms | 324-338K/s, p50 0.11 ms, p99 1.7-2.0 ms, p99.9 4.3-4.7 ms |
| get many (100 ids) | 33.5-33.8K/s | 34.0-34.1K/s |
| query by customer | 46.6-47.6K/s | 47.0-47.5K/s |
| put | 69.6-70.5K/s | 78.3-79.4K/s |
| mixed 90/10 | 133-138K/s | 208-213K/s |

CPU during the gets: the client still uses its ~1.9 CPUs, but per get 10.9 → 5.9 µs; the master 1.5 CPUs for 327K gets/s.
Tail latency grows at 64 in flight (callers of one batch resume one after the other) while the mean falls with the
higher throughput (64 / 330K ≈ 0.19 ms against 64 / 180K ≈ 0.36 ms).

One caller (three runs each):

| | base | inline |
|---|---|---|
| get by id | 45.3-47.3K/s, p50 20 µs | 41.0-42.4K/s, p50 21-23 µs |
| get many (100 ids) | 6.0-6.8K/s | 7.0-7.8K/s |
| query by customer | 9.8-11.3K/s | 10.9-11.7K/s |
| put | 8.0-8.3K/s | 9.1-9.8K/s |
| mixed 90/10 | 26.0-27.2K/s | 23.4-26.5K/s |

A lone get is ~10 % slower: before, the read loop and the caller ran on two threads in parallel (the worker was still
spinning from the last answer), now one thread does both in turn. Skipping the hold for a lone answer did not change
it. Requests with longer round trips gain (puts +15 %): a worker that stopped spinning had to be woken.

Before these two changes (`580d6c8`): 142-154K gets/s at 64 in flight.
