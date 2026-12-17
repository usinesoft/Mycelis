# Mycelis cache, 20M items, master reads vs replica reads, one PC (2026-12-17)

## Setup

The PC is a 24-thread i9-12900KF running Windows 11. Three `mycelis-cache-server` nodes ran in Release (JIT, Server GC) on
localhost, ports 6300-6302. Values were kept in memory-mapped files, flushed to the OS only (`--Cache:FlushToDisk=false`).

The collection has 2 keys per item: id and customer (`--keys 2`). It holds 20,000,000 items with values of 100-300 bytes
and 1,000,000 customers (skewed). The client ran on the same PC with 64 requests in flight and 10 s per run.

The load used batches of 1000, 4 in flight: 20M items in 115 s, about 174K items/s.

Each node, after the runs:
- private memory: 2.0-2.4 GB (indexes, delete markers and the .NET runtime)
- working set: about 7 GB (the value pages are file pages the OS can drop)
- value files: 4.5 GB

## Results

These are two alternating rounds per mode, both taken while the PC was in its fast state (see below). The rounds agree
within a few percent.

| operation | round | master reads | replica reads |
|---|---|---:|---:|
| get by id | 1 | 295,178 (p50 109 us, p99.9 11.7 ms) | 226,035 (p50 139 us, p99.9 5.3 ms) |
| get by id | 2 | 288,558 (p50 108 us, p99.9 13.9 ms) | 229,943 (p50 138 us, p99.9 6.1 ms) |
| query by customer (~90 items) | 1 | 46,561 | 41,634 |
| query by customer (~90 items) | 2 | 43,701 | 42,987 |
| put (replace value) | 1 | 85,743 | 90,522 |
| put (replace value) | 2 | 91,598 | 88,515 |
| mixed 90 % get / 10 % put | 1 | 302,984 | 255,934 |
| mixed 90 % get / 10 % put | 2 | 338,079 | 272,710 |

- **Size costs little.** These numbers are close to the 1M-item, memory-only run on the same day: 455K gets/s, 67K
  queries/s and 115K puts/s. With one request in flight, a get takes 79 us with 20M items and 82 us with 1M.
- **Replica reads lose about 20 % of throughput on one PC.** The nodes share the same CPU, and the client and the kernel's
  loopback networking set the limit, so spreading reads over three processes adds no capacity. It does halve the get
  p99.9. A gain in throughput needs the nodes on separate machines.
- **Counters on the master while it served 290K gets/s** (`dotnet-counters`):
  - CPU: about 2.5 cores user and 4.8 cores system (loopback TCP)
  - allocation: about 820 MB/s, 45-70 gen0 GCs per second, 1-3 % of the time paused
  - thread pool: no queue
  - lock contention: 30-70 per second

## Caution: the PC has a slow state

For a long period earlier the same day, every setup was capped near 95-100K gets/s. That included the 1M-item, memory-only
mesh, which gave 99K, 99K and then 392K gets/s in three consecutive fresh runs.

In the slow state:
- the CPU was about a third busy;
- there were no page faults or disk reads;
- a single request still took about 80 us.

None of these explained it:
- the code under test
- the item count
- the key count
- mapped files against memory
- the power plan (High performance did not help)
- leaked read leases

It ended by itself and could not be reproduced under the profiler. The "PC ~4x slower" day in the 2026-12-16 results was
probably the same effect.

Before trusting a local run, calibrate (3 memory-only nodes with 1M items should give about 450K gets/s) and alternate
the setups over two or more rounds.

## Command

```bash
dotnet run -c Release --project benchmarks/Mycelis.Cache.Benchmark -- --target mycelis --endpoints 127.0.0.1:6300,127.0.0.1:6301,127.0.0.1:6302 --items 20000000 --keys 2 [--no-load] [--replica-reads]
```
