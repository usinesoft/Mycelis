# Streamed feed and streamed full copy, 20M items, 2 keys

2026-12-17. Same setup as `2026-12-17-20m-items-frozencache.md`: 3 Mycelis cache nodes and the load client on one PC
(i9-12900KF, 24 threads, 64 GB, Windows 11, Balanced power plan, every process opted out of power throttling), .NET
10.0.13, `--Cache:Keys=2 --Cache:FlushToDisk=false`, values in mapped files. 20M items, values 100-300 bytes, 1M
customers (skewed), 64 requests in flight.

What changed: a feed too large for one frame is **streamed** (`DataChangeKind.FeedPage`, the client's pages of 4 MiB,
one request each; the master passes each page to its replicas while adding it itself, every node builds the new
generation aside, the last page builds the indexes, then the master switches and tells the replicas to switch). A
**full copy** (sync answer of kind Full) is read lazily from a snapshot on the answering node and built aside page by
page on the receiving one, instead of being gathered whole in memory on both sides.

## Feed / load

| | time | items/s |
|---|---:|---:|
| Mycelis, streamed feed into an empty collection (`--feed`) | 64.7 s | 309K |
| Mycelis, streamed feed replacing the 20M (after the first run's puts and a restart) | 63.6 s | 314K |
| Mycelis, load by batches of 1000 puts (earlier) | 81.0 s | 247K |
| FrozenCache, feed into an empty collection (earlier) | 43.3 s | 462K |
| FrozenCache, feed replacing the 20M (earlier) | 53.4 s | 374K |

1M items: streamed feed 4.0 s (252K/s).

The streamed feed is one page at a time end to end: the client sends a page, the master checks it, sends it to both
replicas and adds it to its own new generation meanwhile, and answers once both replicas took it (~58 ms per 4 MiB
page). Nothing overlaps the client's next page with the nodes' work on the current one: that is the obvious next step
(the master could take page n+1 while its replicas finish page n).

During a feed the master holds the old and the new generation: peak working set ~11 GB on the master (mapped pages of
both, plus the index build), private memory 2-6.5 GB per node after. The old generation is deleted once released:
4.86 GB of files per node after the second feed, as after the first.

## Reads after the feed (ops/s, p50 / p99.9)

| run | get by id | query by customer (~90 items) | put | mixed 90/10 |
|---|---:|---:|---:|---:|
| after the first feed (10 s runs) | 439K (105 us / 8.5 ms) | 47.5K (578 us / 57 ms) | 85.8K | 342K |
| after the second feed (5 s runs) | 437K (114 us / 2.6 ms) | 43.1K (623 us / 57 ms) | 82.1K | 348K |

In line with the earlier 20M runs (master reads 293-430K gets/s, ~40K queries/s, puts 87-90K/s).

## Full copy of 20M items into a wiped node

Node 2 stopped, its folder deleted, the 3 nodes restarted (nodes 0 and 1 from their files): nodes 0 and 1 served the
20M items 7.7 s after the start (restore of the mapped files), node 2 had them all 28.6 s after the start, so about
21 s for the full copy (1 MiB sync pages, ~4.6 GB of entries), its private memory peaking near 3.7 GB while the
indexes were built.

This run found a bug that predates this change: a node started without its files adopts its peers' metadata in one
step from version 0, and a collection added in that step was taken for new and empty (version 0, no sync), so the
wiped replica stayed empty until the master's next change (and a wiped master could have served an empty collection
as Ready). Fixed: a replica always asks its master when it creates a store, and a collection is taken for new only by
a node that knew the previous metadata.
