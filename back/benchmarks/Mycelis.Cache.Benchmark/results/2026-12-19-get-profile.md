# Profiling a get: node and client

2026-12-19. Profiles on the Windows PC (dotnet-trace, dotnet-counters: 3 nodes and the client, 1M items, 64 in flight),
measurements on the Linux server of `2026-12-19-linux-redis-20m.md` (4 cores / 8 threads; nodes on CPUs 0-5, client on
6-7; JIT builds, 1M items, 2 keys, memory mode). "committed" is fce9031 (pipelined connections).

## What a get cost

On the node, the work of a get itself (lookup, value, answer) was 2-3 % of its time. The rest:

| | found | change |
|---|---|---|
| node | `SemaphoreSlim.Release` (the in-flight limit per connection) took a lock every answer: 44 % of request time in lock contention | `RequestGate`: a counter, only the reader waits |
| node | one thread-pool dispatch and one send per answer | the requests read together run on the read loop, answers held and written together (`FrameWriter.Hold`); after 50 us of a batch the rest go to the thread pool, so heavy requests (get many) keep running in parallel |
| node | ~2.5 KB allocated per get | product answer and single-key get sized exactly: ~1.2 KB |
| client | `Task.WaitAsync(timeout)`: a timer per request, created and cancelled under a shared lock | one sweep per connection every 50 ms (a timeout fires up to 50 ms late) |
| client | `LearnMaster` wrote the same dictionary key on every answer | written only when the master changes |
| both (Linux) | every socket completion goes from the epoll thread to the thread pool | `DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1`, set by the host on Linux (`SocketTuning`; 142K gets/s with it set from the code) |

On the PC the node's CPU for 64 in flight went from 8.6 to ~4 cores at the same ~800K gets/s (the client limits there).

## Linux, 64 in flight

| | committed | changes | changes + inline completions |
|---|---|---|---|
| get by id | 84.5-85K/s, p50 0.63-0.65 ms | 95.6-99.2K, p50 0.53-0.56 ms | 151-154K, p50 0.35-0.36 ms |
| get many (100 ids) | 28.1-29.6K/s | 29.9-30.1K | 29.6-29.9K |
| query by customer | 34.5-35.5K/s | 36.8-37.8K | 40.3-40.7K |
| put | 65.3-67.5K/s | 67.1-69.5K | 67.5-67.9K |
| mix 90/10 | 74.8-76.7K/s | 84.6-85.3K | 97.7-101.3K |

One caller: gets 30.5-31.3K/s (p50 31-32 us) committed, 32.3-33.4K (p50 29-30 us) with the changes, 41.1K (p50 22 us)
with inline completions.

CPU during gets: committed, master 3.7 CPUs (a third of it thread-pool spinning: `DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=0`
took it to 2.4 at the same throughput), client 1.97 of its 2. With the changes and inline completions: master 1.4 CPUs
(~10 us per get), client still 1.96 (~14 us per get). The client is the limit on this machine; the Redis client did
~400-450K gets/s on the same 2 CPUs (~4.5 us per get).
