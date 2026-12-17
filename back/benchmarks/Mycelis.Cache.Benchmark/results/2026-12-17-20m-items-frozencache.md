# Mycelis cache against FrozenCache, 20M items, 2 keys

2026-12-17. 3 Mycelis cache nodes against 3 FrozenCache 1.3.7 servers (built from the `v1.3.7` tag, client package
`FrozenCache.Client` 1.3.7), all on one PC with the load client: i9-12900KF (8 P-cores + 8 E-cores, 24 threads),
64 GB, Windows 11, .NET 10.0.13, Server GC everywhere. 20M items, values 100-300 bytes, 1M customers (skewed),
64 requests in flight, 10 s per run.

- Mycelis: `mycelis-cache-server`, `--Cache:Keys=2 --Cache:FlushToDisk=false`, values in mapped files, metadata in
  `LogFileMeshStorage`. Master reads (gets and queries answered by each collection's master) and replica reads
  (`--replica-reads`: any node answers from its copy).
- FrozenCache: `PrimaryIndexType` `Ordered` (the shipped default), independent replicas; the client's `Aggregator`
  (pool of 64 connections per server) sends each read to one replica on the latest version.

## Throttling fix (affects every earlier local result)

The "slow state" seen before (every setup capped near 90-100K gets/s, CPU idle) was Windows 11 power throttling
(EcoQoS): servers started without a visible window run on the E-cores at low clocks. Pinning the 3 nodes to the
P-cores raised gets from 88K to 213K/s (and back to 89K with all cores allowed). Every server here was opted out with
`SetProcessInformation(ProcessPowerThrottling)` (all cores allowed), and the benchmark client now does it for itself.

## Feed / load

| | time | items/s |
|---|---:|---:|
| FrozenCache, feed to an empty collection | 43.3 s | 462K |
| FrozenCache, feed replacing the 20M of the first feed | 53.4 s | 374K |
| Mycelis, load into an empty collection (batches of 1000, 4 in flight) | 81.0 s | 247K |

Not the same operation. A FrozenCache feed is one stream of the whole data set, sent to every server in parallel by
the client, built aside and switched in as a new version once complete. Mycelis has no streamed feed (its mesh feed
is one frame, at most `MaxMessageSize`), so it loads by batches of puts: 20,000 committed changes, each replicated
by the master before the next one in the same slot.

## Reads (ops/s, latencies p50 / p99.9)

Rounds alternated between the targets: FrozenCache, Mycelis master, Mycelis replica, FrozenCache, Mycelis replica,
Mycelis master (plus the runs right after each load).

| run | get by id | query by customer (~90 items) |
|---|---:|---:|
| FrozenCache, after feed 1 | 316K (155 us / 2.2 ms) | 14.7K (3.6 ms / 101 ms) |
| FrozenCache | 322K (157 us / 2.5 ms) | 14.9K (3.5 ms / 44 ms) |
| FrozenCache | 324K (157 us / 2.6 ms) | 14.9K (3.5 ms / 47 ms) |
| FrozenCache, after feed 2 | 307K (157 us / 3.0 ms) | 12.7K (4.1 ms / 53 ms) |
| Mycelis master, after load | 430K (121 us / 1.7 ms) | 40.4K (642 us / 68 ms) |
| Mycelis master | 293K (112 us / 10.9 ms) | 42.4K (614 us / 70 ms) |
| Mycelis master | 424K (107 us / 6.9 ms) | 39.4K (584 us / 91 ms) |
| Mycelis replica reads | 248K (147 us / 4.9 ms) | 30.7K (777 us / 126 ms) |
| Mycelis replica reads | 338K (128 us / 4.1 ms) | 33.0K (646 us / 112 ms) |

Mycelis only (FrozenCache has no single-item writes): put 87-90K/s (p50 ~0.7 ms); mixed 90/10 349K, 333K (master),
277K, 266K (replica reads). One master run of the mix was lost: the PC went to standby during it.

## Memory and disk (after the runs)

| per server | private memory | working set | files |
|---|---:|---:|---:|
| FrozenCache (two versions on disk, after 2 feeds) | 9.3-9.8 GB | 10.1-10.7 GB | 18.6 GB (9.3 GB per version) |
| Mycelis (after the load and ~4 M puts) | 1.8-1.9 GB | 5.5-6.9 GB | 5.5 GB |

## Reading

- **Feed:** FrozenCache is faster, as expected: 1.9× (first feed) and 1.5× (replacing feed) the Mycelis load, and a
  feed is atomic. Mycelis would need a streamed feed (pages, like the paged sync) to compare like for like.
- **Gets:** Mycelis master reads are faster on throughput and p50 (~290-430K/s against ~310-325K/s; p50 107-121 us
  against 155 us); FrozenCache has the steadier tail (p99.9 2.2-3 ms against 1.7-11 ms), and its numbers vary much
  less from run to run.
- **Queries by secondary key:** Mycelis is 2.6-2.9× faster (~40K/s against ~15K/s, p50 0.6 ms against 3.5 ms). The
  FrozenCache client streams every secondary-key answer in batches (`StreamRawDataBySecondaryKey`), even ~90 items.
- **Memory:** a FrozenCache server held ~5× the private memory of a Mycelis node here, with the previous version still
  on disk (and perhaps still mapped or indexed) after the second feed; not investigated.
- So "more specialized = faster" holds for feeding, not for reads on this setup. The bottleneck of FrozenCache reads
  (client, server or protocol) was not profiled.
