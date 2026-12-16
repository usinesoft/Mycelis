# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

# Commands

Run from `back/` unless noted. `global.json` (repo root) pins SDK 10.0.1xx+ and selects Microsoft.Testing.Platform for `dotnet test`.

```bash
dotnet build Mycelis.slnx                              # also runs `npm ci` (first time) + `npm run build` in front/
dotnet build Mycelis.slnx -p:SkipFrontendBuild=true    # backend only (no Node.js needed)
dotnet test --solution Mycelis.slnx                    # all .NET tests
dotnet test --project tests/Mycelis.Mesh.Tests --filter "FullyQualifiedName~MeshNodeTests"     # one class (NUnit filter syntax)
dotnet test --project tests/Mycelis.Mesh.Tests --filter "Name=Broadcast_reaches_every_other_node"   # one test
dotnet publish src/Mycelis/Mycelis.csproj -c Release -r win-x64   # Native AOT; run from PowerShell/cmd, not Git Bash
```

Local mesh, from the repo root (builds, starts `-Nodes N` nodes, default 3, node i on TCP 6100+i / HTTP 5100+i, shows live status, Ctrl+C stops all; logs in `.mesh-logs/`, saved metadata and data in `.mesh-data/`, kept between runs). Options: `-NoBuild`, `-SkipFrontend`, `-Open`, `-Fresh` (delete `.mesh-data/` first):

```powershell
./scripts/run-mesh.ps1
./scripts/run-mesh.ps1 -Config   # same with the configuration store server (data in .mesh-data-config/)
./scripts/run-mesh.ps1 -Nodes 5  # any count from 1 to 100 (1 node stays HomeAlone: no controller)
./scripts/run-mesh.ps1 -Nodes 4 -Locations dc1/r1, dc1/r2, dc2/r1   # datacenter/rack per node, node i takes entry i mod count
./scripts/run-mesh.ps1 -Nodes 4 -OutboundOnly 0,2   # nodes 0 and 2 are outbound-only (accept no connections)
```

Or a single node by hand:

```bash
dotnet run --project src/Mycelis -- --Urls=http://localhost:5101 --Mesh:Port=6101
```

Console client (`mycelis-cli`), given one or more mesh TCP endpoints; it connects to the first available one. Commands: `help`, `mesh`, `start <rank>`, `stop <rank>`, `collections`, `add <name>`, `remove <name>`, `rename <name> <new-name>`, `change <collection> <key> <value>` (value stored as UTF-8 bytes), `changemany <collection> <key>=<value>...`, `feed <collection> [<key>=<value>...]` (replace the whole content), `delete <collection> <key>`, `get <collection> <key>`, `getall <collection>`, `exit`/`quit`; options `--datacenter=<name>` `--rack=<name>` give the client's location (double or single quotes group words: `add "my orders"`, `set app k '{"a": 1}'`; the other quote kind is kept inside). A `MeshClientException`, `ArgumentException`, `FormatException` or `IOException` from a command prints `error: ...` and the shell goes on. It reads stdin when stdin is redirected, e.g. `"mesh" | mycelis-cli ...`:

```bash
dotnet run --project src/Mycelis.Cli -- localhost:6100 localhost:6101 localhost:6102
```

Configuration store client (`mycelis-config`): the same commands plus `import <collection> <file>` (creates the collection if needed), `export <collection> [<file>]`, `set <collection> <key> <json-or-text>` and `resolve <collection> [<key>]`. Its server is `mycelis-config-server` (same options as `Mycelis`):

```bash
dotnet run --project src/Mycelis.Config.Server -- --Urls=http://localhost:5101 --Mesh:Port=6101
dotnet run --project src/Mycelis.Config.Cli -- localhost:6100 localhost:6101 localhost:6102
```

Sample application configured from the store (`samples/Mycelis.Config.Sample`; import its `documents/*.json` first, see its `Program.cs`): `dotnet run --project samples/Mycelis.Config.Sample` (options in its `appsettings.json`, section `Mycelis`, overridable as `--Mycelis:Collections:0=...`).

Index benchmark (`Mycelis.Index`, 20M items by default, about 2 min, needs ~8 GB of RAM; options in its `Program.cs`; `DOTNET_gcServer=1` for Server GC):

```bash
dotnet run -c Release --project benchmarks/Mycelis.Index.Benchmark -- --items 20000000
```

Cache experiment: a node is `mycelis-cache-server` (same options as `Mycelis`; `--Cache:Keys=N`, default 3; its `appsettings.json` has no data directory: memory only). The load client runs the same workload (load, get, query by customer, put, mixed) against a cache mesh or Redis (`REDIS_PASSWORD` for a password; options in its `Program.cs`):

```bash
dotnet run -c Release --project benchmarks/Mycelis.Cache.Benchmark -- --target mycelis --endpoints localhost:6300,localhost:6301,localhost:6302
dotnet run -c Release --project benchmarks/Mycelis.Cache.Benchmark -- --target redis --endpoints myserver:6379
```

Front end (from `front/`): `npm start` (ng serve, proxies `/api` to `localhost:5100` via `proxy.conf.json`), `npx ng test --watch=false` (Vitest).

CI (`.github/workflows/build.yml`): on push to main, PRs and `vX.Y.Z` tags it tests everything, then AOT-publishes the server (with dashboard) and the CLI for win-x64 (windows-latest) and linux-x64 (ubuntu-22.04), as `mycelis-{server,cli,config-server,config}-<label>-<rid>` zip/tar.gz artifacts, and on Linux packs the NuGet packages (`Mycelis.Mesh`, `Mycelis.Config`, `Mycelis.Extensions.Configuration`; `IsPackable` is false by default in `Directory.Build.props`, true only there). A `v*` tag also creates a GitHub release with those archives and packages (or adds them to a release made by hand on GitHub, which made the tag) (a tag with `-`, e.g. `v1.0.0-rc1`, is a prerelease). Publish runs in pwsh because bash drops `ProgramFiles(x86)` on Windows.

Environment notes:
- Angular is pinned to 21 because the local Node (22.13) is below Angular 22's minimum (22.22).
- AOT publish on Windows needs the VS C++ tools, and `vswhere.exe` (`%ProgramFiles(x86)%\Microsoft Visual Studio\Installer`) on PATH. Git Bash drops `ProgramFiles(x86)`, so the native link fails there.
- `Mycelis.csproj` downgrades NU1903 to a warning: SDK 10.0.402 bundles ILCompiler 10.0.13 (CVE-2026-111497). Remove that once the SDK is updated. Pinning a newer `Microsoft.DotNet.ILCompiler` package does not work with this SDK.

