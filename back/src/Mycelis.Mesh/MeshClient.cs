using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mycelis.Mesh;

public sealed class MeshClientOptions
{
    /// <summary>Time allowed for a TCP connect plus handshake to one node.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Connect with TLS: required by a mesh that uses it (<see cref="MeshOptions.Tls"/>; a node refuses a client without
    /// it), refused by one that does not. The nodes' certificate is not checked: the traffic is encrypted, but the
    /// client does not prove which mesh it reached.
    /// </summary>
    public bool UseTls { get; set; }

    /// <summary>
    /// The client's token in a mesh with an access list (<see cref="MeshAccess"/>), sent when it connects; null: none
    /// (enough for a mesh without one, and for the topology). Without <see cref="UseTls"/> it travels in clear.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>Time allowed for a node to answer a request.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Largest response accepted, in bytes.</summary>
    public uint MaxMessageSize { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// Largest page of a streamed feed, in bytes (at most <see cref="MaxMessageSize"/> less 64 KiB): a feed that does
    /// not fit in one page goes in pages of about this size, one request each.
    /// </summary>
    public int FeedPageSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// Time allowed for the master to take one page of a streamed feed, instead of <see cref="RequestTimeout"/>: the last
    /// page builds the new content's indexes on every node, which takes seconds for millions of items.
    /// </summary>
    public TimeSpan FeedTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Most connections open to one node. Each carries any number of requests at once (answers are matched by id):
    /// a request takes the least busy connection, and a new one is opened only while all are busy.
    /// </summary>
    public int PoolSize { get; set; } = 4;

    /// <summary>
    /// Whether a caller resumes on the connection's read loop when its answer comes, instead of on the thread pool. The
    /// answers that came together are handed over one after the other (for at most 50 µs, then the rest go to the
    /// thread pool), and the requests their callers send meanwhile on that connection go out together: no thread-pool
    /// hop per answer and fewer writes, so less CPU per request. The caller's code then runs on the read loop until
    /// its next await: it must not block there (no <c>.Result</c> or <c>Wait()</c> on another request, which would
    /// hold that connection's answers until the request times out). Timeouts, cancellations and failures always resume
    /// callers on the thread pool.
    /// </summary>
    public bool InlineCompletions { get; set; } = true;

    /// <summary>
    /// How often the watchdog checks the nodes: it reconnects a node marked down, and asks through an open connection of every
    /// other node for its topology, to learn whether that node is active and which other nodes exist.
    /// <see cref="TimeSpan.Zero"/> turns the watchdog off (down nodes are then retried only by requests).
    /// </summary>
    public TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The client's datacenter (optional). The client prefers a node in the same datacenter, then (see <see cref="Rack"/>)
    /// in the same rack, and moves to such a node as soon as it learns of one that is active.
    /// </summary>
    public string? Datacenter { get; set; }

    /// <summary>The client's rack (optional): after the datacenter, the client prefers a node in this rack.</summary>
    public string? Rack { get; set; }
}

/// <summary>Raised when no node can be reached, or a request fails on every attempt.</summary>
public class MeshClientException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>Access to a mesh from outside: what <see cref="MeshClient"/> offers.</summary>
public interface IMeshClient
{
    /// <summary>Nodes the client may connect to, in order of preference.</summary>
    IReadOnlyList<NodeAddress> Nodes { get; }

    /// <summary>Where the client would like its node to run (<see cref="MeshClientOptions.Datacenter"/>, <see cref="MeshClientOptions.Rack"/>).</summary>
    NodeLocation Location => NodeLocation.None;

    /// <summary>
    /// The node that answers the client's mesh requests (topology, metadata, collection changes, node commands) and
    /// routes its data requests, or null before the first request. Data requests go straight to the collection's master
    /// when the client knows it.
    /// </summary>
    NodeAddress? ConnectedNode { get; }

    /// <summary>Connects to the first available node of <see cref="Nodes"/>.</summary>
    /// <exception cref="MeshClientException">No node is available.</exception>
    Task<NodeAddress> ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the topology as seen by the connected node, connecting first if needed. If that node is inactive, the
    /// client switches to the first active node, trying <see cref="Nodes"/> then the nodes of the topology, and returns
    /// its view; if none is active it stays and returns the inactive node's view.
    /// </summary>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<MeshTopologySnapshot> GetTopologyAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends <paramref name="command"/> for the node of <paramref name="rank"/> (in the connected node's topology).
    /// The connected node applies it itself or routes it to the target.
    /// </summary>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<NodeCommandResult> SendCommandAsync(NodeCommand command, int rank, CancellationToken cancellationToken = default);

    /// <summary>Reads the metadata (version and collections) held by the connected node.</summary>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<MeshMetadata> GetMetadataAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks for a collection change. The connected node applies it if it is the controller, otherwise routes it to the
    /// controller. Names are trimmed. If the connected node sees no controller because it is inactive (it gets no
    /// heartbeats, so it can not know), the client moves to an active node as <see cref="GetTopologyAsync"/> does and
    /// sends the change once more from there.
    /// </summary>
    /// <exception cref="ArgumentException">A name is not valid (<see cref="MeshMetadata.NormalizeName"/>).</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<CollectionChangeResult> ChangeCollectionAsync(CollectionChange change, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds or replaces <paramref name="item"/> in <paramref name="collection"/>. The connected node applies it if it is
    /// the collection's master, otherwise routes it to the master, which replicates it to the other nodes.
    /// </summary>
    /// <exception cref="ArgumentException">The collection name is not valid.</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<DataChangeResult> PutAsync(string collection, DataItem item, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds or replaces many items at once: one request frame, applied by the collection's master as one change (one
    /// version), replicated in one frame per node. All or nothing.
    /// </summary>
    /// <exception cref="ArgumentException">The collection name is not valid, there are no items, or the request is over <see cref="MeshClientOptions.MaxMessageSize"/>.</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<DataChangeResult> PutManyAsync(string collection, IReadOnlyList<DataItem> items, CancellationToken cancellationToken = default);

