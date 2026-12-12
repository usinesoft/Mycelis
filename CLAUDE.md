# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

> **Repository state:** design spec only, no code yet. Once the solution exists, add build/run/test commands here (including how to run a single test and how the Angular build is wired into the backend build).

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

Provision an event for nodes joining and leaving the mesh. Failure detection (heartbeat/timeout) and reconnect policy are deferred: they will be specified later.