# Code conventions

- `TreatWarningsAsErrors` everywhere; central package versions in `back/Directory.Packages.props`.
- Tests: NUnit 5 on Microsoft.Testing.Platform (`EnableNUnitRunner`, test project is an Exe). Constraint model only (`Assert.That`), `Assert.EnterMultipleScope()`, `[CancelAfter]` + `CancellationToken` parameter for timeouts. NUnit.Analyzers is on.
- Mesh tests use real loopback sockets via `TestMesh` (free ports, nodes indexed by rank, per-node inbox).
- CLI tests drive `CommandShell` with a fake `IMeshClient` and `StringReader`/`StringWriter`. Built-in commands go in the `CommandShell` constructor (`Mycelis.Shell`); a product adds its own with `CommandShell.Add`.
- `Mycelis.Mesh` is `IsAotCompatible`; internals visible to the test project.

# Mission statement

This is a distributed computing platform which will be the base for different concrete systems.

The abstract part has multiple layers.

## Technology

For now dotnet 10 in AOT mode. A web API that exposes only monitoring endpoints and a TCP server as BackgroundService.
An Angular dashboard will be served by the backend as static files at root URL.
The dashboard will be built automatically when the backend is built.

Each level will be an independent project.

### Layout

- `back/` — .NET solution
  - `Mycelis.Mesh` — class library implementing Level 0 (the network mesh)
  - `Mycelis.Hosting` — the server host as a library: `MeshHost.RunAsync(args, MeshHostOptions { Product, StoreFactory })` (web API, `MeshService`, `ActiveMeshView`, monitoring API, dashboard files); every server executable is a one-line `Program.cs` over it
  - `Mycelis` — the plain mesh server (`MeshHost.RunAsync(args)`); serves the dashboard
  - `Mycelis.Shell` — the console client's shell as a library (`CommandShell`, `Command`, `ShellHost.RunAsync(args, name, configure)`), reused by product clients
  - `Mycelis.Cli` — `mycelis-cli.exe`: `ShellHost.RunAsync` with the built-in commands only
  - `Mycelis.Config` — the configuration store product (see below): server hooks and client, no shell; `Mycelis.Config.Server` (`mycelis-config-server.exe`) and `Mycelis.Config.Cli` (`mycelis-config.exe`, which holds the shell commands, `ConfigCommands`)
  - `Mycelis.Extensions.Configuration` — the .NET configuration provider over the store (`AddMycelis`)
  - `samples/Mycelis.Config.Sample` — a console app configured from the store, with reload
  - `Mycelis.Index` — experiment for the future cache product: copy-on-write B+tree indexes (see below); `benchmarks/Mycelis.Index.Benchmark` compares it with read-only layouts (results in its `results/`)
  - `Mycelis.Cache` — the minimal cache product over `Mycelis.Index` (see below), `Mycelis.Cache.Server` (`mycelis-cache-server.exe`); `benchmarks/Mycelis.Cache.Benchmark` is the load client (Mycelis or Redis)
  - `tests/Mycelis.Mesh.Tests`, `tests/Mycelis.Cli.Tests`, `tests/Mycelis.Config.Tests` (also the provider; `ConfigTestMesh` starts three config nodes), `tests/Mycelis.Index.Tests`, `tests/Mycelis.Cache.Tests`
- `front/` — Angular dashboard, built as part of the backend build and served as static files at `/`. The logo is `src/app/logo.ts` (drawn in `--brand`) with a tile version in `public/favicon.svg`; colour tokens live in `src/styles.css`

### AOT rules

- No reflection-based serialization: use source-generated `JsonSerializerContext` for all JSON.
- Only trimming/AOT-compatible dependencies; no runtime code generation or `dynamic`.
- Keep the AOT publish warning-free (treat trim/AOT analyzer warnings as errors).

### Monitoring endpoints (initial)

Node list (with rank), connection status per peer, message counters (sent/received, per peer and total).

# Level 0 : The network mesh

A graph of fully interconnected **nodes** that use TCP for communication.

Each node is identified by its IP address and port (no separate id).

Nodes are ordered by IP, then port. A node's **rank** is its position (0-based) in this sorted list. Ranks are dynamic: when nodes join or leave, ranks are recomputed and the mesh adjusts its connections accordingly.

Node *host* and *port* are specified in a config file. If the host is specified as a hostname it will be converted to IP at startup.


Each **node** has both a TCP server and a pool of TCP clients.

Each **node** listens to everybody and connects to higher rank nodes.

Each node can send a **message** to other nodes either individually or as *broadcast* 

A **message** at this level is simply a uint32 size (little-endian) followed by a byte[] of that size.

TCP servers listen *asynchronously* in an infinite loop.

The **node inventory** is the complete list of nodes known at the moment. It will be abstracted out. 

First **node inventory** implementation will be a list read from the config file.

Provision an event for nodes joining and leaving the mesh.

A **MeshClient** can connect to any node. It takes one or more nodes as parameters and connects to the first one available. A client can read the mesh topology. It is meant for a service serving many final clients: it keeps a pool of connections per node, so concurrent requests do not wait for each other.

All nodes share a **metadata**: a version, initialized at 0, and a list of **collections**. Each collection is identified by a unique, trimmed, case-sensitive name. Only the controller can alter the metadata, and each update increases the version. The metadata is replicated on all nodes. A client may ask to add, remove or rename a collection; if it is connected to a node that is not the controller, the request is routed to the controller. Every collection has a single **master**: the node that manages data changes in the collection. The master-collection mapping is part of the metadata, managed by the controller, and the masters are evenly distributed over the mesh.

Collections hold **data items** `(string? key, long[] indexes, byte[] value)` in a `CollectionStore` (abstract; `MemoryCollectionStore` is the test implementation, a dictionary by key). Each collection's data is versioned: the version only increases, by one for every change. Only the master of a collection modifies its data, and the changes are replicated to the other nodes. A client connected to a node that is not the master has its change routed to the master. The client can put one item, put many items at once (one change), delete an item, **feed** the collection (replace its whole content), get one item by key and get all items; reads are also routed to the master. Every operation is a single data frame on each hop of the network, whatever the number of items. Every stored entry knows the version that changed it, and a delete leaves a marker, so a node that catches up sends its version and receives only the newer entries. A change succeeds only once at least one replica holds it. A new master serves nothing until it caught up with the most advanced active node.

