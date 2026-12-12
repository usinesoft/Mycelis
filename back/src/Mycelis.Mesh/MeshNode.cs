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
    private readonly Lock roleSync = new();
    private readonly Dictionary<NodeAddress, PeerConnection> connections = [];
    private readonly ConcurrentDictionary<NodeAddress, PeerCounters> counters = new();
    private readonly SemaphoreSlim connectSignal = new(0);
    private readonly CancellationTokenSource lifetime = new();
    private readonly ConcurrentDictionary<TcpClient, Task> clients = new();

    private MeshTopology topology;
    private TcpListener? listener;
    private Task acceptLoop = Task.CompletedTask;
    private Task connectLoop = Task.CompletedTask;
    private Task heartbeatLoop = Task.CompletedTask;
    private int state; // 0 = created, 1 = started, 2 = stopped
    private int role = (int)NodeRole.HomeAlone;
    private long startTimestamp;
    private int inactive; // 0 = active, 1 = inactive (Deactivate)
    private int lastCommandId;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<NodeCommandStatus>> pendingCommands = new();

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
    /// False after <see cref="Deactivate"/>: the node sends no heartbeats and takes no election step, so its peers see
    /// it disabled. It still checks for missed heartbeats, so it sees its peers disabled in turn. Its connections stay open, and it still serves clients and
    /// routes commands.
    /// </summary>
    public bool IsActive => Volatile.Read(ref inactive) == 0;

    /// <summary>This node's role in the controller election; starts as <see cref="NodeRole.HomeAlone"/>.</summary>
    public NodeRole Role => (NodeRole)Volatile.Read(ref role);

    /// <summary>The controller as seen by this node (itself or an active peer reporting it), or null if none.</summary>
    public NodeAddress? Controller
    {
        get
        {
            if (Role == NodeRole.Controller && IsActive)
            {
                return Self;
            }

            return Topology.Peers.FirstOrDefault(p => health.Get(p) is { State: NodeState.Active, Role: NodeRole.Controller });
        }
    }

    public MeshTopology Topology => Volatile.Read(ref topology);

    public int Rank => Topology.SelfRank;

    /// <summary>Liveness of <paramref name="node"/> as seen by this node; for itself, whether it <see cref="IsActive"/>.</summary>
    public NodeState GetState(NodeAddress node) => node == Self ? SelfState : health.Get(node).State;

    private NodeState SelfState => IsActive ? NodeState.Active : NodeState.Disabled;

    /// <summary>
    /// Makes this node inactive (see <see cref="IsActive"/>) and drops its role to <see cref="NodeRole.HomeAlone"/>.
    /// Returns <c>false</c> if it already was inactive.
    /// </summary>
    public bool Deactivate()
    {
        lock (roleSync)
        {
            if (Interlocked.Exchange(ref inactive, 1) == 1)
            {
                return false;
            }
        }

        logger.LogWarning("Node deactivated: heartbeats and election suspended");

        // Out of the mesh, the node holds no role in the election: when activated it competes again from scratch.
        var previous = Role;
        if (previous != NodeRole.HomeAlone)
        {
            TrySetRole(previous, NodeRole.HomeAlone, force: true);
        }

        return true;
    }

    /// <summary>
    /// Makes this node active again and announces it at once to every connected peer; each re-activates it and replies.
    /// Returns <c>false</c> if it already was active.
    /// </summary>
    public bool Activate()
    {
        if (Interlocked.Exchange(ref inactive, 0) == 0)
        {
            return false;
        }

        logger.LogInformation("Node activated: heartbeats and election resumed");
        // Peers disabled us and, while inactive, we disabled them: announce ourselves to every connected peer.
        // Each re-activates us and replies at once, which re-activates it here.
        _ = SendHeartbeatsAsync(activeOnly: false);
        return true;
    }

    /// <summary>
    /// Applies <paramref name="command"/> to <paramref name="target"/>: here if it is this node, otherwise by routing
    /// it over the connection with that peer and waiting up to <see cref="MeshOptions.ForwardTimeout"/> for its answer.
    /// </summary>
    public async Task<NodeCommandStatus> ExecuteCommandAsync(NodeAddress target, NodeCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target == Self)
        {
            return Apply(command);
        }

        if (Topology.RankOf(target) < 0)
        {
            return NodeCommandStatus.UnknownNode;
        }

        PeerConnection? connection;
        lock (sync)
        {
            connections.TryGetValue(target, out connection);
        }

        if (connection is null)
        {
            return NodeCommandStatus.Unreachable;
        }

        var id = (uint)Interlocked.Increment(ref lastCommandId);
        var answer = new TaskCompletionSource<NodeCommandStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingCommands[id] = answer;
        try
        {
            await connection.SendAsync(MessageKind.NodeCommandForward, NodeCommandMessages.SerializeForward(id, command), cancellationToken)
                .ConfigureAwait(false);
            return await answer.Task.WaitAsync(options.ForwardTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Node {Target} did not acknowledge {Command} in time", target, command);
            return NodeCommandStatus.Unreachable;
        }
        catch (Exception ex) when (IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Routing {Command} to {Target} failed: {Reason}", command, target, ex.Message);
            return NodeCommandStatus.Unreachable;
        }
        finally
        {
            pendingCommands.TryRemove(id, out _);
        }
    }

    private NodeCommandStatus Apply(NodeCommand command)
    {
        var changed = command == NodeCommand.Stop ? Deactivate() : Activate();
        return changed ? NodeCommandStatus.Done : NodeCommandStatus.Unchanged;
    }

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

        foreach (var client in clients.Keys)
        {
            client.Dispose();
        }

        await Task.WhenAll(clients.Values).ConfigureAwait(false);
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

    /// <summary>Number of <see cref="MeshClient"/> connections currently served by this node.</summary>
    public int ClientCount => clients.Count;

    /// <summary>The topology as seen by this node, as served to clients.</summary>
    public MeshTopologySnapshot GetTopology()
    {
        var nodes = GetStatus().Select(n => new TopologyNode(
            n.Address,
            n.Rank,
            n.State,
            n.Role));
        return new MeshTopologySnapshot(Self, Metadata.Version, [.. nodes]);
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
            var peerHealth = isSelf ? new PeerHealth(SelfState, Metadata.Version, Role, null) : health.Get(node);
            if (!isSelf && peerHealth.State == NodeState.Disabled)
            {
                // The last role heard from a disabled node is stale: do not report it.
                peerHealth = peerHealth with { Role = null };
            }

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
            if (hello is not null && Handshake.IsClient(hello))
            {
                ServeClient(client);
                return;
            }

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

    private void ServeClient(TcpClient client)
    {
        lock (sync)
        {
            if (lifetime.IsCancellationRequested)
            {
                client.Dispose();
                return;
            }

            // Register before the loop can run, so its removal on exit always finds the entry.
            var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            clients[client] = Task.Run(
                async () =>
                {
                    await registered.Task.ConfigureAwait(false);
                    await ClientLoopAsync(client).ConfigureAwait(false);
                },
                CancellationToken.None);
            registered.SetResult();
        }
    }

    /// <summary>Answers one client's requests, one at a time, until it disconnects.</summary>
    private async Task ClientLoopAsync(TcpClient client)
    {
        var endPoint = client.Client.RemoteEndPoint;
        logger.LogInformation("Client {EndPoint} connected", endPoint);
        try
        {
            var stream = client.GetStream();
            while (true)
            {
                var frame = await MessageFraming.ReadAsync(stream, options.MaxMessageSize, lifetime.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                switch (frame.Length > 0 ? (MessageKind)frame[0] : (MessageKind?)null)
                {
                    case MessageKind.TopologyRequest:
                        await MessageFraming.WriteAsync(stream, MessageKind.TopologyResponse, GetTopology().Serialize(), lifetime.Token)
                            .ConfigureAwait(false);
                        break;

                    case MessageKind.NodeCommandRequest:
                        var result = await ExecuteClientCommandAsync(frame.AsMemory(1)).ConfigureAwait(false);
                        await MessageFraming.WriteAsync(stream, MessageKind.NodeCommandResponse, NodeCommandMessages.SerializeResult(result), lifetime.Token)
                            .ConfigureAwait(false);
                        break;

                    default:
                        logger.LogWarning("Ignored unexpected frame from client {EndPoint}", endPoint);
                        break;
                }
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            logger.LogDebug("Client {EndPoint} connection failed: {Reason}", endPoint, ex.Message);
        }
        finally
        {
            clients.TryRemove(client, out _);
            client.Dispose();
            logger.LogInformation("Client {EndPoint} disconnected", endPoint);
        }
    }

    /// <summary>Resolves the rank of a client's command against this node's topology and runs it.</summary>
    private async Task<NodeCommandResult> ExecuteClientCommandAsync(ReadOnlyMemory<byte> body)
    {
        var nodes = Topology.Nodes;
        if (!NodeCommandMessages.TryParseRequest(body.Span, out var command, out var rank) || rank < 0 || rank >= nodes.Count)
        {
            return new NodeCommandResult(NodeCommandStatus.UnknownNode, null);
        }

        var target = nodes[rank];
        logger.LogInformation("Client command {Command} for {Target} (rank {Rank})", command, target, rank);
        var status = await ExecuteCommandAsync(target, command, lifetime.Token).ConfigureAwait(false);
        return new NodeCommandResult(status, target);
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

            case MessageKind.NodeCommandForward:
                OnForwardedCommand(connection, payload.AsSpan(1));
                break;

            case MessageKind.NodeCommandAck:
                if (NodeCommandMessages.TryParseAck(payload.AsSpan(1), out var id, out var status) && pendingCommands.TryGetValue(id, out var answer))
                {
                    answer.TrySetResult(status);
                }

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

    /// <summary>A peer routes a client's command to this node: apply it and acknowledge.</summary>
    private void OnForwardedCommand(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!NodeCommandMessages.TryParseForward(body, out var id, out var command))
        {
            logger.LogWarning("Ignored invalid command from {Remote}", connection.Remote);
            return;
        }

        logger.LogInformation("Command {Command} routed by {Remote}", command, connection.Remote);
        var ack = NodeCommandMessages.SerializeAck(id, Apply(command));
        _ = AcknowledgeAsync(connection, ack);
    }

    private async Task AcknowledgeAsync(PeerConnection connection, byte[] ack)
    {
        try
        {
            await connection.SendAsync(MessageKind.NodeCommandAck, ack, lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            logger.LogDebug("Command acknowledgement to {Remote} failed: {Reason}", connection.Remote, ex.Message);
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(options.HeartbeatInterval, timeProvider);
        try
        {
            do
            {
                // An inactive node sends nothing and takes no election step, but keeps checking for missed
                // heartbeats: its peers stop sending to it, so its view must not freeze on their last state.
                await SendHeartbeatsToActivePeersAsync().ConfigureAwait(false);

                foreach (var node in health.Sweep())
                {
                    logger.LogWarning("Node {Node} disabled: no heartbeat for {Timeout}", node, health.Timeout);
                    Raise(NodeStateChanged, new NodeStateChangedEventArgs(node, NodeState.Disabled));
                }

                if (IsActive && UpdateRole())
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

    private Task SendHeartbeatsToActivePeersAsync() => SendHeartbeatsAsync(activeOnly: true);

    private Task SendHeartbeatsAsync(bool activeOnly)
    {
        PeerConnection[] targets;
        lock (sync)
        {
            targets = [.. connections.Values.Where(c => !activeOnly || health.IsActive(c.Remote))];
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
        return next != previous && TrySetRole(previous, next);
    }

    /// <summary>
    /// Moves the role from <paramref name="expected"/> to <paramref name="next"/> unless it changed meanwhile, or the
    /// node was deactivated (an election step racing with <see cref="Deactivate"/> must not revive the role).
    /// </summary>
    private bool TrySetRole(NodeRole expected, NodeRole next, bool force = false)
    {
        lock (roleSync)
        {
            if (Role != expected || (!force && !IsActive))
            {
                return false;
            }

            Volatile.Write(ref role, (int)next);
        }

        logger.LogInformation("Role changed from {Previous} to {Current}", expected, next);
        Raise(RoleChanged, new RoleChangedEventArgs(expected, next));
        return true;
    }

    private async Task SendHeartbeatAsync(PeerConnection connection)
    {
        if (!IsActive)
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

    private static bool IsConnectionError(Exception ex) => WireFormat.IsConnectionError(ex);
}