    /// <summary>Deletes the item stored under <paramref name="key"/> (the master keeps a delete marker so replicas catch up).</summary>
    /// <exception cref="ArgumentException">The collection name is not valid.</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<DataChangeResult> DeleteAsync(string collection, string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies puts and deletes as one change (one version, all or nothing), routed to the collection's master. Done
    /// means the master applied it and at least one replica confirmed it; NotReplicated means the master applied it but
    /// no replica confirmed it in time.
    /// </summary>
    /// <exception cref="ArgumentException">The collection name is not valid, there are no operations, or the request is over <see cref="MeshClientOptions.MaxMessageSize"/>.</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<DataChangeResult> ApplyAsync(string collection, IReadOnlyList<DataOperation> operations, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the whole content of the collection with <paramref name="items"/>: a new version in which every item has
    /// that version, built aside and switched in one step on each node. No key may appear twice (InvalidItem); an empty
    /// list empties the collection; a feed with exactly the current content makes no version (Unchanged).
    /// </summary>
    /// <exception cref="ArgumentException">The collection name is not valid, or the request is over <see cref="MeshClientOptions.MaxMessageSize"/>.</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<DataChangeResult> FeedAsync(string collection, IReadOnlyList<DataItem> items, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="FeedAsync"/> from a sequence of any size, read once: a feed that does not fit in one frame is
    /// <b>streamed</b>, in pages of <see cref="MeshClientOptions.FeedPageSize"/> (the master holds the collection's other
    /// changes from the first page to the last, and switches the new content in at the last). A streamed feed has no
    /// Unchanged check; Interrupted means the master dropped it (nothing changed: feed again). By default (an
    /// <see cref="IMeshClient"/> that does not stream) the items are gathered and sent as one feed.
    /// </summary>
    /// <exception cref="ArgumentException">The collection name is not valid, or one item alone is over <see cref="MeshClientOptions.MaxMessageSize"/>.</exception>
    /// <exception cref="MeshClientException">No node is available or a request failed.</exception>
    Task<DataChangeResult> FeedStreamAsync(string collection, IEnumerable<DataItem> items, CancellationToken cancellationToken = default) =>
        FeedAsync(collection, [.. items], cancellationToken);

    /// <summary>The item stored under <paramref name="key"/>, read on the collection's master (the request is routed there).</summary>
    /// <exception cref="ArgumentException">The collection name is not valid.</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<DataQueryResult> GetOneAsync(string collection, string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every item of the collection, read on its master (the request is routed there) and returned in one frame:
    /// TooLarge if they do not fit in <c>MaxMessageSize</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The collection name is not valid.</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<DataQueryResult> GetAllAsync(string collection, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a product request (<see cref="MeshProduct.HandleRequestAsync"/>): run by the master of the collection,
    /// the answer in one frame. Without a product on the master the status is UnknownOperation.
    /// </summary>
    /// <exception cref="ArgumentException">The collection name is not valid, the operation is empty, or the request is too large.</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<ProductResult> RequestAsync(string collection, string operation, byte[] body, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a product request with its read preference: <see cref="ReadFrom.Master"/> as
    /// <see cref="RequestAsync(string, string, byte[], CancellationToken)"/>; <see cref="ReadFrom.Replica"/> to one of
    /// the closest usable nodes (spread over them), which answers from its own copy when it can. The default
    /// implementation ignores the preference and asks the master.
    /// </summary>
    /// <exception cref="ArgumentException">The collection name is not valid, the operation is empty, or the request is too large.</exception>
    /// <exception cref="MeshClientException">No node is available or the request failed.</exception>
    Task<ProductResult> RequestAsync(ProductRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RequestAsync(request.Collection, request.Operation, request.Body, cancellationToken);
    }
}

/// <summary>
/// A mesh client for a service with many concurrent callers. It keeps a few connections per node
/// (<see cref="MeshClientOptions.PoolSize"/>), each carrying many requests at once (answers matched by id; requests
/// queued while one is written go out together), and it is not a mesh member: it sends a
/// client handshake, gets no heartbeats and takes no part in the election.
/// <list type="bullet">
/// <item><b>Where requests go.</b> Mesh requests go to <see cref="ConnectedNode"/>, else to the first usable node
/// (the given nodes, then the nodes learned from topologies), active ones first. Data requests go straight to the
/// collection's master once the client has learned it from an answer, which saves the routing hop; if that node is no
/// longer master, the request goes through <see cref="ConnectedNode"/>, which routes it.</item>
/// <item><b>Failures.</b> A connection failure marks the node down and the request moves to the next node: each node
/// is tried at most once per request. A change whose connection broke after it was sent may then be applied twice (a
/// put or delete makes one more version; an add or remove reports AlreadyExists or NotFound).</item>
/// <item><b>Watchdog.</b> Every <see cref="MeshClientOptions.HealthCheckInterval"/> it reconnects down nodes and
/// refreshes what the client knows of the others.</item>
/// <item><b>Affinity.</b> With a <see cref="Location"/> (datacenter, rack), the closest active node comes first
/// (<see cref="NodeLocation.Closeness"/>; the locations come from topologies): the client reads a topology when it
/// connects (or before its first request) and moves its <see cref="ConnectedNode"/> to a closer node then, and at every
/// watchdog round, so it also comes back to a closer node that returns. Requests to a collection's master still go
/// to that master, wherever it is.</item>
/// </list>
/// </summary>
public sealed class MeshClient : IMeshClient, IAsyncDisposable
{
    private readonly NodeAddress[] nodes;
    private readonly MeshClientOptions options;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<NodeAddress, NodeConnectionPool> pools = new();
    private readonly ConcurrentDictionary<string, NodeAddress> masters = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Lock knownSync = new();
    private NodeAddress[] known;
    private volatile NodeAddress? home;
    private Task watchdog = Task.CompletedTask;
    private int watchdogStarted;
    private int disposed;