Each node **persists** its metadata and data as JSON files (`Mesh:DataDirectory`), written transactionally (old file renamed aside, removed only once the new one is in place), and reloads them when it starts, so a node or the whole mesh can restart without losing anything.

A **feed** does not amend the existing data: the new content is built aside and switched in atomically once complete, as one new version that every item carries.

Each node may be given a **datacenter** and a **rack** (`Mesh:Datacenter`, `Mesh:Rack`, optional strings). A client may give its own; it then connects to the closest available node (same datacenter first, then same rack), and moves there automatically when such a node becomes available.

A node may be **outbound-only** (`Mesh:Nodes:i:OutboundOnly=true` in the node list, the same on every node, its own entry included): it can not accept connections (e.g. a PC behind NAT), so it dials every normal node, whatever the ranks, and two outbound-only nodes never connect. Outbound-only nodes take part in the election and can be masters like any node.

Every node sends a **heartbeat** to every other node every N seconds (`HeartbeatInterval`, default 1 s). A heartbeat contains the network parameters (sender IP and port) and the metadata version. If a node misses 3 heartbeats (`MissedHeartbeatsBeforeDisabled`) it is **disabled**: this is only a status seen by the other nodes, and the connection stays open. When its heartbeats arrive again it is **active** again. Nodes do not send heartbeats to a node they consider disabled.

**Controller election.** The lowest-rank node among those with the highest metadata version is the **Controller**, and there is only one controller at a time. At each heartbeat cycle every node checks whether the mesh changed. A node that finds itself in position to be controller promotes itself to **ControllerCandidate**. A controller (or candidate) no longer in that position becomes a **Slave**. The role (Slave, ControllerCandidate, Controller, HomeAlone) is sent with every heartbeat, and each node stores its peers' roles. A candidate promotes itself to Controller once it has received a Slave role from all active nodes, and a **majority** of all the nodes in the inventory (itself included) follows it. A controller that loses that majority steps down. A metadata change takes effect only once a majority of the nodes accepted it. A single node can not be a controller: a node with no active peers is in the special role **HomeAlone**.

## Level 0 implementation decisions

These are not obvious from the spec above. Keep them unless the spec changes.

