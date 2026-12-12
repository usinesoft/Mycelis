using System.Collections.Concurrent;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mycelis.Mesh;

/// <summary>
/// A node of the level-0 mesh.
/// <para>
/// It listens for every node and connects to every node with a higher rank. Each pair of nodes shares a single,
/// bidirectional TCP connection, opened by the lower-rank node. The connecting side first sends a handshake
/// carrying its listening address so the accepting side can identify it.
/// </para>
/// <para>
/// A node "joins" when a connection with it is established and "leaves" when that connection closes.
/// Missing outgoing connections are retried every <see cref="MeshOptions.ConnectRetryInterval"/>.
/// </para>
/// <para>
/// Every <see cref="MeshOptions.HeartbeatInterval"/> the node sends a <see cref="HeartbeatMessage"/> to each
/// connected peer it considers <see cref="NodeState.Active"/>. A peer is disabled after
/// <see cref="MeshOptions.MissedHeartbeatsBeforeDisabled"/> intervals without a heartbeat, and is no longer sent
/// heartbeats; it becomes active again when one of its heartbeats arrives. Two triggers keep the mesh from
/// staying silent: both sides send a heartbeat as soon as a connection is established, and a node replies at once
/// to a peer that it re-activates.
/// </para>
/// <para>
/// At each heartbeat cycle the node also takes one step of the controller election (<see cref="ControllerElection"/>);
/// its <see cref="Role"/> travels in its heartbeats.
/// </para>
/// </summary>
public sealed class MeshNode : IAsyncDisposable
{
    private readonly INodeInventory inventory;
    private readonly MeshOptions options;
    private readonly ILogger logger;
    private readonly TimeProvider timeProvider;
    private readonly HeartbeatMonitor health;
    private readonly Lock sync = new();
    private readonly Dictionary<NodeAddress, PeerConnection> connections = [];
    private readonly ConcurrentDictionary<NodeAddress, PeerCounters> counters = new();
    private readonly SemaphoreSlim connectSignal = new(0);
    private readonly CancellationTokenSource lifetime = new();

    private MeshTopology topology;
    private TcpListener? listener;
    private Task acceptLoop = Task.CompletedTask;
    private Task connectLoop = Task.CompletedTask;
    private Task heartbeatLoop = Task.CompletedTask;
    private int state; // 0 = created, 1 = started, 2 = stopped
    private int role = (int)NodeRole.HomeAlone;
    private long startTimestamp;

