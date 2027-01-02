# Mycelis

Mycelis is a small distributed platform for .NET 10. A few nodes form a **mesh**: they connect to each other, elect a controller, replicate data and survive the loss of a minority of nodes. Products are built on top of the mesh. There are two today:

- a **configuration store**: JSON documents that can reference each other, edited from a web application and read by .NET applications, which reload when a value changes;
- a **cache**: objects with several long keys, indexed in memory and queryable by range.

Each node is one self-contained executable (Native AOT, Windows and Linux). It comes with a web dashboard and a console client.

## Download

Every [GitHub release](../../releases) has archives for `win-x64` and `linux-x64`:

| Archive | What it is |
|---|---|
| `mycelis-config-server` | a node of the configuration store |
| `mycelis-config` | the configuration store's console client |
| `mycelis-config-app` | the configuration web application |
| `mycelis-cache-server` | a node of the cache |
| `mycelis-cache` | the cache's console client |
| `mycelis-server`, `mycelis-cli` | the plain mesh, without a product, and its client |

The NuGet packages are attached to the release too: `Mycelis.Mesh`, `Mycelis.Config`, `Mycelis.Extensions.Configuration`, `Mycelis.Cache` and `Mycelis.Index`.

To build from source you need the .NET 10 SDK, plus Node.js for the dashboard: `dotnet build back/Mycelis.slnx`.

---

## The mesh

A mesh is a fixed list of nodes, the same in every node's `appsettings.json`:

```json
"Mesh": {
  "Port": 6100,
  "Nodes": [
    { "Host": "server1", "Port": 6100 },
    { "Host": "server2", "Port": 6100 },
    { "Host": "server3", "Port": 6100 }
  ]
}
```

Start one executable per node. The nodes connect, exchange heartbeats and elect a **controller**. The controller needs a majority of the nodes, so 3 nodes survive the loss of 1, and 5 nodes the loss of 2. A lone node serves nothing.

Data lives in **collections**. Each collection has one **master** node, which applies the changes and replicates them. A change is confirmed only once another node holds it too. Masters are spread evenly over the nodes. When a node goes down, its collections move to nodes that hold the same data. When it comes back, it catches up with what it missed and gets collections back. Every node saves its data under `Mesh:DataDirectory`, so a node or the whole mesh can restart without losing anything.

A collection name can also say how the collection is kept:

- `#name`: a **secret** collection. Values are encrypted on every node, on disk and on the wire. It needs TLS.
- `@name`: a **transient** collection. It is replicated, but never written to disk, so it comes back empty after a restart of the whole mesh.

Clients connect to any node. Requests are routed to the right master, and a client fails over to another node by itself. A client can give its datacenter and rack (`--datacenter`, `--rack`) to prefer a nearby node.

**Security.** Set `Mesh:Tls` to a PFX file, the same on every node, to encrypt all traffic. Nodes accept only peers that present that certificate. Access is open until you create the first identity, which must be an admin:

```
> access add admin admin          # prints a myc_... token once: keep it
```

Identities are Read, Write or Admin. Clients give their token with `--token=` or in the `MYCELIS_TOKEN` environment variable. If the admin token is lost, restart one node with `--Mesh:OpenAccess=true`, renew the token, then restart that node without the option.

**Monitoring.** Each node serves a dashboard at its HTTP URL (`http://localhost:5100` by default). It shows the nodes, their roles, their connections and every collection's version on every node. JSON is available at `/api/mesh` and `/api/health`.

---

## The configuration store

Each collection is one JSON document, typically one file in git. Values can use other documents:

```json
// common
{ "Environment": "production", "Database": { "Host": "db1.internal", "Port": 5432 } }

// orders-service
{
  "Greeting": "Hello from {{ common.Environment }}",
  "ConnectionString": "Host={{ common.Database.Host }};Port={{ common.Database.Port }}",
  "Database": "{{ common.Database }}"
}
```

When a string is exactly one reference, it takes the referenced value, with its type: `Database` above becomes the whole object. Otherwise, each reference is inserted as text. References are resolved by the server, and references inside referenced values resolve too. A missing key or a cycle is an error that names the path. Changes that would break a document are refused: invalid JSON, duplicate names, or a malformed reference.

### Run it

Start three `mycelis-config-server` nodes with the same node list (see the mesh section). Then use the console client:

```
mycelis-config server1:6100 server2:6100 server3:6100
> import common common.json          # creates the collection if needed
> set common Environment staging     # change one value
> resolve orders-service             # the document with every reference resolved
> export orders-service
> import-all ./config --dry-run      # a whole folder: one <collection>.json per collection
> import-all ./config --delete       # also remove the collections that have no file
> export-all ./config
```

`export-all` and `import-all` make a git working tree the source of truth. An export leaves unchanged files untouched, so `git diff` shows only real changes. An import checks every file before it changes anything.

### The web application

`mycelis-config-app` is a web server with its own UI, for editing the stores of several environments. List the environments in its `appsettings.json`:

```json
"ConfigApp": {
  "Environments": [
    { "Name": "dev",  "Endpoints": [ "dev1:6100", "dev2:6100", "dev3:6100" ] },
    { "Name": "prod", "Endpoints": [ "prod1:6100", "prod2:6100", "prod3:6100" ], "UseTls": true }
  ]
}
```