- **One bidirectional TCP connection per pair**, opened by the lower-rank node (an outbound-only node always dials, see below). The accepting (higher-rank) side sends over that same connection; it never dials back.
- **Handshake:** the connecting side's first frame is `"MYC0"` + its listening address as UTF-8 `ip:port` (`Handshake.cs`). The accepting side needs it because the remote port of an accepted socket is ephemeral. Connections from addresses not in the inventory are rejected.
- **Joined/Left** = a connection with that node was established or closed (`MeshNode.NodeJoined`/`NodeLeft`). If a second connection arrives for the same peer, the newer one replaces the older one silently, with no Left/Joined events.
- **Retry:** the connect loop tries missing higher-rank peers every `ConnectRetryInterval`. This handles startup order. It is not the deferred reconnect policy.
- **Message kind byte:** after the handshake, the first byte of every frame payload is a `MessageKind` (0 = data, 1 = heartbeat, 2/3 = topology request/response, 4/5 = node command request/response from/to a client, 6/7 = node command forward/ack between peers, 8/9 = collection change request/response, 10/11 = collection change forward/ack, 12 = metadata request, 13 = metadata, 14/15 = metadata proposal/ack, 16/17 = peer content read request/response, 18/19 = data put request/response, 20/21 = data put forward/ack, 22 = data replicate, 23/24 = data sync request/snapshot, 25 = data version notice, 26/27 = data query request/response, 28/29 = data query forward/ack, 30 = data replicate ack, 31/32 = product request/response, 33/34 = product forward/ack). On peer connections the kind byte's high bit (`MessageFraming.LiveFlag`, 0x80) means "sent while active"; it is masked off before dispatch and never set towards clients. `MessageReceived` delivers only data, without that byte. Message and byte counters cover data only; heartbeats have their own counters.
- **Heartbeat wire format** (`HeartbeatMessage`): address length (4 or 16), address bytes, port (uint16 LE), metadata version (int64 LE), role (1 byte), the leader the sender follows: 0 for none, or an address in the same encoding, then the sender's location (datacenter, rack: each a length byte, 0 for none, and UTF-8; a heartbeat that ends before it is read as no location). A heartbeat whose sender differs from the connection's peer is ignored.
- **Datacenter/rack affinity** (`NodeLocation`, `MeshOptions.Datacenter`/`Rack`, `MeshClientOptions.Datacenter`/`Rack`, `MeshClient.Location`):
  - Names are trimmed (empty = none), compared ignoring case, at most 255 UTF-8 bytes, no control characters. A node's location travels in its heartbeats (stored per peer in `HeartbeatMonitor`, kept while disabled), and in `NodeStatus.Location`, `TopologyNode.Location` (topology wire: after the role, same encoding), `/api/mesh` (`datacenter`, `rack`) and the dashboard's node cards. No affinity between nodes: it only steers clients.
  - `NodeLocation.Closeness(wanted, node)` = 2 for the same datacenter + 1 for the same rack (within the same datacenter when one is wanted); only names the client gives count, so a client without location sees all nodes alike and behaves as before.
  - The client learns locations and states from topologies (`seen`, only an active source's states count). `HomeOrder` puts usable nodes first (not known inactive, not disabled in the last active view), then the closest, the home node first among equals. With a location: `ConnectAsync` reads a topology and moves; the first mesh request without a topology reads one first (`LocateAsync`, once, again after a failure); `MoveCloserAsync` runs after a topology read and at every watchdog round, and makes the closest usable node the home node if it is closer (or the home node is unusable) and can be reached. So the client comes back to a closer node that returns, as long as the watchdog runs. The fallback from an inactive node also goes by closeness.
  - Data and product requests still go straight to the collection's master once known: affinity chooses the routing node, not the master. The config provider passes `Datacenter`/`Rack` to its client and then keeps a 10 s watchdog.
- **Active/Disabled** (`HeartbeatMonitor`, `MeshNode.NodeStateChanged`, `GetState`): a peer never heard from is Disabled. Disabled means more than `interval × missed` elapsed since its last heartbeat and its last live frame: any frame a peer sent while active (live flag) proves it alive (`HeartbeatMonitor.OnFrame`), because a heartbeat queued behind large frames on the same connection can arrive late. A live frame only keeps an Active peer active: only a heartbeat activates one (it brings version, role and leader), and `SinceLastHeartbeat` stays heartbeat-only. An inactive node's frames carry no flag, so it is disabled even while it answers peers. Heartbeats are still sent every interval, whatever the traffic: they carry the election state. Sending and the missed-heartbeat check run in the same loop (send first, then check), so a stalled node does not disable its peers before announcing itself.
- **Avoiding mutual silence** (needed because disabled peers get no heartbeats): both sides send an immediate heartbeat on every new connection, and a node replies at once to a peer it re-activates. Without these, two nodes that disabled each other would stay disabled forever.
- **Election details** (`ControllerElection`, `MeshNode.UpdateRole`, `Role`, `Controller`, `RoleChanged`):
  - HomeAlone is the initial role and wins over every other rule: with no Active peers a node is always "in position" with trivially all-slave peers, so without it a lone node would make itself controller. A peer that is still HomeAlone holds up a candidate until it sees the others and becomes Slave.
  - The enum is `NodeRole`, because `NodeStatus` is the monitoring snapshot and `NodeState` is Active/Disabled.
  - Contenders are the node itself plus its Active peers; a peer's version, role and leader come from its last heartbeat. They are stored per peer in `HeartbeatMonitor`, not in `MeshTopology`, which stays immutable.
  - **Majority (quorum)** = `ControllerElection.Quorum(inventory size)` = N/2 + 1. Each node follows (votes for) the node it sees in position (`leader`, null when it has no active peer or is inactive) and sends it in heartbeats; a leader change triggers an immediate heartbeat. Followers = self + Active Slave peers whose leader is self. Candidate → Controller needs followers ≥ quorum and all active peers Slave; Controller without quorum → back to ControllerCandidate. One vote per node, and majorities intersect, so two groups that can not see each other never both elect a controller; the minority side shows a candidate and reports NoController. Cost: 2 nodes need both; 3 tolerate 1 down, 5 tolerate 2.
  - One transition per cycle, and a role change triggers an immediate heartbeat to Active peers.
  - Each cycle runs: send heartbeats → check for missed heartbeats → election step.
  - "Not in position" demotes a candidate as well as a controller.
  - **A peer's known version never goes down** while its connection lasts (`HeartbeatMonitor.NoteMetadataVersion`, max-merge in `OnHeartbeat`); adopting metadata from a peer notes its version too, and a new connection (`OnNewConnection`) takes the next heartbeat as is (a restarted node may have less). Without this, a follower that adopted the controller's push but still held the controller's older heartbeat version saw itself ahead, followed itself and refused the next proposal (NoQuorum on the second change in a row).
- **Metadata** (`MeshMetadata`, `CollectionChange`, `MeshNode.ExecuteCollectionChangeAsync`, `MetadataChanged`):
  - Immutable; `TryApply` returns a new instance with version + 1, or a status (AlreadyExists, NotFound, InvalidName) and no change. Names: trimmed, non-empty, no control characters, at most 256 UTF-8 bytes; collections keep creation order and a rename keeps the position.
  - The controller (`Role == Controller` and active) runs changes one at a time (`changeGate`): it sends the new metadata as a proposal (kind 14) to its active peers and commits it only when enough accept (kind 15, early exit) to make a majority with itself. Commit = install it here, then push the full metadata (kind 13) to its active peers. Otherwise nothing changes and the result is NoQuorum. A peer accepts a proposal only from the node it follows, only if newer than its metadata, and not if it accepted another node's proposal for that version within `ForwardTimeout` (it may still be committed). An accepted proposal is not applied: only the push commits it. So a controller cut off from the majority, which still sees itself controller until heartbeats time out, can not change anything. A node routes a change to the controller it sees (`Controller`), with the same id/ack mechanism as node commands (`RequestFromPeerAsync`, `pendingRequests`; acks carry the id first). No controller seen → NoController; no ack in `ForwardTimeout` → Unreachable; the target is no longer controller → NotController.
  - **Catch-up:** a node adopts metadata only if its version is higher. A heartbeat with a higher version than ours makes us request the peer's metadata (kind 12), at most once per heartbeat interval. This covers nodes that were disabled, inactive or not yet connected during a push.
  - **Masters** (`MeshMetadata.MasterOf`/`CollectionsOf`/`Rebalance`): stored per collection and serialized after its name (an address). Eligible nodes = the controller's view of the active nodes (itself + Active peers, rank order). Add assigns the least loaded (lowest rank on a tie); rename keeps the master. At every heartbeat cycle the controller runs `RebalanceMastersAsync` in the background (skipped if `changeGate` is busy): collections of a master that is no longer active move to the least loaded nodes, then the most loaded node (highest rank on a tie) hands its latest collection to the least loaded one until the spread is at most 1. Each rebalance is a normal committed metadata change (version + 1, majority). So a stopped or disabled node loses its collections at once and gets some back when it returns; when data exists, that move will need a handover.
  - The version takes part in the election, so a node that is behind is never in position; once it catches up, the lowest rank wins again (handback).
  - **Limits:** a change confirmed just before the controller dies, before its push reaches anyone, is lost: acceptors do not keep unconfirmed proposals. A client retry after a lost response can report AlreadyExists/NotFound for a change that was applied.
- **Outbound-only nodes** (`NodeEndpointOptions.OutboundOnly`, `INodeInventory.OutboundOnly`, `MeshTopology.SelfIsOutboundOnly`/`IsOutboundOnly`/`CanConnect`):
  - Dial rule (`MeshTopology.OutgoingPeers`): an outbound-only node dials every peer that is not outbound-only; a normal node dials the higher-rank peers that are not outbound-only. So a normal node only accepts from an outbound-only one, and the pair of two outbound-only nodes has no connection (`CanConnect` false). The handshake checks only the declared address against the inventory, not the socket's remote address, so an outbound-only node behind NAT declares its own (e.g. LAN) `ip:port`.
  - The startup grace waits only for the peers it can connect to. An unconnectable peer stays Disabled in its view forever (it still counts in the inventory size, so in the quorum).
  - The flag shows in `NodeStatus.IsOutboundOnly`, `TopologyNode.OutboundOnly` (topology wire: a flags byte after the role, bit 0), `/api/mesh` (`outboundOnly`), the CLI `mesh` table ("(outbound-only)") and the dashboard (badge, and "no link" between two outbound-only nodes). A client never moves to an outbound-only node it was not given (`MeshClient.IsUnusable`): it probably can not reach it.
  - **Limits with two or more outbound-only nodes** (no policy change by decision): they can not see each other, so one may follow itself (wasted vote: in edge cases no majority, e.g. 5 nodes, 3 outbound-only, one normal node down); a collection mastered by one of them gets no replication, sync, version notices or routed requests from the others (Unreachable, they catch up through nothing). With one outbound-only node everything works. Relaying through normal nodes would remove these limits.
- **Election startup grace:** for the first `interval × missed` after `Start`, a node keeps its role (HomeAlone) until it has heard from every known peer. This avoids needless churn, such as nodes 1 and 2 electing 1 before node 0 is heard from.
- **Stale controller window:** a frozen or cut-off controller keeps its role in its own view until its peers time out (`interval × missed`), then loses its majority and steps down. Meanwhile it can not commit changes (no majority accepts) and the others may already have elected a new controller.
- **Inactive node** (`MeshNode.Deactivate`/`Activate`/`IsActive`, the CLI `stop`/`start`): an inactive node sends no heartbeats and takes no election step, so peers see it Disabled. It keeps running the missed-heartbeat check, so it sees its peers Disabled in turn rather than frozen in their last state; its connections stay open and it still serves clients and routes commands. It reports itself Disabled and drops to HomeAlone (under `roleSync`, so a racing election step cannot revive its role); when activated it competes again from scratch. Peers report no role for a Disabled node: its last one is stale. `Activate` sends a heartbeat at once to every connected peer, active or not. Tests also use it to simulate a frozen process. `MeshNode` accepts a `TimeProvider`; `HeartbeatMonitor` is unit-tested with `FakeTimeProvider`.
- **Persistence** (`MeshStorage`, `JsonFileMeshStorage`, `TransactionalFile`, `StoredCollection`; `MeshNode` takes an optional storage, none = memory only; the host uses `Mesh:DataDirectory`, default `data` next to the executable, one sub-folder per node address via `MeshOptions.NodeDataDirectory`):
  - Files: `metadata.json` and `collections/<name>.<hash>.json` (name: lower-case letters, digits, `-`, `_` kept, other UTF-8 bytes `%XX`, cut to 40 chars; hash = 8 bytes of SHA-256 of the exact name, since names are case-sensitive and file systems may not be). A collection file holds name, version, base version, lineage and every entry (markers as `{key, version}`, values base64). JSON is source-generated (`StorageJsonContext`), camelCase, indented.
  - `TransactionalFile.Write`: write `file.tmp` and flush to disk, rename `file` to `file.bak`, rename `file.tmp` to `file`, delete `file.bak`. `Read` repairs first: deletes a `.tmp`, renames a lone `.bak` back, deletes a `.bak` next to the file. So a crash leaves the old or the new content.
  - **Write-ahead:** every change of a collection's data or lineage is saved before it is made in memory, under the collection's `Sync` lock (`TrySave`, with the resulting entries computed by `Merged`/`Fed`): the master before it replicates, a replica before it acks, a sync before it loads, a take-over before its new segment. If the save fails nothing changes: the master answers StorageFailed, a replica acks 0 (and does not sync), a take-over stays not Ready. Metadata is saved before it is installed (commit: StorageFailed; adoption: not adopted, a later heartbeat retries). Accepted proposals are not saved.
  - Every save rewrites the whole collection file: fine for moderate collections.
  - **Restore** (`Start`): loads the metadata and the stores of its collections (a collection without a file starts empty at version 0), deletes files of collections no longer in it. No store is Ready: masters take over after the startup grace, replicas sync when their master becomes active. A rename saves under the new name and deletes the old file; a removal deletes the file (`CollectionState.Name`/`Removed`, under `Sync`, so a change in flight saves nothing stale).
  - Unreadable files throw `InvalidDataException` at start: the node does not start on corrupt state (delete the file to resync it from the peers).
- **Hostname resolution** happens once, in `MeshHost.RunAsync` before the host is built, and prefers IPv4 so all nodes derive identical addresses and ranks.
- **Ordering:** address family (IPv4 first), then address bytes numerically, then port (`NodeAddress.CompareTo`).
- `MaxMessageSize` (default 16 MiB, kind byte included) guards against reading garbage sizes. Event handlers run on the receive loop, and exceptions they throw are logged and swallowed.
- Dashboard build wiring: `Mycelis.Hosting.csproj` targets `BuildFrontend` (incremental on `front/` sources) and `IncludeFrontend`, which copies `front/dist/mycelis-dashboard/browser/**` to `wwwroot/` in the output and publish folders of every executable that references it. `MeshHost` sets content and web roots to `AppContext.BaseDirectory`.
- **Clients** (`MeshClient`, `IMeshClient`):
  - A client connects to a node's mesh TCP port with the handshake `MYCL`, and no address. The node serves it in `ClientLoopAsync`. Clients are not peers: no Joined event, no heartbeats, no part in the election. `MeshNode.ClientCount` counts them.
  - A request is a frame of a request kind; the answer is the matching response kind. A topology request has an empty body.
  - **Node commands** (`NodeCommand` Stop/Start, `NodeCommandMessages`, `MeshNode.ExecuteCommandAsync`): the client sends a command and a rank; the connected node resolves the rank in its own topology. If the target is itself it applies the command, otherwise it forwards it over the peer connection with a request id and waits up to `ForwardTimeout` (default 2 s) for the ack. Results: Done, Unchanged (already in that state), UnknownNode, Unreachable (target not connected or no ack). Forwarding works to a disabled peer, since the connection stays open.
  - `MeshTopologySnapshot` is the answering node's view: nodes in rank order with state and role. A role is null when unknown or the node is disabled.
  - **Switching away from an inactive node:** `GetTopologyAsync` checks `MeshTopologySnapshot.SourceIsActive`. If the answering node reports itself disabled, the client tries its `Nodes`, then the nodes learned from topologies, and makes the first active one its `ConnectedNode`. If none is active it stays and returns the stale view; the CLI prints a note in both cases. `ChangeCollectionAsync` does the same when the answer is NoController (an inactive node gets no heartbeats, so it can not see the controller), then resends the change once from the new node.
  - **Dashboard of an inactive node:** `ActiveMeshView` (in `Mycelis`) reads the topology from the peers through a `MeshClient` on their mesh ports. `/api/mesh` then takes node states, roles and the controller from that view and sets `viewSource`; counters stay local.
  - **Connection pool** (`MeshConnection`, `NodeConnectionPool`, modelled on FrozenCache's `ConnectorPool`): one pool per node, connections opened on demand, at most `PoolSize` (default 4) in use; more callers wait (a `SemaphoreSlim` of permits plus a queue of idle connections). A connection failure marks the node down: a new generation replaces the old one, its idle connections are closed, waiters are released at once (the generation's token), and in-use connections of the old generation are closed when returned. A timeout or cancellation discards the connection (it may hold unread data) without marking the node down. A down node is reconnected by the watchdog, or by a request that found no other node (at most once per `HealthCheckInterval`; `ConnectAsync` forces it).
  - **Routing in the client:** mesh requests (topology, metadata, collection changes, node commands) go to `ConnectedNode`, else to the known nodes in order (given ones, then learned ones), nodes known to be inactive last; the node that answers becomes `ConnectedNode`. Data requests go straight to the collection's master once an answer has named it (no routing hop); on NotMaster or a failure there they go through `ConnectedNode`, which routes them. A successful collection change clears the learned masters.
  - **Failures:** a request tries each node at most once (nodes not down first, then down ones); a connection failure moves it to the next node, and when all fail it throws `MeshClientException`. A change whose connection broke after it was sent can be applied twice this way (documented on `MeshClient`).
  - **Watchdog** (every `HealthCheckInterval`, default 2 s, `TimeSpan.Zero` turns it off; started by the first request): reconnects down nodes, and sends a topology request on an idle connection of every other pool (never taking a caller's place) to learn whether the node is active and which nodes exist. `ActiveMeshView` uses `PoolSize = 1` and no watchdog.
  - `WireFormat` holds the shared address encoding and `IsConnectionError`.
- **Collection data** (`CollectionStore`, `DataItem`, `DataOperation`, `DataEntry`, `DataMessages`, `MeshNode.Data.cs`: `ApplyAsync`/`FeedAsync`/`PutAsync`/`PutManyAsync`/`DeleteAsync`, `GetOneAsync`/`GetAllAsync`, `GetItem`/`GetEntry`, `GetDataVersion`, `DataStatus`; `MeshNode` takes an optional store factory, default `MemoryCollectionStore`):
  - A change is a list of `DataOperation`s (put an item, or delete a key). The store's base class owns the version: `Apply(operations, version)` needs version = current + 1, checks every operation first (all or nothing), and stores a `DataEntry(key, version, item)` per operation; a delete stores a marker (item null). `Items`/`Count` skip markers; `Entries` includes them; `ChangesSince(v)` returns the entries newer than v; `CatchUp(entries, version)` applies such a delta (skipping entries older than the stored one); `Load(entries, version, baseVersion)` replaces everything. Markers are kept forever (cleanup later). The node serializes every store call (per-collection `Sync` lock), so stores need not be thread-safe.
  - **Feed** (`DataChange` with `DataChangeKind` Apply/Feed on the wire; `BeginFeed(version)` → `CollectionFeed.Add`… → `Commit`): the store builds the new content aside (`CreateFeed`), outside the `Sync` lock, and `Commit` swaps it in under the lock (`SwitchCore`); a feed not committed (disposed) changes nothing. Every item gets the feed's version and the markers are dropped. `BaseVersion` = the version of the last feed: the store can answer `ChangesSince(v)` only when `HasChangesSince(v)` (base ≤ v ≤ version), else a sync sends `Full`; snapshots carry the base. A feed holds puts only, may be empty (empties the collection), and needs distinct keys (`CanFeed`, else InvalidItem). A feed with exactly the current content returns `Unchanged` with no new version. A replica applies a feed whenever its version is newer than its own (it may jump versions) and the lineage is a prefix.
  - **One frame per operation and hop:** the master applies the whole list as one change and replicates it in one frame per peer; each replica answers with one ack frame (kind 30). `GetOneAsync`/`GetAllAsync` (`DataQuery`) are answered by the master in one frame (entries with their versions). Anything that would not fit `MaxMessageSize` (the replicate frame, a query answer, a sync answer) is refused with TooLarge instead of being split; the client refuses a request over its own limit with ArgumentException. `PeerCounters.FramesSent(kind)` / `MeshNode.FramesSent` count frames per kind, and a test checks the counts.
  - **Change:** the connected node routes to `Metadata.MasterOf` (forward/ack like the other routed requests). The master (active, master in its own metadata, and `Ready`) applies at version + 1 under the collection's `Writes` semaphore, sends the change (kind 22, with its lineage) to its active peers while still holding it, so peers get the changes in order, then waits up to `ForwardTimeout` for the first replica ack that applied it. **Group commit** (`PendingChange`, `CollectionState.Queue`, `CommitGroupAsync`): puts and deletes queue on the master, and whoever gets `Writes` commits everything queued (in order, up to an estimated `MaxMessageSize` − 64 KiB) as one change: one version, one replicate frame, one ack; each request is still checked alone (store, then product, against the content before the group) and answered alone, requests committed together share a version, and a group that still does not fit sends its first request alone and puts the rest back. A waiter cancelled while queued is removed; once taken it gets the group's answer, and a group's replication ignores callers' cancellation. A feed runs alone (`FeedAsMasterAsync`). Statuses: Done, UnknownCollection, InvalidItem (store refused an item, or an empty batch: the test store needs a key), NotMaster, Unreachable, TooLarge, NotReplicated (applied on the master but no replica confirmed it, also when it has no active peer: the caller learns the change may be lost), StorageFailed (the master could not save it: nothing changed).
  - **Lineage** (`LineageSegment(Master, Start)`, `MeshNode.IsPrefix`): each node keeps per collection the masters its data came from and the first version each wrote. Data (v, L) is a prefix of (v', L') when L is a prefix of L' and v does not pass the end of its last segment in L'. This detects divergence: an old master's change nobody received sits past the end of its segment.
  - **Replica:** applies a change only if it comes from the collection's master per local metadata, makes the next version, and its data is a prefix of the master's; it acks 1 (also for a change it already holds), else acks 0 and syncs. **Sync** (kind 23 → 24) sends version + lineage; the answer is `Changes` (`ChangesSince`) when the requester's data is a prefix, `Full` (every entry, markers included) otherwise, or `TooLarge`. A master never loads a sync answer except during its own take-over. A sync asked for while one is running runs again after it.
  - **Take-over (no serving before catch-up):** a node that becomes master (`ReconcileStores`), or is master after `Activate`, is not `Ready`. `TakeOverAsync`, holding `Writes`, asks every active peer for its content (kinds 16/17); if one does not answer it stays not Ready. It syncs from the most advanced one if that is ahead, then appends `(self, version + 1)` to its lineage and becomes Ready. It runs at once, on demand before a change or read, and is retried every heartbeat cycle, but not during the startup grace (a peer not heard from yet may hold newer data). Once Ready it sends a version notice to its active peers, so replicas catch up (and adopt the new lineage segment) without waiting for a change. Reads also need `Ready` and take `Writes`; a replica's own copy (`GetItem`) can be behind.
  - A store created for a collection added in the metadata step just applied starts at version 0 with lineage `[(master, 1)]` and the master Ready, without a sync; a store created after skipped versions syncs (or takes over).
  - Catch-up triggers: a new store syncs from the master; a master change syncs from the new master; when a peer becomes active in our view we sync the collections it masters and, if Ready, send it a version notice (kind 25) for the ones we master; a notice makes the receiver sync if it is behind or its last lineage segment is another master's. Stores follow metadata in `ReconcileStores` (create, drop, a one-step rename moves the store).
  - **Limits:** a change answered NotReplicated is lost if the master goes down before any replica gets it; an old master that returns with such changes loads the new master's full copy (its version can go down). A sync answer is one frame, so catching up more than `MaxMessageSize` of entries is not possible yet (paging later). Delete markers are never cleaned up.
- **Product hooks** (`MeshProduct`, `ProductRequest`/`ProductReply`/`ProductResult`/`ProductStatus`, `MeshNode`'s `product` argument; a product is the layer above the abstract mesh, e.g. the configuration store):
  - `ValidateChange(node, collection, change)` runs on the master, after the store's own checks and before the Unchanged check (per request, against the content before its group commit), under `Writes` (one change of the collection at a time) but outside `Sync`; a non-null reason makes the change `Rejected` (status 9) with `DataChangeResult.Message` (carried on the wire after the address/version, cut to 4096 chars), and nothing changes. An exception rejects too. Replicas never validate.
  - `HandleRequestAsync(node, request, ct)` answers `MeshNode.RequestAsync` / `MeshClient.RequestAsync(collection, operation, body)`: routed to the master of the collection like a read (kinds 31-34, forward/ack with ids), needs `Ready` (`EnsureReadyAsync`), runs without the collection's locks. Body formats are the product's. Statuses: Done, UnknownCollection, NotMaster, Unreachable, TooLarge (answer over `MaxMessageSize`), UnknownOperation (also without a product), Failed (body = UTF-8 reason; an exception's message). `ProductResult.Version` = the collection's version on the master when handled.
  - Hooks read data locally: `MeshNode.GetItems`/`GetEntry`/`GetItem`/`GetDataVersion`, or `GetSnapshot` (version and items read together) (latest for the master's own collection; other collections are this node's replicas, possibly behind).
  - The client learns the master from product answers too and sends the next request straight there.
- **Per-node metadata on the dashboard:** `MeshNode.ReadAllContentAsync` reads every peer's own metadata and data status (version, item count per collection) over the peer connection (kinds 16/17, which a disabled or inactive peer also answers; the answer is read, never adopted). `/api/mesh` gives each node its version and `collections` with master, `dataVersion` and `itemCount` (null if it did not answer in 1 s), and the dashboard shows one card per node, marked "behind" below the highest version. An inactive node gets no pushes and stays behind until it is activated.
- API: `GET /api/health`, `GET /api/mesh` (DTOs and `MonitoringJsonContext` in `MonitoringApi.cs`). The SPA fallback serves `index.html`.

# Cache index experiment (`Mycelis.Index`)

Groundwork for the cache product (objects = long keys + opaque bytes in memory-mapped files, indexes in memory, transactions, feeds). Not wired to the mesh yet.

- **Snapshots, one writer:** a `CollectionView` is one version (one `BTree` per key, key 0 unique, plus a `DocTable`); readers take `IndexedCollection.Read()`, a `ReadLease` (struct, dispose it, do not use the view after), and no lock. `Begin()` gives the single `CollectionTransaction` (`Put` = insert or update by key 0, `Delete`), `Commit` publishes a new view atomically; `Feed` replaces everything (sort + bottom-up build, indexes in parallel).
- **Copy-on-write by epoch:** every writer has a new epoch (`BTree.NextEpoch`); a node or block carrying it is changed in place, any other is copied first (the path to the root), so a transaction copies a node once however many changes it makes, and a published node does not change while a reader may see it.
- **Node reuse** (`Reclamation.cs`: `NodePool`, `ReaderSlots`, `ReadLease`; `IndexedCollection.Pool` gives `PoolStats`): the published nodes and blocks a transaction replaces go to a list retired with its version R at commit (published first with a full fence); `Begin` returns to the pool every batch with R ≤ the oldest version a lease announces, and writers take copies and new nodes from the pool (`CopyFrom`), so steady writes allocate almost nothing. Nodes a writer made and dropped itself go back at once; an abandoned transaction discards its list; a feed does not recycle the old trees. A lease claims a padded slot by CAS, announces the version, then re-reads the current view until both match (Dekker with the writer's publish-then-scan). `Current` (internal) is the unleased view: tests and single-threaded code only. A mutation that reclaims ignoring readers fails the lease and concurrency tests.
- **`BTree`:** entries (key, doc) ordered by key then doc, so duplicates of a secondary key are neighbours. One object per node, arrays inline (`[InlineArray]`, `Node.MaxCapacity` = 64, one slot of slack for an insert before a split). Separators are lower bounds (a delete does not update them), so range walks may continue into the next children (`Walk`). Deletes merge a child below a quarter full with a neighbour when both fit in three quarters; no borrowing.
- **`DocTable`:** document number → keys and location (`DocLocation`: segment, offset, length, version), a radix tree of 64-way inner blocks over 32-document chunks (one `long[]` of records each). Removed documents keep their number until a compaction.
- **Findings (20M items, 3 keys, results in the benchmark's `results/`):** memory 94 bytes/item (frozen sorted arrays 60, FrozenCache's layout 100); one-thread primary lookup ~0.65 µs (sorted arrays 0.36, Dictionary 0.17), equal at 24 threads; a secondary lookup is ~4× slower than sorted arrays (each result reads the doc table, ~85 ns against ~25 ns for a flat array). Before node reuse, writes allocated 2.5–25 KB per item (workstation GC: ~200–350 gen1 collections in 10 s, read p99.9 3–7 ms under a writer). With reuse (`*-node-reuse-*` results): ~99.9 % of copies come from the pool, 10–130 bytes per item in transactions of 10+ (~1 KB per transaction: writers and view), writes 200–850 K items/s; 22 readers keep p99.9 ~0.35 ms with or without a 66 K items/s writer, with 0–4 GC pauses in 10 s (Server GC: none; workstation GC: a gen0 pause still takes ~30 ms with the 3 GB heap, so it is the max latency). A lease costs ~12 ns.
- A lease held long stops node reuse (the writer falls back to allocating, the retired batches wait): hold one for one request only. In benchmarks, keep views out of the long-running top-level code (the JIT may keep its locals and temporaries alive to the end).

## Minimal cache product (`Mycelis.Cache`)

For the end-to-end comparison with Redis; not the final design (no memory-mapped files, no transactions API, no query language).

- **`CacheStore`** (a `CollectionStore`, created by `CacheProduct.CreateStore`, the node's store factory): items have `KeyCount` long keys in `DataItem.Indexes` (key 0 unique) and the mesh key must be key 0 in canonical invariant decimal (`KeyOf`, `CanPut`). Indexes in an `IndexedCollection`, values appended to a `ValueLog` (64 MiB `byte[]` segments, never overwritten: the stand-in for memory-mapped files; replaced values stay until a feed or full copy builds a new log). Each mesh change = one index transaction, begun by the first `SetCore` and committed in `OnChanged`; `Load` (after `ClearCore`) and a feed build a new index and log (`Generation`, swapped atomically). Delete markers in a dictionary by key 0. `Items`/`Entries`/`ChangesSince` are built from the view (scan of the doc table).
- **Reads bypass the node's lock:** `CacheStore.Read()` gives a `CacheRead` (a read lease plus the log), safe on any thread. The product reaches its store with `MeshNode.GetStore` (added for products with their own store; the node still calls the store under its lock).
- **`CacheProduct`** operations (on the master, see its doc comment for the wire format): `get` (several key-0 values at once) and `query` (key index, inclusive range, limit). Puts and deletes are ordinary mesh changes. **`CacheClient`** wraps an `IMeshClient` (`EnsureCollectionAsync`, `PutAsync`/`PutManyAsync`, `DeleteAsync`, `GetAsync`/`GetManyAsync`, `QueryAsync`; failures throw `CacheException`).
- **First local results** (3 nodes and the client on one 24-thread PC, 1M items of 100–300 bytes, 64 in flight): load ~300 K items/s (batches of 1000), get 300–500 K/s (p50 ~0.1 ms), query by customer ~67 K/s (76 items per answer), put ~20 K/s (p50 ~3 ms). Before group commit, puts were bound by one change per replica round trip (~19 K/s, p50 3.4 ms); with it, ~113 K/s (p50 0.5 ms) and the 90/10 mix 380 K/s. Against Redis 8 in WSL2 on the same PC (`results/`): Mycelis gets ~2× and queries ~7.5× faster (Redis: SMEMBERS + MGET), the mix ~2.4× faster, puts ~1.5× slower (Redis does not replicate), memory ~1.5× per copy.

# Configuration store (`Mycelis.Config`)

The first product: each collection is a JSON document (one per file in git), whose values can reference other collections.

- **Items:** one item per top-level property: key = property name, value = the property's JSON in compact UTF-8, `Indexes[0]` = its position in the document. `ConfigDocument.Split` (root must be an object; duplicate names refused at every level; references checked) and `Join` (indented, in index order, then version, then key; items without an index last). Writers use relaxed escaping, so non-ASCII text stays readable.
- **Import/export are raw:** `ConfigClient.ImportAsync` feeds the whole document (one new version, `Unchanged` if identical; on UnknownCollection it adds the collection and retries while the master takes it over), `ExportAsync` joins the items as is, references kept, no versions or markers. `SetAsync` puts one key, keeping its position (`ConfigDocument.ParseValue`: valid JSON as is, other text as a JSON string unless it looks like broken JSON: starts with `{` (but not `{{`), `[` or `"`).
- **References** (`ReferencePath`, `ConfigTemplate`): `{{ collection.key.sub[0] }}` Jinja-style, `['name with spaces']` for any segment; a path needs at least a collection and a key. A string that is exactly one reference takes the referenced value with its type; otherwise each reference is interpolated as text (string as is, null as empty, anything else as compact JSON). References inside referenced values resolve too.
- **Resolve on demand, on the server:** `ConfigProduct` handles the product operation `resolve` (body empty = whole document, else a key) on the collection's master, from local snapshots (`ConfigResolver`, one snapshot per collection, cycle detection). The answer is the resolved JSON plus the version of every collection used; any problem (missing collection/key/path, cycle) answers Failed with every error, one per line. Referenced collections are read from the master's replicas, which can be slightly behind.
- **Versions for polling:** the product operation `versions` (`ConfigClient.VersionsAsync`) answers the version of the collection and of every collection its references reach, transitively, from all the values of those collections (`ConfigResolver.DependencyVersions`: a superset of what a resolution reads, no resolution); missing collections are left out.
- **Validation:** `ConfigProduct.ValidateChange` rejects (status Rejected with `'key': reason`) a value that is not valid JSON, has duplicate names or bad references, or an item with more than one index.
- **.NET configuration provider** (`Mycelis.Extensions.Configuration`: `builder.AddMycelis(...)`, `MycelisConfigurationOptions`, `MycelisConfigurationProvider`):
  - Reads `Collections` in order (later ones override keys), each resolved on its master, and flattens them like the JSON file provider (`JsonConfigurationFlattener`; a test compares both: JSON null → null, empty object → null, empty array → ""). Keys that differ only by case in one document fail the load (configuration keys ignore case).
  - Options in code or from a section (`AddMycelis(section)` / `Bind`: `Endpoints` and `Collections` as arrays or comma-separated, `Optional`, `LoadTimeout`, `ReloadInterval`, `CacheFile`); the usual bootstrap builds the local sources first and passes their `Mycelis` section.
  - `Load` blocks (sync over async, on the thread pool) up to `LoadTimeout`: per collection `versions` then `resolve`. On failure: `OnLoadError`, then the cache file if it holds exactly these collections (`Origin = Cache`), else no keys if `Optional` (`Origin = None`), else `MycelisConfigurationException`. On Windows a refused localhost connection takes about 2 s per node, so with several dead endpoints the timeout is reached before the cache is used.
  - Reload: every `ReloadInterval` (`CheckAsync`) compares the `versions` answers with those of the last load; on a difference it resolves again and calls `OnReload` only if a value changed. From the cache or no keys, it resolves at every check until the store answers. Failures keep the current values.
  - The cache (last successful load, resolved values in clear text) is written as `.tmp` then moved over. The provider owns a `MeshClient` (one connection per node, no watchdog) unless `Client` is given; `Dispose` (the configuration root's) stops the timer.