    // What the topologies told of each node: where it runs, and its state in the view of an active node.
    private readonly ConcurrentDictionary<NodeAddress, (NodeLocation? Location, NodeState? State, bool OutboundOnly)> seen = new();

    // 0: no topology read yet (with a location the client reads one before its first request), 1: read or reading.
    private int located;

    public MeshClient(IEnumerable<NodeAddress> nodes, MeshClientOptions? options = null, ILogger<MeshClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        this.nodes = [.. nodes.Distinct()];
        if (this.nodes.Length == 0)
        {
            throw new ArgumentException("At least one node is required.", nameof(nodes));
        }

        this.options = options ?? new MeshClientOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(this.options.PoolSize, 1, nameof(options));
        this.logger = logger ?? NullLogger<MeshClient>.Instance;
        Location = new NodeLocation(this.options.Datacenter, this.options.Rack);
        known = this.nodes;
    }

    public IReadOnlyList<NodeAddress> Nodes => nodes;

    public NodeLocation Location { get; }

    public NodeAddress? ConnectedNode => home;

    /// <summary>Every node the client knows: the given ones, then those learned from topologies.</summary>
    internal IReadOnlyList<NodeAddress> KnownNodes => Volatile.Read(ref known);

    /// <summary>The pool of connections to <paramref name="node"/>, if the client created one.</summary>
    internal NodeConnectionPool? PoolOf(NodeAddress node) => pools.GetValueOrDefault(node);

    public async Task<NodeAddress> ConnectAsync(CancellationToken cancellationToken = default)
    {
        StartWatchdog();
        List<string> failures = [];
        foreach (var node in HomeOrder())
        {
            var pool = PoolFor(node);
            if (!await pool.TryRecoverAsync(force: true, cancellationToken).ConfigureAwait(false))
            {
                failures.Add($"{node}: {pool.LastError}");
                continue;
            }

            try
            {
                await pool.GetAsync(cancellationToken).ConfigureAwait(false);
                home = node;
                logger.LogInformation("Connected to {Node}", node);
                await LocateAsync(cancellationToken).ConfigureAwait(false);
                await MoveCloserAsync(cancellationToken).ConfigureAwait(false);
                return home ?? node;
            }
            catch (NodeUnavailableException ex)
            {
                failures.Add(ex.Message);
            }
        }

        throw new MeshClientException($"No node available ({string.Join("; ", failures)}).");
    }

    public async Task<MeshTopologySnapshot> GetTopologyAsync(CancellationToken cancellationToken = default)
    {
        var (node, topology) = await ReadTopologyAsync(HomeOrder(), cancellationToken).ConfigureAwait(false);
        if (topology.SourceIsActive)
        {
            home = node;
            await MoveCloserAsync(cancellationToken).ConfigureAwait(false);
            return topology;
        }

        // The node is inactive: its view is stale and it sees no controller. Move to the first active node (the
        // closest first, with a location).
        foreach (var candidate in HomeOrder().Where(n => n != node && PoolFor(n).IsActive != false))
        {
            try
            {
                var (other, view) = await ReadTopologyAsync([candidate], cancellationToken).ConfigureAwait(false);
                if (view.SourceIsActive)
                {
                    home = other;
                    logger.LogInformation("{Inactive} is inactive; switched to {Node}", node, other);
                    return view;
                }
            }
            catch (MeshClientException)
            {
            }
        }

        home = node;
        return topology;
    }

    private async Task<(NodeAddress Node, MeshTopologySnapshot Topology)> ReadTopologyAsync(IReadOnlyList<NodeAddress> order, CancellationToken cancellationToken)
    {
        var (node, response) = await SendAsync(order, MessageKind.TopologyRequest, ReadOnlyMemory<byte>.Empty, MessageKind.TopologyResponse, cancellationToken)
            .ConfigureAwait(false);
        var topology = MeshTopologySnapshot.TryParse(response, out var snapshot)
            ? snapshot
            : throw new MeshClientException($"Malformed topology received from {node}.");
        Learn(topology);
        return (node, topology);
    }

    public async Task<NodeCommandResult> SendCommandAsync(NodeCommand command, int rank, CancellationToken cancellationToken = default)
    {
        var (node, response) = await SendHomeAsync(
            MessageKind.NodeCommandRequest, NodeCommandMessages.SerializeRequest(command, rank), MessageKind.NodeCommandResponse, cancellationToken)
            .ConfigureAwait(false);
        return NodeCommandMessages.TryParseResult(response, out var result)
            ? result
            : throw new MeshClientException($"Malformed command result received from {node}.");
    }

