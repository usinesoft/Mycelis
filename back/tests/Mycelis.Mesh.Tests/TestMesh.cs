using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Mycelis.Mesh.Tests;

/// <summary>A set of mesh nodes on loopback with free ports, indexed by rank.</summary>
internal sealed class TestMesh : IAsyncDisposable
{
    private readonly Dictionary<MeshNode, Channel<MessageReceivedEventArgs>> inboxes = [];

    private readonly StaticNodeInventory inventory;
    private readonly MeshNode[] nodes;

    private readonly MeshProduct? product;

    private readonly Func<string, MeshStorage> storageFactory;

    // Datacenter/rack per node address, when given.
    private readonly Dictionary<NodeAddress, NodeLocation> locations = [];
    private readonly TimeSpan? markerRetention;

    // TLS per node address, when given.
    private readonly Dictionary<NodeAddress, MeshTlsOptions> tls = [];

    // Nodes started (again) with MeshOptions.OpenAccess.
    private readonly HashSet<NodeAddress> openAccess = [];

    private TestMesh(
        IReadOnlyList<NodeAddress> addresses,
        string? storageRoot,
        MeshProduct? product,
        IReadOnlyList<NodeLocation>? locations = null,
        IReadOnlyList<int>? outboundOnly = null,
        Func<string, MeshStorage>? storageFactory = null,
        TimeSpan? markerRetention = null,
        IReadOnlyList<MeshTlsOptions?>? tls = null)
    {
        this.markerRetention = markerRetention;
        this.storageFactory = storageFactory ?? (directory => new JsonFileMeshStorage(directory));
        var sorted = addresses.Order().ToList();
        inventory = new StaticNodeInventory(addresses, (outboundOnly ?? []).Select(rank => sorted[rank]));
        StorageRoot = storageRoot;
        this.product = product;
        for (var i = 0; i < (locations?.Count ?? 0); i++)
        {
            // Ranks follow the address order, so location i goes to the node of rank i.
            this.locations[inventory.Nodes.Order().ElementAt(i)] = locations![i];
        }

        for (var i = 0; i < (tls?.Count ?? 0); i++)
        {
            if (tls![i] is { } options)
            {
                this.tls[inventory.Nodes.Order().ElementAt(i)] = options;
            }
        }

        nodes = [.. inventory.Nodes.Select(CreateNode)];
    }

    /// <summary>With storage: the directory under which each node keeps its files (one folder per port).</summary>
    public string? StorageRoot { get; }