    public MeshNode(
        NodeAddress self,
        INodeInventory inventory,
        MeshOptions options,
        ILogger<MeshNode>? logger = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(self);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.HeartbeatInterval, TimeSpan.Zero, nameof(options.HeartbeatInterval));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MissedHeartbeatsBeforeDisabled, 1, nameof(options.MissedHeartbeatsBeforeDisabled));

        Self = self;
        this.inventory = inventory;
        this.options = options;
        this.logger = logger ?? NullLogger<MeshNode>.Instance;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        health = new HeartbeatMonitor(this.timeProvider, options.HeartbeatInterval * options.MissedHeartbeatsBeforeDisabled);
        topology = new MeshTopology(self, inventory.Nodes);
    }

    /// <summary>A connection with a node was established.</summary>
    public event EventHandler<NodeEventArgs>? NodeJoined;

    /// <summary>The connection with a node was lost or closed.</summary>
    public event EventHandler<NodeEventArgs>? NodeLeft;

    /// <summary>A message arrived. Handlers run on the peer's receive loop: keep them short.</summary>
    public event EventHandler<MessageReceivedEventArgs>? MessageReceived;

    /// <summary>This node's own role changed (see <see cref="ControllerElection"/>).</summary>
    public event EventHandler<RoleChangedEventArgs>? RoleChanged;

    /// <summary>A peer became active (heartbeats arrive) or disabled (heartbeats missed).</summary>
    public event EventHandler<NodeStateChangedEventArgs>? NodeStateChanged;

    public NodeAddress Self { get; }

    /// <summary>Metadata shared by all nodes; its version travels in every heartbeat.</summary>
    public MeshMetadata Metadata { get; } = MeshMetadata.Initial;

    /// <summary>
    /// Test hook simulating a frozen process: no heartbeats are sent and missed heartbeats are not checked.
    /// </summary>
    internal bool IsPaused { get; set; }

    /// <summary>This node's role in the controller election; starts as <see cref="NodeRole.HomeAlone"/>.</summary>
    public NodeRole Role => (NodeRole)Volatile.Read(ref role);

    /// <summary>The controller as seen by this node (itself or an active peer reporting it), or null if none.</summary>
    public NodeAddress? Controller
    {
        get
        {
            if (Role == NodeRole.Controller)
            {
                return Self;
            }

            return Topology.Peers.FirstOrDefault(p => health.Get(p) is { State: NodeState.Active, Role: NodeRole.Controller });
        }
    }

    public MeshTopology Topology => Volatile.Read(ref topology);

    public int Rank => Topology.SelfRank;

    /// <summary>Liveness of <paramref name="node"/> as seen by this node; always active for itself.</summary>
    public NodeState GetState(NodeAddress node) => node == Self ? NodeState.Active : health.Get(node).State;

    public IReadOnlyCollection<NodeAddress> ConnectedPeers
    {
        get
        {
            lock (sync)
            {
                return [.. connections.Keys];
            }
        }
    }

    /// <summary>Starts listening and connecting.</summary>
    public void Start()
    {
        if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
        {
            throw new InvalidOperationException("The mesh node can only be started once.");
        }

        startTimestamp = timeProvider.GetTimestamp();
        listener = new TcpListener(Self.ToEndPoint());
        listener.Start();
        inventory.Changed += OnInventoryChanged;

        acceptLoop = Task.Run(() => AcceptLoopAsync(lifetime.Token));
        connectLoop = Task.Run(() => ConnectLoopAsync(lifetime.Token));
        heartbeatLoop = Task.Run(() => HeartbeatLoopAsync(lifetime.Token));

        logger.LogInformation("Mesh node {Self} listening, rank {Rank} of {Count}", Self, Rank, Topology.Nodes.Count);
    }

    /// <summary>Starts the node and keeps it running until <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Start();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await StopAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref state, 2) != 1)
        {
            return;
        }

        inventory.Changed -= OnInventoryChanged;
        await lifetime.CancelAsync().ConfigureAwait(false);
        listener?.Stop();
        await Task.WhenAll(acceptLoop, connectLoop, heartbeatLoop).ConfigureAwait(false);

        PeerConnection[] open;
        lock (sync)
        {
            open = [.. connections.Values];
        }

        foreach (var connection in open)
        {
            connection.Close();
        }

        await Task.WhenAll(open.Select(c => c.ReceiveTask)).ConfigureAwait(false);
        logger.LogInformation("Mesh node {Self} stopped", Self);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>Sends a message to one peer. Returns <c>false</c> if the peer is not connected or the send failed.</summary>
    public async Task<bool> SendAsync(NodeAddress peer, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peer);
        if ((long)payload.Length + 1 > options.MaxMessageSize)
        {
            throw new ArgumentException($"Payload of {payload.Length} bytes exceeds the limit of {options.MaxMessageSize - 1} bytes.", nameof(payload));
        }

        PeerConnection? connection;
        lock (sync)
        {
            connections.TryGetValue(peer, out connection);
        }

        if (connection is null)
        {
            return false;
        }

        try
        {
            await connection.SendAsync(MessageKind.Data, payload, cancellationToken).ConfigureAwait(false);
            connection.Counters.OnSent(payload.Length);
            return true;
        }
        catch (Exception ex) when (IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Send to {Peer} failed", peer);
            return false;
        }
    }

    /// <summary>Sends a message to every connected peer. Returns the number of peers it was delivered to.</summary>
    public async Task<int> BroadcastAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        var results = await Task.WhenAll(ConnectedPeers.Select(p => SendAsync(p, payload, cancellationToken))).ConfigureAwait(false);
        return results.Count(delivered => delivered);
    }

    /// <summary>Snapshot of every known node, in rank order.</summary>
    public IReadOnlyList<NodeStatus> GetStatus()
    {
        var current = Topology;
        Dictionary<NodeAddress, PeerConnection> open;
        lock (sync)
        {
            open = new Dictionary<NodeAddress, PeerConnection>(connections);
        }

        return [.. current.Nodes.Select((node, rank) =>
        {
            open.TryGetValue(node, out var connection);
            counters.TryGetValue(node, out var c);
            var isSelf = node == Self;
            var peerHealth = isSelf ? new PeerHealth(NodeState.Active, Metadata.Version, Role, null) : health.Get(node);
            return new NodeStatus(
                node,
                rank,
                isSelf,
                connection is not null,
                connection?.Direction ?? ConnectionDirection.None,
                peerHealth.State,
                peerHealth.MetadataVersion,
                peerHealth.Role,
                peerHealth.SinceLastHeartbeat,
                c?.MessagesSent ?? 0,
                c?.MessagesReceived ?? 0,
                c?.BytesSent ?? 0,
                c?.BytesReceived ?? 0,
                c?.HeartbeatsSent ?? 0,
                c?.HeartbeatsReceived ?? 0);
        })];
    }

    private void OnInventoryChanged(object? sender, EventArgs e)
    {
        var updated = new MeshTopology(Self, inventory.Nodes);
        Volatile.Write(ref topology, updated);
        logger.LogInformation("Inventory changed: {Self} is now rank {Rank} of {Count}", Self, updated.SelfRank, updated.Nodes.Count);

        PeerConnection[] stale;
        lock (sync)
        {
            stale = [.. connections.Values.Where(c => updated.RankOf(c.Remote) < 0)];
        }

        foreach (var connection in stale)
        {
            connection.Close();
        }

        connectSignal.Release();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener!.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                logger.LogWarning(ex, "Accept failed");
                continue;
            }

            _ = Task.Run(() => AcceptPeerAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task AcceptPeerAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            client.NoDelay = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);

            var hello = await MessageFraming.ReadAsync(client.GetStream(), Handshake.MaxSize, timeout.Token).ConfigureAwait(false);
            if (hello is null || !Handshake.TryParse(hello, out var remote))
            {
                logger.LogWarning("Rejected connection from {EndPoint}: invalid handshake", client.Client.RemoteEndPoint);
                client.Dispose();
                return;
            }

            if (remote == Self || Topology.RankOf(remote) < 0)
            {
                logger.LogWarning("Rejected connection from {Remote}: not in the node inventory", remote);
                client.Dispose();
                return;
            }

            Register(remote, client, ConnectionDirection.Incoming);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            logger.LogDebug(ex, "Incoming connection failed during handshake");
            client.Dispose();
        }
    }

    private async Task ConnectLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var missing = Topology.OutgoingPeers.Where(peer => !IsConnected(peer));
            await Task.WhenAll(missing.Select(peer => ConnectAsync(peer, cancellationToken))).ConfigureAwait(false);

            try
            {
                await connectSignal.WaitAsync(options.ConnectRetryInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ConnectAsync(NodeAddress peer, CancellationToken cancellationToken)
    {
        var client = new TcpClient(peer.Address.AddressFamily) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);

            await client.ConnectAsync(peer.ToEndPoint(), timeout.Token).ConfigureAwait(false);
            await MessageFraming.WriteAsync(client.GetStream(), Handshake.Create(Self), timeout.Token).ConfigureAwait(false);
            Register(peer, client, ConnectionDirection.Outgoing);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            logger.LogDebug("Could not connect to {Peer}: {Reason}", peer, ex.Message);
            client.Dispose();
        }
    }

    private bool IsConnected(NodeAddress peer)
    {
        lock (sync)
        {
            return connections.ContainsKey(peer);
        }
    }

    private void Register(NodeAddress remote, TcpClient client, ConnectionDirection direction)
    {
        var connection = new PeerConnection(remote, client, direction, counters.GetOrAdd(remote, _ => new PeerCounters()));
        PeerConnection? previous;

        lock (sync)
        {
            if (lifetime.IsCancellationRequested)
            {
                connection.Close();
                return;
            }

            connections.TryGetValue(remote, out previous);
            connections[remote] = connection;
            var isNewPeer = previous is null;
            connection.ReceiveTask = Task.Run(() => ReceiveLoopAsync(connection, isNewPeer), CancellationToken.None);
        }

        if (previous is not null)
        {
            // The newest connection wins (e.g. the peer restarted and reconnected before we noticed).
            logger.LogDebug("Replaced existing connection with {Remote}", remote);
            previous.Close();
        }
    }

    private async Task ReceiveLoopAsync(PeerConnection connection, bool isNewPeer)
    {
        if (isNewPeer)
        {
            logger.LogInformation("Node {Remote} joined ({Direction})", connection.Remote, connection.Direction);
            Raise(NodeJoined, new NodeEventArgs(connection.Remote));
        }

        // Announce ourselves at once on every new connection, whatever state we hold for the peer: otherwise two
        // nodes that disabled each other would never send each other a heartbeat again.
        _ = SendHeartbeatAsync(connection);

        try
        {
            while (true)
            {
                var payload = await MessageFraming.ReadAsync(connection.Stream, options.MaxMessageSize, connection.Token).ConfigureAwait(false);
                if (payload is null)
                {
                    break;
                }

                Dispatch(connection, payload);
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (!connection.Token.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Connection with {Remote} failed", connection.Remote);
            }
        }
        finally
        {
            Unregister(connection);
        }
    }

    private void Dispatch(PeerConnection connection, byte[] payload)
    {
        if (payload.Length == 0)
        {
            logger.LogWarning("Ignored empty frame from {Remote}", connection.Remote);
            return;
        }

        switch ((MessageKind)payload[0])
        {
            case MessageKind.Data:
                connection.Counters.OnReceived(payload.Length - 1);
                Raise(MessageReceived, new MessageReceivedEventArgs(connection.Remote, payload.AsMemory(1)));
                break;

            case MessageKind.Heartbeat:
                OnHeartbeat(connection, payload.AsSpan(1));
                break;

            default:
                logger.LogWarning("Ignored frame of unknown kind {Kind} from {Remote}", payload[0], connection.Remote);
                break;
        }
    }

    private void OnHeartbeat(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!HeartbeatMessage.TryParse(body, out var heartbeat) || heartbeat.Sender != connection.Remote)
        {
            logger.LogWarning("Ignored invalid heartbeat from {Remote}", connection.Remote);
            return;
        }

        connection.Counters.OnHeartbeatReceived();
        if (health.OnHeartbeat(connection.Remote, heartbeat.MetadataVersion, heartbeat.Role))
        {
            logger.LogInformation("Node {Remote} is active (metadata version {Version})", connection.Remote, heartbeat.MetadataVersion);
            Raise(NodeStateChanged, new NodeStateChangedEventArgs(connection.Remote, NodeState.Active));

            // We stopped sending to this peer while it was disabled, so it may have disabled us too: reply now.
            _ = SendHeartbeatAsync(connection);
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(options.HeartbeatInterval, timeProvider);
        try
        {
            do
            {
                if (IsPaused)
                {
                    continue;
                }

                await SendHeartbeatsToActivePeersAsync().ConfigureAwait(false);

                foreach (var node in health.Sweep())
                {
                    logger.LogWarning("Node {Node} disabled: no heartbeat for {Timeout}", node, health.Timeout);
                    Raise(NodeStateChanged, new NodeStateChangedEventArgs(node, NodeState.Disabled));
                }

                if (UpdateRole())
                {
                    // Announce the new role now rather than at the next cycle.
                    await SendHeartbeatsToActivePeersAsync().ConfigureAwait(false);
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private Task SendHeartbeatsToActivePeersAsync()
    {
        PeerConnection[] targets;
        lock (sync)
        {
            targets = [.. connections.Values.Where(c => health.IsActive(c.Remote))];
        }

        return Task.WhenAll(targets.Select(SendHeartbeatAsync));
    }

    /// <summary>Applies one step of the controller election. Returns <c>true</c> if this node's role changed.</summary>
    private bool UpdateRole()
    {
        var current = Topology;

        // Startup grace: a peer not heard from yet may simply not be connected yet. Without this, nodes started
        // together each see no active peer and all promote themselves.
        var startingUp = timeProvider.GetElapsedTime(startTimestamp) <= health.Timeout;
        if (startingUp && current.Peers.Any(p => health.Get(p).SinceLastHeartbeat is null))
        {
            return false;
        }

        var activePeers = current.Peers
            .Select(peer => (Peer: peer, Health: health.Get(peer)))
            .Where(p => p.Health.State == NodeState.Active)
            .ToList();

        List<Contender> contenders =
        [
            new(Self, current.SelfRank, Metadata.Version),
            .. activePeers.Select(p => new Contender(p.Peer, current.RankOf(p.Peer), p.Health.MetadataVersion ?? 0)),
        ];

        var isInPosition = ControllerElection.InPosition(contenders) == Self;
        var allActivePeersAreSlaves = activePeers.All(p => p.Health.Role == NodeRole.Slave);

        var previous = Role;
        var next = ControllerElection.NextRole(previous, activePeers.Count > 0, isInPosition, allActivePeersAreSlaves);
        if (next == previous)
        {
            return false;
        }

        Volatile.Write(ref role, (int)next);
        logger.LogInformation("Role changed from {Previous} to {Current}", previous, next);
        Raise(RoleChanged, new RoleChangedEventArgs(previous, next));
        return true;
    }

    private async Task SendHeartbeatAsync(PeerConnection connection)
    {
        if (IsPaused)
        {
            return;
        }

        try
        {
            var heartbeat = new HeartbeatMessage(Self, Metadata.Version, Role).Serialize();
            await connection.SendAsync(MessageKind.Heartbeat, heartbeat, lifetime.Token).ConfigureAwait(false);
            connection.Counters.OnHeartbeatSent();
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            logger.LogDebug("Heartbeat to {Remote} failed: {Reason}", connection.Remote, ex.Message);
        }
    }

    private void Unregister(PeerConnection connection)
    {
        bool removed;
        lock (sync)
        {
            removed = connections.TryGetValue(connection.Remote, out var current)
                && ReferenceEquals(current, connection)
                && connections.Remove(connection.Remote);
        }

        connection.Close();

        if (removed)
        {
            logger.LogInformation("Node {Remote} left", connection.Remote);
            Raise(NodeLeft, new NodeEventArgs(connection.Remote));
        }
    }

    private void Raise<T>(EventHandler<T>? handler, T args)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(this, args);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A mesh event handler threw");
        }
    }

    private static bool IsConnectionError(Exception ex) =>
        ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidDataException;
}