    public async Task<MeshMetadata> GetMetadataAsync(CancellationToken cancellationToken = default)
    {
        var (node, response) = await SendHomeAsync(MessageKind.MetadataRequest, ReadOnlyMemory<byte>.Empty, MessageKind.Metadata, cancellationToken)
            .ConfigureAwait(false);
        return MeshMetadata.TryParse(response, out var metadata)
            ? metadata
            : throw new MeshClientException($"Malformed metadata received from {node}.");
    }

    public async Task<CollectionChangeResult> ChangeCollectionAsync(CollectionChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var request = change.IsCertificateChange ? CertificateRequest(change) : CollectionRequest(change);
        var (node, result) = await SendChangeAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.Status == CollectionChangeStatus.NoController)
        {
            // An inactive node gets no heartbeats, so it can not see the controller: move to an active node and resend.
            var topology = await GetTopologyAsync(cancellationToken).ConfigureAwait(false);
            if (topology.SourceIsActive && topology.Source != node)
            {
                (_, result) = await SendChangeAsync(request, cancellationToken).ConfigureAwait(false);
            }
        }

        if (result.Status == CollectionChangeStatus.Done)
        {
            masters.Clear(); // A rename or remove can make a learned master wrong; masters are learned again.
        }

        return result;
    }

    private static byte[] CertificateRequest(CollectionChange change)
    {
        var valid = change.Operation == CollectionOperation.AddSecretCertificate
            ? change.Certificate is { Length: > 0 and <= CollectionChange.MaxCertificateBytes }
            : change.Certificate is { Length: SecretKeyWrap.CertificateSize };
        if (!valid)
        {
            throw new ArgumentException(change.Operation == CollectionOperation.AddSecretCertificate
                ? $"A certificate (DER, at most {CollectionChange.MaxCertificateBytes} bytes) is needed."
                : $"A certificate's SHA-256 ({SecretKeyWrap.CertificateSize} bytes) is needed.", nameof(change));
        }

        return CollectionChangeMessages.SerializeRequest(change);
    }

    private static byte[] CollectionRequest(CollectionChange change)
    {
        var name = MeshMetadata.NormalizeName(change.Name)
            ?? throw new ArgumentException($"'{change.Name}' is not a valid collection name.", nameof(change));
        var newName = change.Operation == CollectionOperation.Rename
            ? MeshMetadata.NormalizeName(change.NewName) ?? throw new ArgumentException($"'{change.NewName}' is not a valid collection name.", nameof(change))
            : null;
        if (!MeshMetadata.IsValidSettings(change.Settings))
        {
            throw new ArgumentException($"Collection settings are limited to {MeshMetadata.MaxSettingsBytes} UTF-8 bytes.", nameof(change));
        }

        return CollectionChangeMessages.SerializeRequest(change with { Name = name, NewName = newName });
    }

    private async Task<(NodeAddress Node, CollectionChangeResult Result)> SendChangeAsync(byte[] request, CancellationToken cancellationToken)
    {
        var (node, response) = await SendHomeAsync(MessageKind.CollectionChangeRequest, request, MessageKind.CollectionChangeResponse, cancellationToken)
            .ConfigureAwait(false);
        return CollectionChangeMessages.TryParseResult(response, out var result)
            ? (node, result)
            : throw new MeshClientException($"Malformed collection change result received from {node}.");
    }

    public Task<DataChangeResult> PutAsync(string collection, DataItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return ApplyAsync(collection, [DataOperation.Put(item)], cancellationToken);
    }

    public Task<DataChangeResult> PutManyAsync(string collection, IReadOnlyList<DataItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return ApplyAsync(collection, [.. items.Select(item => DataOperation.Put(item))], cancellationToken);
    }

    public Task<DataChangeResult> DeleteAsync(string collection, string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return ApplyAsync(collection, [DataOperation.Delete(key)], cancellationToken);
    }

