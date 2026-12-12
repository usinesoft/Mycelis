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

Local 3-node mesh, from the repo root (builds, starts nodes on TCP 6100-6102 / HTTP 5100-5102, shows live status, Ctrl+C stops all; logs in `.mesh-logs/`). Options: `-NoBuild`, `-SkipFrontend`, `-Open`:

```powershell
./scripts/run-mesh.ps1
```

Or a single node by hand:

```bash
dotnet run --project src/Mycelis -- --Urls=http://localhost:5101 --Mesh:Port=6101
```

Front end (from `front/`): `npm start` (ng serve, proxies `/api` to `localhost:5100` via `proxy.conf.json`), `npx ng test --watch=false` (Vitest).

Environment notes:
- Angular is pinned to 21 because the local Node (22.13) is below Angular 22's minimum (22.22).
- AOT publish on Windows needs the VS C++ tools, and `vswhere.exe` (`%ProgramFiles(x86)%\Microsoft Visual Studio\Installer`) on PATH. Git Bash drops `ProgramFiles(x86)`, so the native link fails there.
- `Mycelis.csproj` downgrades NU1903 to a warning: SDK 10.0.402 bundles ILCompiler 10.0.13 (CVE-2026-111497). Remove that once the SDK is updated. Pinning a newer `Microsoft.DotNet.ILCompiler` package does not work with this SDK.

# Code conventions

- `TreatWarningsAsErrors` everywhere; central package versions in `back/Directory.Packages.props`.
- Tests: NUnit 5 on Microsoft.Testing.Platform (`EnableNUnitRunner`, test project is an Exe). Constraint model only (`Assert.That`), `Assert.EnterMultipleScope()`, `[CancelAfter]` + `CancellationToken` parameter for timeouts. NUnit.Analyzers is on.
- Mesh tests use real loopback sockets via `TestMesh` (free ports, nodes indexed by rank, per-node inbox).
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
  - `Mycelis` — the executable (web API host + TCP BackgroundService); serves the dashboard
- `front/` — Angular dashboard, built as part of the backend build and served as static files at `/`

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

Provision an event for nodes joining and leaving the mesh. The reconnect policy is deferred and will be specified later.

All nodes share a **metadata**. For now it only contains a version, initialized at 0, which does not change yet.

Every node sends a **heartbeat** to every other node every N seconds (`HeartbeatInterval`, default 1 s). A heartbeat contains the network parameters (sender IP and port) and the metadata version. If a node misses 3 heartbeats (`MissedHeartbeatsBeforeDisabled`) it is **disabled**: this is only a status seen by the other nodes, and the connection stays open. When its heartbeats arrive again it is **active** again. Nodes do not send heartbeats to a node they consider disabled.

**Controller election.** The lowest-rank node among those with the highest metadata version is the **Controller**, and there is only one controller at a time. At each heartbeat cycle every node checks whether the mesh changed. A node that finds itself in position to be controller promotes itself to **ControllerCandidate**. A controller (or candidate) no longer in that position becomes a **Slave**. The role (Slave, ControllerCandidate, Controller, HomeAlone) is sent with every heartbeat, and each node stores its peers' roles. A candidate promotes itself to Controller once it has received a Slave role from all active nodes. A single node can not be a controller: a node with no active peers is in the special role **HomeAlone**.

## Level 0 implementation decisions

These are not obvious from the spec above. Keep them unless the spec changes.

- **One bidirectional TCP connection per pair**, opened by the lower-rank node. The accepting (higher-rank) side sends over that same connection; it never dials back.
- **Handshake:** the connecting side's first frame is `"MYC0"` + its listening address as UTF-8 `ip:port` (`Handshake.cs`). The accepting side needs it because the remote port of an accepted socket is ephemeral. Connections from addresses not in the inventory are rejected.
- **Joined/Left** = a connection with that node was established or closed (`MeshNode.NodeJoined`/`NodeLeft`). If a second connection arrives for the same peer, the newer one replaces the older one silently, with no Left/Joined events.
- **Retry:** the connect loop tries missing higher-rank peers every `ConnectRetryInterval`. This handles startup order. It is not the deferred reconnect policy.
- **Message kind byte:** after the handshake, the first byte of every frame payload is a `MessageKind` (0 = data, 1 = heartbeat). `MessageReceived` delivers only data, without that byte. Message and byte counters cover data only; heartbeats have their own counters.
- **Heartbeat wire format** (`HeartbeatMessage`): address length (4 or 16), address bytes, port (uint16 LE), metadata version (int64 LE), role (1 byte). A heartbeat whose sender differs from the connection's peer is ignored.
- **Active/Disabled** (`HeartbeatMonitor`, `MeshNode.NodeStateChanged`, `GetState`): a peer never heard from is Disabled. Disabled means more than `interval × missed` elapsed since its last heartbeat. Sending and the missed-heartbeat check run in the same loop (send first, then check), so a stalled node does not disable its peers before announcing itself.
- **Avoiding mutual silence** (needed because disabled peers get no heartbeats): both sides send an immediate heartbeat on every new connection, and a node replies at once to a peer it re-activates. Without these, two nodes that disabled each other would stay disabled forever.
- **Election details** (`ControllerElection`, `MeshNode.UpdateRole`, `Role`, `Controller`, `RoleChanged`):
  - HomeAlone is the initial role and wins over every other rule: with no Active peers a node is always "in position" with trivially all-slave peers, so without it a lone node would make itself controller. A peer that is still HomeAlone holds up a candidate until it sees the others and becomes Slave.
  - The enum is `NodeRole`, because `NodeStatus` is the monitoring snapshot and `NodeState` is Active/Disabled.
  - Contenders are the node itself plus its Active peers; a peer's version and role come from its last heartbeat. Peer roles are stored per peer in `HeartbeatMonitor`, not in `MeshTopology`, which stays immutable.
  - One transition per cycle, and a role change triggers an immediate heartbeat to Active peers.
  - Each cycle runs: send heartbeats → check for missed heartbeats → election step.
  - "Not in position" demotes a candidate as well as a controller.
- **Election startup grace:** for the first `interval × missed` after `Start`, a node keeps its role (HomeAlone) until it has heard from every known peer. This avoids needless churn, such as nodes 1 and 2 electing 1 before node 0 is heard from.
- **Limits of "one controller":** a frozen or partitioned controller keeps its role in its own view while the others elect a new one. The conflict resolves once heartbeats flow again, because the old controller sees it is no longer in position and steps down.
- `MeshNode.IsPaused` (internal) is a test hook for a frozen process: it sends no heartbeats and runs no missed-heartbeat check. `MeshNode` accepts a `TimeProvider`; `HeartbeatMonitor` is unit-tested with `FakeTimeProvider`.
- **Hostname resolution** happens once, in `Program.cs` before the host is built, and prefers IPv4 so all nodes derive identical addresses and ranks.
- **Ordering:** address family (IPv4 first), then address bytes numerically, then port (`NodeAddress.CompareTo`).
- `MaxMessageSize` (default 16 MiB, kind byte included) guards against reading garbage sizes. Event handlers run on the receive loop, and exceptions they throw are logged and swallowed.
- Dashboard build wiring: `Mycelis.csproj` targets `BuildFrontend` (incremental on `front/` sources) and `IncludeFrontend`, which copies `front/dist/mycelis-dashboard/browser/**` to `wwwroot/` in the output and publish folders. `Program.cs` sets content and web roots to `AppContext.BaseDirectory`.
- API: `GET /api/health`, `GET /api/mesh` (DTOs and `MonitoringJsonContext` in `MonitoringApi.cs`). The SPA fallback serves `index.html`.