Open `http://localhost:5200`. Each person signs in to each environment with their own token from that mesh's access list, so a person can be Admin in dev and Read in prod. The mesh checks every request. The application stores no token: tokens stay in an encrypted cookie. Set `ConfigApp__SessionKey` (32 random bytes, base64) so that sign-ins survive a restart. Serve it over HTTPS beyond localhost.

In the application you can:

- edit a document as JSON, or value by value;
- see it resolved;
- export or import a whole folder.

If someone else saved the document since you opened it, saving is refused: no change is silently overwritten.

### Read it from .NET

Add the package `Mycelis.Extensions.Configuration`:

```csharp
builder.Configuration.AddMycelis(builder.Configuration.GetSection("Mycelis"));
```

```json
"Mycelis": {
  "Endpoints": [ "server1:6100", "server2:6100", "server3:6100" ],
  "Collections": [ "common", "orders-service" ],
  "ReloadInterval": "00:00:10",
  "CacheFile": "mycelis-cache.json"
}
```

The documents are read in order: a later one overrides the keys of an earlier one. They are flattened exactly like `appsettings.json`, so `IConfiguration`, `IOptions<T>` and binding work as usual. The provider checks for changes every `ReloadInterval` and raises the usual reload token when a value changes.

If the store cannot be reached at start, the application uses the last values it loaded (`CacheFile`). With `Optional: true` it starts with no values instead. It never writes a cache file that would contain secrets unless you set `CacheSecrets`.

Give the provider a read-only token in the `Mycelis__Token` environment variable. [`back/samples/Mycelis.Config.Sample`](back/samples/Mycelis.Config.Sample) is a complete console application that prints its values each time they change.

---

## The cache

The cache stores objects (any bytes, typically JSON) with up to 64 keys, each a `long`. Key 0 is the unique id. The other keys are indexed too, and can be queried by range:

```
customer=42
date=[20250101..20251231]
customer=42 date=[20250101..)
total>=100000
```

The indexes are in memory. The values are in memory-mapped files, so memory holds the indexes and the operating system caches the values. Every change is replicated like any mesh change. Reads can be served by replicas, to spread the load.

### Run it

Start three `mycelis-cache-server` nodes (same mesh settings, plus `--Cache:Keys=N`: the default key count of new collections). Then try the console client, which has test data built in:

```
mycelis-cache server1:6100 server2:6100 server3:6100
> mock customers 100000                 # generate and load test customers
> mock invoices 1000000 --customers 100000
> show invoices customer=42 date=[20250101..)
> query invoices customer=42 --seconds 10   # a small benchmark
```

### Use it from .NET

Add the package `Mycelis.Cache`. Describe the type and its keys once:

```csharp
public sealed record Invoice(long Id, long CustomerId, int Date, long TotalCents, /* ... */);

[JsonSerializable(typeof(Invoice))]
internal sealed partial class AppJson : JsonSerializerContext;

var schema = CacheSchema.Json(AppJson.Default.Invoice,
    ("id", i => i.Id), ("customer", i => i.CustomerId), ("date", i => i.Date), ("total", i => i.TotalCents));

var mesh = new MeshClient([NodeAddress.Parse("server1:6100"), NodeAddress.Parse("server2:6100")],
    new MeshClientOptions { Token = token });
var invoices = new CacheCollection<Invoice>(new CacheClient(mesh, readFromReplicas: true), "invoices", schema);
await invoices.EnsureCreatedAsync();
```

Then use it:

```csharp
await invoices.PutAsync(invoice);                          // insert or replace, by id
await invoices.PutManyAsync(batch);                        // one change: all or nothing
await invoices.FeedAsync(allInvoices);                     // replace the whole content at once

Invoice? one = await invoices.GetAsync(1234);
var recent = await invoices.QueryAsync("customer=42 date=[20250101..)", limit: 100);
await foreach (var i in invoices.StreamAsync("total>=100000"))   // any number, page by page
    Process(i);

await invoices.DeleteAsync(1234);
```

A **feed** builds the new content aside and switches it in at once. Readers see the old content or the new one, never a mix. This suits a cache that is reloaded from a database every night.

**Optimistic concurrency.** `GetVersionedAsync` returns an item with its version. A put or delete can require that version, and throws `CacheConflictException` when someone changed the item in between. A batch with versions is a small transaction: all or nothing.

With `readFromReplicas: true`, a client always sees its own changes, but may miss another client's latest change for a moment.

### Performance

Measured with 3 nodes on one machine (the numbers depend a lot on the hardware):

- hundreds of thousands of gets per second;
- about 100K puts per second;
- range queries several times faster than Redis with sets;
- a streamed feed of 20 million items in about a minute;
- a node that lost its disk gets a full copy of 20 million items back in about 20 seconds.

The details and the comparisons with Redis and FrozenCache are in [`back/benchmarks/Mycelis.Cache.Benchmark/results`](back/benchmarks/Mycelis.Cache.Benchmark/results).

Collections whose name starts with `@` keep their values in memory only: this is useful for sessions or data that is cheap to rebuild.

---

## For contributors

[`CLAUDE.md`](CLAUDE.md) documents the commands, the layout and every design decision in detail. `dotnet test --solution back/Mycelis.slnx` runs the tests, and `./scripts/run-mesh.ps1` starts a local mesh (`-Config` for the configuration store).
