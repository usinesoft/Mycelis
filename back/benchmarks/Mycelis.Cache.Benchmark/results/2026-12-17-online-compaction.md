# Online compaction of the value log: cost and gain

2026-12-17. 3 Mycelis cache nodes and the load client on one PC (i9-12900KF, 24 threads, Windows 11, .NET 10.0.13,
Server GC, every process opted out of power throttling), mapped values flushed to the OS, 256 MB segments, 2 keys.
Each run starts on empty data: load 1M items (values 100-300 bytes), then get, query, put and the 90/10 mix, 30 s
each, 64 requests in flight. "Before" is commit `d175dbc` (no online compaction, markers kept forever); "after" compacts
while the garbage exceeds the live bytes (steps of max(64 KiB, 2 × the change's bytes)).

| run | put ops/s (p50 / p99) | mixed ops/s (p99) | segment files after, 3 nodes |
|---|---:|---:|---:|
| before | 102,881 (575 us / 1.32 ms) | 317,563 (1.06 ms) | 3,840 MB |
| before | 99,446 (576 us / 1.51 ms) | 296,777 (1.18 ms) | 3,840 MB |
| before | 105,783 (576 us / 1.16 ms) | 340,638 (1.02 ms) | 3,840 MB |
| after, step switched off (accounting only) | 99,012 (601 us / 1.31 ms) | 319,469 (1.06 ms) | 3,840 MB |
| after | 85,263 (606 us / 2.41 ms) | 307,363 (1.59 ms) | 1,536 MB |
| after | 87,730 (606 us / 2.26 ms) | 315,178 (1.41 ms) | 1,536 MB |
| after | 86,365 (607 us / 2.30 ms) | 314,366 (1.47 ms) | 1,536 MB |
| after | 89,813 (645 us / 2.30 ms) | 330,863 (1.18 ms) | 1,536 MB |

Gets (459-468K/s) and queries (62-64K/s) are the same before and after. Each node wrote about 1.3 GB of values over the
two write runs; with compaction its files stay at 2 segments (the live data, ~230 MB, plus the garbage allowed and the
segment being written), against 5 without.

- **Cost:** puts −13 % (the writer of the collection is saturated), p99 ~2.3 ms against ~1.3 ms; the mix within the
  noise to −8 %. The per-put accounting (one more index lookup, live bytes per segment) costs nothing measurable.
- **Where (CPU samples of the master's `Save` during puts):** the compaction step is ~30 % of it, mostly the index's
  copy-on-write of the 32-document chunks of the moved documents and the extra log write.
- A first version (steps of max(256 KiB, 4 × the change's bytes), any segment half garbage compacted) cost puts −15 %
  and p99 ~5 ms: compacting only past 2× space and with smaller steps halved the tail.