    private MeshNode CreateNode(NodeAddress address)
    {
        var storage = StorageRoot is null ? null : storageFactory(Path.Combine(StorageRoot, address.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var options = Options;
        var hasLocation = locations.TryGetValue(address, out var location);
        var hasTls = tls.TryGetValue(address, out var tlsOptions);
        if (hasLocation || hasTls || markerRetention is not null || openAccess.Contains(address))
        {
            options = new MeshOptions
            {
                ConnectRetryInterval = Options.ConnectRetryInterval,
                ConnectTimeout = Options.ConnectTimeout,
                MaxMessageSize = Options.MaxMessageSize,
                SyncPageSize = Options.SyncPageSize,
                FeedSessionTimeout = Options.FeedSessionTimeout,
                HeartbeatInterval = Options.HeartbeatInterval,
                MissedHeartbeatsBeforeDisabled = Options.MissedHeartbeatsBeforeDisabled,
                ForwardTimeout = Options.ForwardTimeout,
                Datacenter = location?.Datacenter,
                Rack = location?.Rack,
                MarkerRetention = markerRetention ?? Options.MarkerRetention,
                Tls = tlsOptions ?? new MeshTlsOptions(),
                OpenAccess = openAccess.Contains(address),
            };
        }

        var node = new MeshNode(address, inventory, options, storage: storage, product: product);
        var inbox = Channel.CreateUnbounded<MessageReceivedEventArgs>();
        node.MessageReceived += (_, e) => inbox.Writer.TryWrite(e);
        inboxes[node] = inbox;
        return node;
    }

    /// <summary>Stops the node of rank <paramref name="rank"/> and starts a new process-like instance on the same address and storage.</summary>
    public async Task RestartAsync(int rank)
    {
        await StopAsync(rank);
        StartAgain(rank);
    }

    /// <summary>Stops the node of rank <paramref name="rank"/> (see <see cref="StartAgain"/>).</summary>
    public async Task StopAsync(int rank)
    {
        await nodes[rank].DisposeAsync();
        inboxes.Remove(nodes[rank]);
    }

    /// <summary>Whether the node of rank <paramref name="rank"/> ignores the access list when it starts (again) (<see cref="MeshOptions.OpenAccess"/>).</summary>
    public void SetOpenAccess(int rank, bool open)
    {
        if (open)
        {
            openAccess.Add(nodes[rank].Self);
        }
        else
        {
            openAccess.Remove(nodes[rank].Self);
        }
    }

    /// <summary>The TLS options of the node of rank <paramref name="rank"/> when it starts (again).</summary>
    public void SetTls(int rank, MeshTlsOptions options) => tls[nodes[rank].Self] = options;

    /// <summary>Replaces the stopped node of rank <paramref name="rank"/> by a new instance (same address and storage), started.</summary>
    public void StartAgain(int rank)
    {
        nodes[rank] = CreateNode(nodes[rank].Self);
        nodes[rank].Start();
    }

    public static MeshOptions Options { get; } = new()
    {
        ConnectRetryInterval = TimeSpan.FromMilliseconds(50),
        ConnectTimeout = TimeSpan.FromSeconds(2),
        MaxMessageSize = 1024 * 1024,
        SyncPageSize = 64 * 1024,
        FeedSessionTimeout = TimeSpan.FromSeconds(2),
        HeartbeatInterval = TimeSpan.FromMilliseconds(100),
        MissedHeartbeatsBeforeDisabled = 3,
        ForwardTimeout = TimeSpan.FromSeconds(1),
    };

    /// <summary>Nodes in rank order: <c>Nodes[i].Rank == i</c>.</summary>
    public IReadOnlyList<MeshNode> Nodes => nodes;

    public MeshNode this[int rank] => Nodes[rank];

    /// <param name="storageRoot">If given, every node saves its state under it (see <see cref="StorageRoot"/>).</param>
    /// <param name="product">If given, plugged into every node.</param>
    /// <param name="locations">If given, the datacenter and rack of the node of each rank.</param>
    /// <param name="outboundOnly">Ranks of the nodes that only open connections.</param>
    /// <param name="storageFactory">The storage of a node's directory; default <see cref="JsonFileMeshStorage"/>.</param>
    /// <param name="tls">If given, the TLS options of the node of each rank (null: none).</param>
    public static TestMesh Create(
        int count,
        string? storageRoot = null,
        MeshProduct? product = null,
        IReadOnlyList<NodeLocation>? locations = null,
        IReadOnlyList<int>? outboundOnly = null,
        Func<string, MeshStorage>? storageFactory = null,
        TimeSpan? markerRetention = null,
        IReadOnlyList<MeshTlsOptions?>? tls = null) =>
        new([.. FreeLoopbackPorts(count).Select(port => new NodeAddress(IPAddress.Loopback, port))], storageRoot, product, locations, outboundOnly, storageFactory, markerRetention, tls);

    /// <summary>Whether two nodes can be connected (not both outbound-only).</summary>
    public bool CanConnect(MeshNode a, MeshNode b) => !(inventory.OutboundOnly.Contains(a.Self) && inventory.OutboundOnly.Contains(b.Self));

    public void StartAll()
    {
        foreach (var node in Nodes)
        {
            node.Start();
        }
    }

    public async Task WaitUntilFullyConnectedAsync(CancellationToken cancellationToken)
    {
        while (Nodes.Any(n => n.ConnectedPeers.Count != Nodes.Count - 1))
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    /// <summary>Waits until <paramref name="observer"/> sees <paramref name="node"/> in <paramref name="state"/>.</summary>
    public static async Task WaitForStateAsync(MeshNode observer, NodeAddress node, NodeState state, CancellationToken cancellationToken)
    {
        while (observer.GetState(node) != state)
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    /// <summary>
    /// Waits until <paramref name="controller"/> is controller, every other node in <paramref name="group"/>
    /// (default: all) is a slave, and all of them see the same controller.
    /// </summary>
    public Task WaitForControllerAsync(MeshNode controller, CancellationToken cancellationToken) =>
        WaitForControllerAsync(controller, Nodes, cancellationToken);

    public Task WaitForControllerAsync(MeshNode controller, IReadOnlyList<MeshNode> group, CancellationToken cancellationToken) =>
        WaitUntilAsync(
            () => group.All(n => n.Role == (n == controller ? NodeRole.Controller : NodeRole.Slave) && n.Controller == controller.Self),
            cancellationToken);

    /// <summary>Waits until every node sees every other node as active.</summary>
    public async Task WaitUntilAllActiveAsync(CancellationToken cancellationToken)
    {
        foreach (var observer in Nodes)
        {
            foreach (var node in Nodes.Where(n => CanConnect(observer, n)))
            {
                await WaitForStateAsync(observer, node.Self, NodeState.Active, cancellationToken);
            }
        }
    }

    public ValueTask<MessageReceivedEventArgs> ReceiveAsync(MeshNode node, CancellationToken cancellationToken) =>
        inboxes[node].Reader.ReadAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        foreach (var node in Nodes)
        {
            await node.DisposeAsync();
        }

        if (StorageRoot is not null)
        {
            try
            {
                Directory.Delete(StorageRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static int[] FreeLoopbackPorts(int count)
    {
        // Keep every listener open until all ports are known so the ports are distinct.
        TcpListener[] listeners = [.. Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0))];
        try
        {
            foreach (var listener in listeners)
            {
                listener.Start();
            }

            return [.. listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port)];
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        }
    }
}