    public Task<DataChangeResult> ApplyAsync(string collection, IReadOnlyList<DataOperation> operations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operations);
        return operations.Count == 0
            ? throw new ArgumentException("A change needs at least one operation.", nameof(operations))
            : SendChangeAsync(collection, DataChange.Apply(operations), cancellationToken);
    }

    /// <summary>
    /// Replaces the content of the collection (see <see cref="IMeshClient.FeedAsync"/>); a feed that does not fit in one
    /// frame is streamed (<see cref="FeedStreamAsync"/>).
    /// </summary>
    public Task<DataChangeResult> FeedAsync(string collection, IReadOnlyList<DataItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return FeedStreamAsync(collection, items, cancellationToken);
    }

    public async Task<DataChangeResult> FeedStreamAsync(string collection, IEnumerable<DataItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var name = ValidCollection(collection);
        var pageSize = Math.Max(1L, Math.Min(options.FeedPageSize, options.MaxMessageSize - (64L * 1024)));
        using var source = items.GetEnumerator();
        DataItem? next = null;
        var page = TakePage(source, ref next, pageSize);
        if (next is null)
        {
            return await SendChangeAsync(name, DataChange.Feed(page), cancellationToken).ConfigureAwait(false);
        }

        // Any id the master does not hold already: its feeds are told apart by this id only.
        var id = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
        for (var number = 0; ; number++)
        {
            var last = next is null;
            var change = DataChange.FeedPage(new FeedStream(id, number, last ? FeedStep.Last : FeedStep.Items), page);
            var result = await SendChangeAsync(name, change, cancellationToken, options.FeedTimeout).ConfigureAwait(false);
            if (last || result.Status != DataChangeStatus.Done)
            {
                return result;
            }

            page = TakePage(source, ref next, pageSize);
        }
    }

    /// <summary>
    /// The next items up to about <paramref name="limit"/> bytes (at least one): <paramref name="next"/> (read ahead) first,
    /// then from <paramref name="source"/>; leaves in <paramref name="next"/> the first item that did not fit, or null
    /// when <paramref name="source"/> is exhausted.
    /// </summary>
    private static List<DataItem> TakePage(IEnumerator<DataItem> source, ref DataItem? next, long limit)
    {
        List<DataItem> page = [];
        long size = 0;
        if (next is not null)
        {
            page.Add(next);
            size += DataMessages.PutSize(next);
            next = null;
        }

        while (source.MoveNext())
        {
            var item = source.Current ?? throw new ArgumentException("A feed can not hold a null item.", nameof(source));
            var itemSize = DataMessages.PutSize(item);
            if (page.Count > 0 && size + itemSize > limit)
            {
                next = item;
                break;
            }

            page.Add(item);
            size += itemSize;
        }

        return page;
    }

    private async Task<DataChangeResult> SendChangeAsync(string collection, DataChange change, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var name = ValidCollection(collection);
        var request = DataMessages.SerializeChange(name, change);
        if (request.Length + 1L > options.MaxMessageSize)
        {
            throw new ArgumentException($"The request ({request.Length} bytes) exceeds the {options.MaxMessageSize}-byte message limit.", nameof(change));
        }

        return await SendDataAsync(name, MessageKind.DataPutRequest, request, MessageKind.DataPutResponse, ParseChange, r => (r.Status, r.Master), cancellationToken, timeout)
            .ConfigureAwait(false);
    }

    public Task<DataQueryResult> GetOneAsync(string collection, string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return QueryAsync(DataQuery.One, collection, key, cancellationToken);
    }

    public Task<DataQueryResult> GetAllAsync(string collection, CancellationToken cancellationToken = default) =>
        QueryAsync(DataQuery.All, collection, null, cancellationToken);

    private Task<DataQueryResult> QueryAsync(DataQuery query, string collection, string? key, CancellationToken cancellationToken)
    {
        var name = ValidCollection(collection);
        return SendDataAsync(name, MessageKind.DataQueryRequest, DataMessages.SerializeQuery(query, name, key), MessageKind.DataQueryResponse,
            ParseQuery, r => (r.Status, r.Master), cancellationToken);
    }

    public Task<ProductResult> RequestAsync(string collection, string operation, byte[] body, CancellationToken cancellationToken = default) =>
        RequestAsync(new ProductRequest(collection, operation, body), cancellationToken);

    public Task<ProductResult> RequestAsync(ProductRequest request, CancellationToken cancellationToken = default)
    {
        // Not async on the way to the master: one state machine less per request (the hot path of a cache get).
        string name;
        byte[] body;
        try
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentException.ThrowIfNullOrEmpty(request.Operation, nameof(request));
            ArgumentNullException.ThrowIfNull(request.Body, nameof(request));
            ArgumentOutOfRangeException.ThrowIfNegative(request.MinVersion, nameof(request));
            name = ValidCollection(request.Collection);
            body = DataMessages.SerializeProductRequest(name, request);
            if (body.Length + 1L > options.MaxMessageSize)
            {
                throw new ArgumentException($"The request ({body.Length} bytes) exceeds the {options.MaxMessageSize}-byte message limit.", nameof(request));
            }
        }
        catch (ArgumentException ex)
        {
            return Task.FromException<ProductResult>(ex);
        }

        return request.ReadFrom == ReadFrom.Master
            ? SendDataAsync(name, MessageKind.ProductRequest, body, MessageKind.ProductResponse,
                ParseProduct, static r => (AsDataStatus(r.Status), r.Master), cancellationToken)
            : RequestFromReplicaAsync(name, body, cancellationToken);
    }

    /// <summary>From a replica: whichever node answers does it (or routes it to the master), so no learned master is used.</summary>
    private async Task<ProductResult> RequestFromReplicaAsync(string name, byte[] body, CancellationToken cancellationToken)
    {
        await LocateAsync(cancellationToken).ConfigureAwait(false);
        if (ReplicaPool() is { } pool)
        {
            try
            {
                // Straight to its pool, as a read from a known master: no node lists per request.
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
                StartWatchdog();
                var answer = await pool.ExchangeAsync(MessageKind.ProductRequest, body, MessageKind.ProductResponse, options.RequestTimeout, cancellationToken)
                    .ConfigureAwait(false);
                var direct = ParseProduct(pool.Node, answer);
                LearnMaster(name, (AsDataStatus(direct.Status), direct.Master));
                return direct;
            }
            catch (Exception ex) when (ex is TimeoutException or NodeUnavailableException or MeshClientException and not MeshAccessDeniedException { NotKnownYet: false })
            {
                logger.LogDebug("Replica read from {Node} failed ({Reason}); trying the nodes in turn", pool.Node, ex.Message);
            }
        }

        var (node, response) = await SendAsync(ReplicaOrder(), MessageKind.ProductRequest, body, MessageKind.ProductResponse, cancellationToken)
            .ConfigureAwait(false);
        var result = ParseProduct(node, response);
        LearnMaster(name, (AsDataStatus(result.Status), result.Master));
        return result;
    }

    private int nextReplica;

    /// <summary>Changes with every topology the client learns (<see cref="Learn"/>): node states and locations.</summary>
    private int viewVersion;

    /// <summary>The nearest usable nodes, kept until the known nodes or their view change (<see cref="Replicas"/>).</summary>
    private ReplicaSet? replicas;

    private sealed record ReplicaSet(IReadOnlyList<NodeAddress> Known, int Version, NodeConnectionPool[] Pools);

    /// <summary>The nearest usable nodes (see <see cref="Nearest"/>), computed again only when the view changed.</summary>
    private ReplicaSet Replicas()
    {
        var version = Volatile.Read(ref viewVersion); // Read first: a view learned meanwhile makes the next call compute again.
        var known = KnownNodes;
        if (Volatile.Read(ref replicas) is { } set && ReferenceEquals(set.Known, known) && set.Version == version)
        {
            return set;
        }

        set = new ReplicaSet(known, version, [.. Nearest(HomeOrder()).Select(PoolFor)]);
        Volatile.Write(ref replicas, set);
        return set;
    }

    /// <summary>
    /// The pool for a read from a replica, among the nearest usable nodes: the node whose answer resumed this caller
    /// together with others (<see cref="MeshConnection.Resuming"/>: its request then joins theirs in one write),
    /// unless it has more requests in flight than the average of those nodes plus one; else the next one in turn.
    /// Null when none is usable now (down, or inactive in its last topology).
    /// </summary>
    private NodeConnectionPool? ReplicaPool()
    {
        var pools = Replicas().Pools;
        if (pools.Length == 0)
        {
            return null;
        }

        if (MeshConnection.Resuming?.Node is { } resumed)
        {
            var total = 0;
            NodeConnectionPool? same = null;
            foreach (var pool in pools)
            {
                total += pool.InFlight;
                if (pool.Node == resumed)
                {
                    same = pool;
                }
            }

            if (same is not null && IsUsable(same) && same.InFlight <= (total + pools.Length - 1) / pools.Length + 1)
            {
                return same;
            }
        }

        var start = (int)((uint)Interlocked.Increment(ref nextReplica) % (uint)pools.Length);
        for (var i = 0; i < pools.Length; i++)
        {
            var pool = pools[(start + i) % pools.Length];
            if (IsUsable(pool))
            {
                return pool;
            }
        }

        return null;

        static bool IsUsable(NodeConnectionPool pool) => !pool.IsDown && pool.IsActive != false;
    }

    /// <summary>
    /// The usable nodes of the best closeness, in address order, from <paramref name="order"/> (<see cref="HomeOrder"/>);
    /// none when its first node is unusable.
    /// </summary>
    private NodeAddress[] Nearest(NodeAddress[] order)
    {
        if (order.Length == 0 || IsUnusable(order[0]))
        {
            return [];
        }

        var best = Closeness(order[0]);
        return [.. order.TakeWhile(n => !IsUnusable(n) && Closeness(n) == best).Order()];
    }

    /// <summary>
    /// For reads from replicas when the direct way failed: the usable nodes of the best closeness, starting at the next
    /// one in turn so that reads spread over them, then every other node as <see cref="HomeOrder"/> has them.
    /// </summary>
    private NodeAddress[] ReplicaOrder()
    {
        var order = HomeOrder();
        var nearest = Nearest(order);
        if (nearest.Length == 0)
        {
            return order;
        }

        var start = (int)((uint)Interlocked.Increment(ref nextReplica) % (uint)nearest.Length);
        return [.. nearest[start..], .. nearest[..start], .. order.Except(nearest)];
    }

    private static ProductResult ParseProduct(NodeAddress node, byte[] response) =>
        DataMessages.TryParseProductResult(response, out var result) ? result : throw new MeshClientException($"Malformed product result received from {node}.");

    /// <summary>How a product status tells where the master is, in the terms <see cref="LearnMaster"/> uses.</summary>
    private static DataChangeStatus AsDataStatus(ProductStatus status) => status switch
    {
        ProductStatus.UnknownCollection => DataChangeStatus.UnknownCollection,
        ProductStatus.NotMaster => DataChangeStatus.NotMaster,
        ProductStatus.Unreachable => DataChangeStatus.Unreachable,
        _ => DataChangeStatus.Done, // Answered by the master.
    };

    private static DataChangeResult ParseChange(NodeAddress node, byte[] response) =>
        DataMessages.TryParseResult(response, out var result) ? result : throw new MeshClientException($"Malformed data change result received from {node}.");

    private static DataQueryResult ParseQuery(NodeAddress node, byte[] response) =>
        DataMessages.TryParseQueryResult(response, out var result) ? result : throw new MeshClientException($"Malformed data query result received from {node}.");

    /// <summary>
    /// Sends a data request to the collection's master when the client knows it (no routing hop), otherwise, or if that
    /// node is no longer master or can not be reached, through the mesh nodes, which route it. Learns the master from
    /// the answer.
    /// </summary>
    private async Task<T> SendDataAsync<T>(
        string collection, MessageKind request, byte[] body, MessageKind expected,
        Func<NodeAddress, byte[], T> parse, Func<T, (DataChangeStatus Status, NodeAddress? Master)> outcome, CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        if (masters.TryGetValue(collection, out var master) && PoolFor(master) is { IsDown: false, IsActive: not false } pool)
        {
            try
            {
                // Straight to its pool (what SendAsync does for one node, without the lists it keeps to try several).
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
                StartWatchdog();
                var response = await pool.ExchangeAsync(request, body, expected, timeout ?? options.RequestTimeout, cancellationToken).ConfigureAwait(false);
                var direct = parse(master, response);
                if (outcome(direct).Status != DataChangeStatus.NotMaster)
                {
                    LearnMaster(collection, outcome(direct));
                    return direct;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or NodeUnavailableException or MeshClientException and not MeshAccessDeniedException { NotKnownYet: false })
            {
                logger.LogDebug("Master {Master} of {Collection} failed ({Reason}); routing through the mesh", master, collection, ex.Message);
            }

            masters.TryRemove(new KeyValuePair<string, NodeAddress>(collection, master));
        }

        var (via, routed) = await SendHomeAsync(request, body, expected, cancellationToken, timeout).ConfigureAwait(false);
        var result = parse(via, routed);
        LearnMaster(collection, outcome(result));
        return result;
    }

    private void LearnMaster(string collection, (DataChangeStatus Status, NodeAddress? Master) outcome)
    {
        if (outcome.Status is DataChangeStatus.Done or DataChangeStatus.NotReplicated or DataChangeStatus.Unchanged or DataChangeStatus.InvalidItem or DataChangeStatus.TooLarge
                or DataChangeStatus.Rejected or DataChangeStatus.StorageFailed
            && outcome.Master is { } master)
        {
            // Written only when it changes: every answer names the master, and callers would contend on the same key.
            if (!masters.TryGetValue(collection, out var known) || known != master)
            {
                masters[collection] = master;
                AddKnown([master]);
            }
        }
        else if (outcome.Status is DataChangeStatus.UnknownCollection or DataChangeStatus.NotMaster)
        {
            masters.TryRemove(collection, out _);
        }
    }

    private static string ValidCollection(string collection) =>
        MeshMetadata.NormalizeName(collection)
            ?? throw new ArgumentException($"'{collection}' is not a valid collection name.", nameof(collection));

    /// <summary>A mesh request: sent to the home node or the next usable one, which becomes the home node.</summary>
    private async Task<(NodeAddress Node, byte[] Response)> SendHomeAsync(
        MessageKind request, ReadOnlyMemory<byte> body, MessageKind expected, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        // With a location, learn where the nodes are before the first request, so it goes to the closest one.
        await LocateAsync(cancellationToken).ConfigureAwait(false);
        var (node, response) = await SendAsync(HomeOrder(), request, body, expected, cancellationToken, timeout).ConfigureAwait(false);
        home = node;
        return (node, response);
    }

    /// <summary>
    /// Sends the request to the first node of <paramref name="order"/> that answers, each at most once: first the nodes
    /// not marked down, then the down ones, which are tried again (at most once per health check interval).
    /// </summary>
    /// <param name="timeout">Time allowed for the answer, instead of <see cref="MeshClientOptions.RequestTimeout"/>.</param>
    private async Task<(NodeAddress Node, byte[] Response)> SendAsync(
        IReadOnlyList<NodeAddress> order, MessageKind request, ReadOnlyMemory<byte> body, MessageKind expected, CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
        StartWatchdog();
        HashSet<NodeAddress> tried = [];
        List<string> failures = [];
        while (await NextPoolAsync(order, tried, failures, cancellationToken).ConfigureAwait(false) is { } pool)
        {
            try
            {
                var response = await pool.ExchangeAsync(request, body, expected, timeout ?? options.RequestTimeout, cancellationToken).ConfigureAwait(false);
                return (pool.Node, response);
            }
            catch (TimeoutException ex)
            {
                // Slow, not necessarily down: the connection stays, and a late answer is dropped.
                failures.Add(ex.Message);
                logger.LogInformation("{Reason} Trying another node", ex.Message);
            }
            catch (NodeUnavailableException ex)
            {
                failures.Add(ex.Message);
                logger.LogInformation("Request to {Node} failed ({Reason}); trying another node", pool.Node, ex.Message);
            }
        }

        throw new MeshClientException($"No node available ({string.Join("; ", failures)}).");
    }

    private async Task<NodeConnectionPool?> NextPoolAsync(
        IReadOnlyList<NodeAddress> order, HashSet<NodeAddress> tried, List<string> failures, CancellationToken cancellationToken)
    {
        foreach (var recoverDown in (bool[])[false, true])
        {
            foreach (var node in order)
            {
                var pool = PoolFor(node);
                if (tried.Contains(node) || (pool.IsDown && !recoverDown))
                {
                    continue;
                }

                tried.Add(node);
                if (pool.IsDown && !await pool.TryRecoverAsync(force: false, cancellationToken).ConfigureAwait(false))
                {
                    failures.Add($"{node}: {pool.LastError}");
                    continue;
                }

                return pool;
            }
        }

        return null;
    }

    /// <summary>
    /// The closest nodes first (when the client has a <see cref="Location"/>), the home node first among equals, then
    /// every known node; nodes known to be inactive or disabled last.
    /// </summary>
    private NodeAddress[] HomeOrder()
    {
        IEnumerable<NodeAddress> order = home is { } current ? [current, .. KnownNodes] : KnownNodes;
        return [.. order.Distinct().OrderBy(n => IsUnusable(n) ? 1 : 0).ThenByDescending(Closeness)];
    }

    /// <summary>
    /// Known inactive, disabled in the last active view, or an outbound-only node the client was not given (it can be
    /// reached only from where it runs).
    /// </summary>
    private bool IsUnusable(NodeAddress node) =>
        pools.GetValueOrDefault(node)?.IsActive == false
        || (seen.TryGetValue(node, out var view) && (view.State == NodeState.Disabled || (view.OutboundOnly && !nodes.Contains(node))));

    /// <summary>How close <paramref name="node"/> is to the client's <see cref="Location"/> (0 when unknown).</summary>
    private int Closeness(NodeAddress node) =>
        NodeLocation.Closeness(Location, seen.TryGetValue(node, out var view) ? view.Location : null);

    /// <summary>
    /// With a <see cref="Location"/> and no topology read yet: reads one, to learn where the nodes are. A failure is
    /// ignored (the next request tries again).
    /// </summary>
    private async Task LocateAsync(CancellationToken cancellationToken)
    {
        if (Location.IsNone || Interlocked.Exchange(ref located, 1) == 1)
        {
            return;
        }

        try
        {
            await ReadTopologyAsync(HomeOrder(), cancellationToken).ConfigureAwait(false);
        }
        catch (MeshClientException ex)
        {
            Volatile.Write(ref located, 0);
            logger.LogDebug("Could not read the topology to locate the nodes: {Reason}", ex.Message);
        }
    }

    /// <summary>
    /// With a <see cref="Location"/>: makes the closest usable node the home node when it is closer than the current
    /// one (or the current one is unusable), if it can be reached.
    /// </summary>
    private async Task MoveCloserAsync(CancellationToken cancellationToken)
    {
        if (Location.IsNone || home is not { } current)
        {
            return;
        }

        foreach (var candidate in HomeOrder().TakeWhile(n => n != current))
        {
            if (IsUnusable(candidate) || (!IsUnusable(current) && Closeness(candidate) <= Closeness(current)))
            {
                continue;
            }

            var pool = PoolFor(candidate);
            if (pool.IsDown && !await pool.TryRecoverAsync(force: false, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                await pool.GetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (NodeUnavailableException)
            {
                continue;
            }

            if (Interlocked.CompareExchange(ref home, candidate, current) == current)
            {
                logger.LogInformation("Moved from {Previous} to {Node}, closer to {Location}", current, candidate, Location);
            }

            return;
        }
    }

    private NodeConnectionPool PoolFor(NodeAddress node) => pools.GetOrAdd(node, n => new NodeConnectionPool(n, options));

    /// <summary>Records what a topology tells: whether its source is active, and the nodes of the mesh.</summary>
    private void Learn(MeshTopologySnapshot topology)
    {
        PoolFor(topology.Source).IsActive = topology.SourceIsActive;
        AddKnown(topology.Nodes.Select(n => n.Address));
        foreach (var node in topology.Nodes)
        {
            // Only an active node's view of the states is current; locations do not change.
            seen.AddOrUpdate(
                node.Address,
                (node.Location, topology.SourceIsActive ? node.State : null, node.OutboundOnly),
                (_, old) => (node.Location ?? old.Location, topology.SourceIsActive ? node.State : old.State, node.OutboundOnly));
        }

        Volatile.Write(ref located, 1);
        Interlocked.Increment(ref viewVersion);
    }

    private void AddKnown(IEnumerable<NodeAddress> learned)
    {
        lock (knownSync)
        {
            var added = learned.Where(n => !known.Contains(n)).ToArray();
            if (added.Length > 0)
            {
                Volatile.Write(ref known, [.. known, .. added]);
            }
        }
    }

    private void StartWatchdog()
    {
        if (options.HealthCheckInterval > TimeSpan.Zero && Volatile.Read(ref disposed) == 0 && Interlocked.Exchange(ref watchdogStarted, 1) == 0)
        {
            watchdog = WatchdogAsync(lifetime.Token);
        }
    }

    /// <summary>Reconnects down nodes, and refreshes the activity of the others through an open connection.</summary>
    private async Task WatchdogAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(options.HealthCheckInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.WhenAll(pools.Values.Select(pool => CheckAsync(pool, cancellationToken))).ConfigureAwait(false);
                await MoveCloserAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task CheckAsync(NodeConnectionPool pool, CancellationToken cancellationToken)
    {
        try
        {
            if (pool.IsDown)
            {
                if (await pool.TryRecoverAsync(force: true, cancellationToken).ConfigureAwait(false))
                {
                    logger.LogInformation("{Node} is reachable again", pool.Node);
                }

                return;
            }

            // Only through an open connection: a node this client does not use is not connected to by the watchdog.
            if (!pool.HasConnection)
            {
                return;
            }

            try
            {
                var response = await pool.ExchangeAsync(
                    MessageKind.TopologyRequest, ReadOnlyMemory<byte>.Empty, MessageKind.TopologyResponse, options.RequestTimeout, cancellationToken)
                    .ConfigureAwait(false);
                if (MeshTopologySnapshot.TryParse(response, out var topology))
                {
                    Learn(topology);
                }
            }
            catch (TimeoutException)
            {
            }
            catch (NodeUnavailableException ex)
            {
                logger.LogInformation("{Node} is down ({Reason})", pool.Node, ex.Message);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        await watchdog.ConfigureAwait(false);
        foreach (var pool in pools.Values)
        {
            pool.Dispose();
        }

        lifetime.Dispose();
    }
}
