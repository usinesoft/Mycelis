using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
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
public sealed partial class MeshNode : IAsyncDisposable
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

    /// <summary>TLS of every connection (<see cref="MeshOptions.Tls"/>), loaded at <see cref="Start"/>; null without.</summary>
    private MeshTls? tls;

    /// <summary>The last TLS failure logged per peer, so a connect retried every second logs it once.</summary>
    private readonly ConcurrentDictionary<NodeAddress, string> tlsFailures = new();
    private Task acceptLoop = Task.CompletedTask;
    private Task connectLoop = Task.CompletedTask;
    private Task heartbeatLoop = Task.CompletedTask;
    private int state; // 0 = created, 1 = started, 2 = stopped
    private int role = (int)NodeRole.HomeAlone;
    private long startTimestamp;
    private int inactive; // 0 = active, 1 = inactive (Deactivate)
    private int lastRequestId;
    private long lastMetadataPull;
    private MeshMetadata metadata = MeshMetadata.Initial;
    private readonly Lock metadataSync = new();

    // Collection changes run one at a time on the controller: propose, wait for a majority, commit.
    private readonly SemaphoreSlim changeGate = new(1, 1);

    // The node this one follows (votes for) in the election, sent in heartbeats; null when it has no active peer.
    private NodeAddress? leader;

    // The last proposal this node accepted (under metadataSync): it refuses another controller's proposal for the
    // same version until the first controller had time to commit it.
    private (long Version, NodeAddress From, long Timestamp)? acceptedProposal;

    // Requests routed to a peer (node commands, collection changes), by id; completed with the ack body after the id.
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<byte[]>> pendingRequests = new();

    public MeshNode(
        NodeAddress self,
        INodeInventory inventory,
        MeshOptions options,
        ILogger<MeshNode>? logger = null,
        TimeProvider? timeProvider = null,
        Func<string, string?, CollectionStore>? storeFactory = null,
        MeshStorage? storage = null,
        MeshProduct? product = null)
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
        var factory = storeFactory ?? ((_, _) => new MemoryCollectionStore());

        // The mesh's own collections (the access list) live in its own store, whatever the product's.
        this.storeFactory = (name, settings) => MeshAccess.IsReserved(name) ? new MemoryCollectionStore() : factory(name, settings);
        this.storage = storage;
        this.product = product;
        Location = new NodeLocation(options.Datacenter, options.Rack);
        health = new HeartbeatMonitor(this.timeProvider, options.HeartbeatInterval * options.MissedHeartbeatsBeforeDisabled);
        topology = new MeshTopology(self, inventory.Nodes, inventory.OutboundOnly);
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

    /// <summary>Whether the node's connections use TLS (<see cref="MeshOptions.Tls"/>), once started.</summary>
    public bool UsesTls => tls is not null;

    /// <summary>Where this node runs (<see cref="MeshOptions.Datacenter"/>, <see cref="MeshOptions.Rack"/>), sent in its heartbeats.</summary>
    public NodeLocation Location { get; }

    /// <summary>
    /// Metadata shared by all nodes; its version travels in every heartbeat. Only the controller changes it; the other
    /// nodes receive it from the controller's push, or ask a peer whose heartbeat shows a newer version.
    /// </summary>
    public MeshMetadata Metadata => Volatile.Read(ref metadata);

    /// <summary>This node's metadata changed: it applied a change as controller, or received a newer version.</summary>
    public event EventHandler<MetadataChangedEventArgs>? MetadataChanged;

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
        Volatile.Write(ref leader, null);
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
        TakeOverAgain();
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

        var ack = await RequestFromPeerAsync(
            connection, MessageKind.NodeCommandForward, id => NodeCommandMessages.SerializeForward(id, command), cancellationToken)
            .ConfigureAwait(false);
        return ack is [var status] && status <= (byte)NodeCommandStatus.Unreachable
            ? (NodeCommandStatus)status
            : NodeCommandStatus.Unreachable;
    }

    /// <summary>
    /// Applies a collection change: here if this node is the controller, otherwise by routing it to the controller it
    /// sees and waiting up to <see cref="MeshOptions.ForwardTimeout"/> for its answer.
    /// </summary>
    public async Task<CollectionChangeResult> ExecuteCollectionChangeAsync(CollectionChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var controller = Controller;
        if (controller == Self)
        {
            return await ApplyCollectionChangeAsync(change, cancellationToken).ConfigureAwait(false);
        }

        if (controller is null)
        {
            return new CollectionChangeResult(CollectionChangeStatus.NoController, Metadata.Version, null);
        }

        PeerConnection? connection;
        lock (sync)
        {
            connections.TryGetValue(controller, out connection);
        }

        var ack = connection is null
            ? null
            : await RequestFromPeerAsync(
                connection, MessageKind.CollectionChangeForward, id => CollectionChangeMessages.SerializeForward(id, change), cancellationToken)
                .ConfigureAwait(false);

        return ack is not null && CollectionChangeMessages.TryParseAckBody(ack, out var status, out var version, out var message)
            ? new CollectionChangeResult(status, version, controller, message)
            : new CollectionChangeResult(CollectionChangeStatus.Unreachable, Metadata.Version, controller);
    }

    /// <summary>
    /// The controller's side of a collection change: propose the new metadata to the active peers, and commit it
    /// (apply it here and push it to the peers) only once a majority of all the nodes, this one included, accepted it.
    /// A controller cut off from the majority, which still believes it is controller, can therefore change nothing.
    /// </summary>
    private async Task<CollectionChangeResult> ApplyCollectionChangeAsync(CollectionChange change, CancellationToken cancellationToken)
    {
        await changeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Role != NodeRole.Controller || !IsActive)
            {
                return new CollectionChangeResult(CollectionChangeStatus.NotController, Metadata.Version, null);
            }

            if (change.IsCertificateChange)
            {
                return await ApplyCertificateChangeAsync(change, cancellationToken).ConfigureAwait(false);
            }

            if (change.Operation == CollectionOperation.Add && product is not null && !MeshAccess.IsReserved(change.Name.Trim()))
            {
                // The product completes the settings here, once: every node then creates the store from the same ones.
                string? settings;
                try
                {
                    settings = product.PrepareSettings(this, change.Name.Trim(), change.Settings);
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException)
                {
                    return new CollectionChangeResult(CollectionChangeStatus.InvalidSettings, Metadata.Version, Self, ex.Message);
                }

                change = change with { Settings = settings };
            }

            SecretKeyWrap? newKey = null;
            if (change.Operation == CollectionOperation.Add && PrepareSecretCollection(change.Name.Trim(), out newKey) is { } refused)
            {
                return new CollectionChangeResult(CollectionChangeStatus.InvalidSettings, Metadata.Version, Self, refused);
            }

            var current = Metadata;
            var status = current.TryApply(change, ActiveNodes(), out var proposed);
            if (proposed is null)
            {
                return new CollectionChangeResult(status, current.Version, Self);
            }

            if (newKey is not null)
            {
                // The first secret collection brings the key of all of them, committed with it.
                proposed = proposed.WithSecretKey(newKey);
            }

            var outcome = await CommitAsync(proposed, cancellationToken).ConfigureAwait(false);
            if (outcome != CollectionChangeStatus.Done)
            {
                logger.LogWarning("{Operation} {Name} not applied: {Outcome}", change.Operation, change.Name, outcome);
                return new CollectionChangeResult(outcome, Metadata.Version, outcome == CollectionChangeStatus.NoQuorum ? Self : null);
            }

            logger.LogInformation("Metadata v{Version}: {Operation} {Name}{NewName}{Master}", proposed.Version, change.Operation, change.Name,
                change.NewName is null ? "" : " -> " + change.NewName,
                change.Operation == CollectionOperation.Add ? ", master " + proposed.MasterOf(change.Name.Trim()) : "");
            return new CollectionChangeResult(status, proposed.Version, Self);
        }
        finally
        {
            changeGate.Release();
        }
    }

    /// <summary>
    /// Proposes <paramref name="proposed"/> and, once a majority accepted it, applies it here and pushes it to the active
    /// peers. Returns Done, NoQuorum (nothing changed) or NotController (newer metadata arrived meanwhile). Call under
    /// <see cref="changeGate"/>.
    /// </summary>
    private async Task<CollectionChangeStatus> CommitAsync(MeshMetadata proposed, CancellationToken cancellationToken)
    {
        if (!await ProposeAsync(proposed, cancellationToken).ConfigureAwait(false))
        {
            logger.LogWarning("Metadata v{Version} not accepted by a majority", proposed.Version);
            return CollectionChangeStatus.NoQuorum;
        }

        lock (metadataSync)
        {
            if (Metadata.Version >= proposed.Version)
            {
                // Newer metadata arrived meanwhile: another controller was elected.
                return CollectionChangeStatus.NotController;
            }

            if (!TrySaveMetadata(proposed))
            {
                return CollectionChangeStatus.StorageFailed;
            }

            Volatile.Write(ref metadata, proposed);
        }

        ReconcileStores();
        Raise(MetadataChanged, new MetadataChangedEventArgs(proposed, Self));
        await PushMetadataAsync(proposed).ConfigureAwait(false);
        return CollectionChangeStatus.Done;
    }

    /// <summary>This node and its active peers, in rank order: the nodes that can be collection masters.</summary>
    private NodeAddress[] ActiveNodes() =>
        [.. Topology.Nodes.Where(n => n == Self || health.IsActive(n))];

    /// <summary>
    /// The controller's side of master distribution, run at every heartbeat cycle: if a master is down, or the masters
    /// are uneven over the active nodes, commit a rebalanced metadata. A master goes only to a node that holds the data
    /// (<see cref="MeshMetadata.Rebalance(IReadOnlyList{NodeAddress}, Func{string, NodeAddress, CopyState?}?, long)"/>,
    /// from the nodes' content, read only when something would move). Skipped while a change is under way.
    /// </summary>
    private async Task RebalanceMastersAsync()
    {
        if (Role != NodeRole.Controller || !IsActive || Metadata.Rebalance(ActiveNodes()) is null)
        {
            return;
        }

        IReadOnlyDictionary<NodeAddress, NodeContent?> content;
        try
        {
            content = await ReadAllContentAsync(options.ForwardTimeout, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        CopyState? CopyOf(string collection, NodeAddress node) =>
            content.GetValueOrDefault(node)?.Data.FirstOrDefault(d => d.Name == collection) is { } status
                ? new CopyState(status.Version, status.Lineage.Count > 0 ? status.Lineage[^1] : null)
                : null;

        if (!await changeGate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (Role != NodeRole.Controller || !IsActive || Metadata.Rebalance(ActiveNodes(), CopyOf, options.RebalanceMaxLag) is not { } proposed)
            {
                return;
            }

            var before = Metadata;
            var moved = before.Collections.Where(c => before.MasterOf(c) != proposed.MasterOf(c)).ToList();
            if (await CommitAsync(proposed, lifetime.Token).ConfigureAwait(false) == CollectionChangeStatus.Done)
            {
                logger.LogInformation("Metadata v{Version}: masters rebalanced ({Moves})", proposed.Version,
                    string.Join(", ", moved.Select(c => $"{c} -> {proposed.MasterOf(c)}")));
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            changeGate.Release();
        }
    }

    /// <summary>
    /// Sends <paramref name="proposed"/> to every active peer and returns <c>true</c> as soon as enough of them accepted
    /// it to make, with this node, a majority of all the nodes; <c>false</c> if they did not within <see cref="MeshOptions.ForwardTimeout"/>.
    /// </summary>
    private async Task<bool> ProposeAsync(MeshMetadata proposed, CancellationToken cancellationToken)
    {
        var needed = ControllerElection.Quorum(Topology.Nodes.Count) - 1;
        PeerConnection[] targets;
        lock (sync)
        {
            targets = [.. connections.Values.Where(c => health.IsActive(c.Remote))];
        }

        var body = proposed.Serialize();
        var answers = targets
            .Select(c => RequestFromPeerAsync(c, MessageKind.MetadataProposal, id => WithId(id, body), cancellationToken))
            .ToList();

        var accepted = 0;
        while (accepted < needed && answers.Count > 0)
        {
            var answer = await Task.WhenAny(answers).ConfigureAwait(false);
            answers.Remove(answer);
            if (await answer.ConfigureAwait(false) is [1])
            {
                accepted++;
            }
        }

        return accepted >= needed;
    }

    /// <summary>
    /// A peer proposes new metadata. Accepted only from the node this one follows, if it is newer than ours, and if no
    /// other node's proposal for that version was accepted within <see cref="MeshOptions.ForwardTimeout"/> (it may
    /// still be committed). An accepted proposal is not applied: the controller's push commits it.
    /// </summary>
    private bool AcceptProposal(MeshMetadata proposed, NodeAddress from)
    {
        if (!IsActive || Volatile.Read(ref leader) != from)
        {
            return false;
        }

        lock (metadataSync)
        {
            var now = timeProvider.GetTimestamp();
            if (proposed.Version <= Metadata.Version
                || (acceptedProposal is { } previous
                    && previous.From != from
                    && previous.Version >= proposed.Version
                    && timeProvider.GetElapsedTime(previous.Timestamp, now) < options.ForwardTimeout))
            {
                return false;
            }

            acceptedProposal = (proposed.Version, from, now);
            return true;
        }
    }

    private void OnMetadataProposal(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (body.Length < sizeof(uint) || !MeshMetadata.TryParse(body[sizeof(uint)..], out var proposed))
        {
            logger.LogWarning("Ignored invalid metadata proposal from {Remote}", connection.Remote);
            return;
        }

        var accepted = AcceptProposal(proposed, connection.Remote);
        if (!accepted)
        {
            logger.LogInformation("Refused metadata v{Version} proposed by {Remote}", proposed.Version, connection.Remote);
        }

        _ = SendQuietlyAsync(connection, MessageKind.MetadataProposalAck, WithId(BinaryPrimitives.ReadUInt32LittleEndian(body), [accepted ? (byte)1 : (byte)0]));
    }

    private static byte[] WithId(uint id, ReadOnlySpan<byte> body)
    {
        var buffer = new byte[sizeof(uint) + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, id);
        body.CopyTo(buffer.AsSpan(sizeof(uint)));
        return buffer;
    }

    private Task PushMetadataAsync(MeshMetadata pushed)
    {
        PeerConnection[] targets;
        lock (sync)
        {
            targets = [.. connections.Values.Where(c => health.IsActive(c.Remote))];
        }

        var body = pushed.Serialize();
        return Task.WhenAll(targets.Select(c => SendQuietlyAsync(c, MessageKind.Metadata, body)));
    }

    /// <summary>Adopts <paramref name="received"/> if it is newer than this node's metadata.</summary>
    private void AdoptMetadata(MeshMetadata received, NodeAddress source)
    {
        // Whether adopted or not, the sender holds that version: its heartbeat may still say less.
        health.NoteMetadataVersion(source, received.Version);

        lock (metadataSync)
        {
            if (received.Version <= Metadata.Version || !TrySaveMetadata(received))
            {
                return;
            }

            Volatile.Write(ref metadata, received);
        }

        logger.LogInformation("Metadata v{Version} received from {Source} ({Count} collections)", received.Version, source, received.Collections.Count);
        ReconcileStores();
        Raise(MetadataChanged, new MetadataChangedEventArgs(received, source));
    }

    /// <summary>
    /// Sends a request with a fresh id to <paramref name="connection"/>'s peer and waits for the ack carrying that id.
    /// Returns the ack body after the id, or null if the peer did not answer in time (<see cref="MeshOptions.ForwardTimeout"/>
    /// unless <paramref name="timeout"/> is given) or the connection failed.
    /// </summary>
    private async Task<byte[]?> RequestFromPeerAsync(
        PeerConnection connection, MessageKind kind, Func<uint, byte[]> body, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var id = (uint)Interlocked.Increment(ref lastRequestId);
        var answer = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingRequests[id] = answer;
        try
        {
            await connection.SendAsync(kind, body(id), cancellationToken).ConfigureAwait(false);
            return await answer.Task.WaitAsync(timeout ?? options.ForwardTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("{Remote} did not answer {Kind} in time", connection.Remote, kind);
            return null;
        }
        catch (Exception ex) when (IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("{Kind} to {Remote} failed: {Reason}", kind, connection.Remote, ex.Message);
            return null;
        }
        finally
        {
            pendingRequests.TryRemove(id, out _);
        }
    }

    private Task SendQuietlyAsync(PeerConnection connection, MessageKind kind, byte[] body) =>
        SendQuietlyAsync(connection, kind, ReadOnlyMemory<byte>.Empty, body);

    /// <summary>Sends <paramref name="prefix"/> then <paramref name="body"/> as one frame body; both are read once it completes.</summary>
    private async Task SendQuietlyAsync(PeerConnection connection, MessageKind kind, ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> body)
    {
        try
        {
            await connection.SendAsync(kind, prefix, body, lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            logger.LogDebug("{Kind} to {Remote} failed: {Reason}", kind, connection.Remote, ex.Message);
        }
    }

    /// <summary>A request id as the first bytes of a frame body.</summary>
    private static byte[] IdPrefix(uint id)
    {
        var prefix = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, id);
        return prefix;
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

        tls = MeshTls.Create(options.Tls);
        secrets = SecretKeys.Create(options.Tls);
        if (tls is not null)
        {
            logger.LogInformation("TLS on: certificate {Thumbprint}, valid until {NotAfter:yyyy-MM-dd}", tls.Thumbprint, tls.NotAfter);
            if (tls.NotAfter < DateTime.Now.AddDays(30))
            {
                logger.LogWarning("The mesh certificate expires on {NotAfter:yyyy-MM-dd} (not checked between nodes, but replace it in time)", tls.NotAfter);
            }
        }

        Restore();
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
        EndSyncSessions();
        EndFeeds();
        foreach (var state in stores.Values)
        {
            lock (state.Sync)
            {
                state.Store.Dispose();
            }
        }

        storage?.Dispose();
        tls?.Dispose();
        secrets?.Dispose();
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
            n.Role,
            n.Location,
            n.IsOutboundOnly));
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
            var peerHealth = isSelf ? new PeerHealth(SelfState, Metadata.Version, Role, null, Location: Location) : health.Get(node);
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
                c?.HeartbeatsReceived ?? 0,
                peerHealth.Location,
                current.IsOutboundOnly(node));
        })];
    }

    private void OnInventoryChanged(object? sender, EventArgs e)
    {
        var updated = new MeshTopology(Self, inventory.Nodes, inventory.OutboundOnly);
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
        Stream? stream = null;
        try
        {
            client.NoDelay = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);

            // TLS or not is seen from the first bytes, before the handshake frame tells a peer from a client.
            var startsWithTls = await MeshTls.StartsWithTlsAsync(client.Client, timeout.Token).ConfigureAwait(false);
            if (startsWithTls is null)
            {
                client.Dispose();
                return;
            }

            if (startsWithTls.Value && tls is null)
            {
                logger.LogWarning("Rejected a TLS connection from {EndPoint}: this node does not use TLS (Mesh:Tls)", client.Client.RemoteEndPoint);
                client.Dispose();
                return;
            }

            stream = startsWithTls.Value ? await tls!.AcceptAsync(client.GetStream(), timeout.Token).ConfigureAwait(false) : client.GetStream();
            var hello = await MessageFraming.ReadAsync(stream, Handshake.MaxSize, timeout.Token).ConfigureAwait(false);
            if (hello is not null && Handshake.IsClient(hello, out var multiplexed, out var token))
            {
                if (tls is not null && !startsWithTls.Value)
                {
                    logger.LogInformation("Refused client {EndPoint}: it connected without TLS, which this mesh uses", client.Client.RemoteEndPoint);
                    await RefuseClientAsync(client, multiplexed, "This mesh uses TLS: connect with TLS (MeshClientOptions.UseTls, --tls in the CLIs).").ConfigureAwait(false);
                    return;
                }

                ServeClient(client, stream, multiplexed, new ClientSession(token));
                return;
            }

            if (hello is null || !Handshake.TryParse(hello, out var remote))
            {
                logger.LogWarning("Rejected connection from {EndPoint}: invalid handshake", client.Client.RemoteEndPoint);
                Close();
                return;
            }

            if (remote == Self || Topology.RankOf(remote) < 0)
            {
                logger.LogWarning("Rejected connection from {Remote}: not in the node inventory", remote);
                Close();
                return;
            }

            if (tls is not null && !startsWithTls.Value)
            {
                LogTlsFailure(remote, "it connected without TLS, which this mesh uses (Mesh:Tls on every node)");
                Close();
                return;
            }

            if (tls is not null && !tls.IsMeshCertificate(((SslStream)stream).RemoteCertificate))
            {
                LogTlsFailure(remote, "it presented no certificate (the same Mesh:Tls certificate on every node)");
                Close();
                return;
            }

            tlsFailures.TryRemove(remote, out _);
            Register(remote, client, stream, ConnectionDirection.Incoming);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (ex is System.Security.Authentication.AuthenticationException)
            {
                // A peer with another certificate (or a client that gave one) fails here: its address is not known yet.
                logger.LogWarning("TLS handshake with {EndPoint} failed: {Reason}", client.Client.RemoteEndPoint, ex.Message);
            }
            else
            {
                logger.LogDebug(ex, "Incoming connection failed during handshake");
            }

            Close();
        }

        void Close()
        {
            stream?.Dispose();
            client.Dispose();
        }
    }

    /// <summary>
    /// Tells a client why it is refused (a <see cref="MessageKind.Refused"/> frame for a multiplexed client, which reads
    /// it instead of its first answer), then closes: its own writes are drained first, so the closing does not reset the
    /// connection before the client read the reason.
    /// </summary>
    private async Task RefuseClientAsync(TcpClient client, bool multiplexed, string reason)
    {
        try
        {
            using var timeout = new CancellationTokenSource(options.ConnectTimeout);
            var stream = client.GetStream();
            if (multiplexed)
            {
                await MessageFraming.WriteAsync(stream, MessageKind.Refused, (byte[])[0, 0, 0, 0, .. Encoding.UTF8.GetBytes(reason)], timeout.Token).ConfigureAwait(false);
            }

            client.Client.Shutdown(SocketShutdown.Send);
            var drain = new byte[4096];
            while (await stream.ReadAsync(drain, timeout.Token).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>Logs a TLS problem with <paramref name="peer"/> once while it stays the same (connects are retried every second).</summary>
    private void LogTlsFailure(NodeAddress peer, string reason)
    {
        if (!tlsFailures.TryGetValue(peer, out var last) || last != reason)
        {
            tlsFailures[peer] = reason;
            logger.LogWarning("Rejected node {Peer}: {Reason}", peer, reason);
        }
    }

    private void ServeClient(TcpClient client, Stream stream, bool multiplexed, ClientSession session)
    {
        lock (sync)
        {
            if (lifetime.IsCancellationRequested)
            {
                stream.Dispose();
                client.Dispose();
                return;
            }

            // Register before the loop can run, so its removal on exit always finds the entry.
            var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            clients[client] = Task.Run(
                async () =>
                {
                    await registered.Task.ConfigureAwait(false);
                    await ClientLoopAsync(client, stream, multiplexed, session).ConfigureAwait(false);
                },
                CancellationToken.None);
            registered.SetResult();
        }
    }

    /// <summary>Requests in flight at once on one multiplexed client connection; the next one is read when one ends.</summary>
    private const int ClientRequestsInFlight = 256;

    /// <summary>Time a client loop spends running the requests that came together before it hands the rest to the thread pool.</summary>
    private static readonly TimeSpan InlineBatchTime = TimeSpan.FromMicroseconds(50);

    /// <summary>
    /// Answers one client's requests until it disconnects. A multiplexed client's requests carry ids: the requests that
    /// came together run on this loop one after the other, each until its first wait (at most
    /// <see cref="ClientRequestsInFlight"/> in flight), their answers held and written together; answers of requests
    /// that waited go out
    /// as they are ready, those ready together in one write (<see cref="FrameWriter"/>). An older client's requests run
    /// one at a time.
    /// </summary>
    private async Task ClientLoopAsync(TcpClient client, Stream stream, bool multiplexed, ClientSession session)
    {
        var endPoint = client.Client.RemoteEndPoint;
        logger.LogInformation("Client {EndPoint} connected{Tls}", endPoint, stream is SslStream ? " (TLS)" : "");
        try
        {
            var input = new FrameReader(stream);
            var writer = multiplexed ? new FrameWriter(stream, _ => client.Dispose()) : null;
            var inFlight = multiplexed ? new RequestGate(ClientRequestsInFlight) : null;
            var limit = options.MaxMessageSize + (multiplexed ? FrameWriter.IdSize : 0u);
            while (true)
            {
                if (await input.ReadAsync(limit, lifetime.Token).ConfigureAwait(false) is not { } frame)
                {
                    break;
                }

                if (writer is null)
                {
                    try
                    {
                        if (frame.Length > 0 && await HandleClientRequestAsync((MessageKind)frame.Span[0], frame.Memory[1..], session).ConfigureAwait(false) is { } answer)
                        {
                            await MessageFraming.WriteAsync(stream, answer.Kind, answer.Body, lifetime.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            logger.LogWarning("Ignored unexpected frame from client {EndPoint}", endPoint);
                        }
                    }
                    finally
                    {
                        frame.Return();
                    }

                    continue;
                }

                // This request and every one already buffered run here, each until its first wait (a get runs to the
                // end); their answers are held and go out in one write. Once the batch took more than
                // InlineBatchTime, the rest go to the thread pool: heavy requests run in parallel.
                writer.Hold();
                var started = Stopwatch.GetTimestamp();
                try
                {
                    do
                    {
                        if (frame.Length < 1 + FrameWriter.IdSize)
                        {
                            frame.Return();
                            throw new InvalidDataException("A client frame without a request id.");
                        }

                        var entered = inFlight!.EnterAsync(lifetime.Token);
                        if (!entered.IsCompleted)
                        {
                            // At the limit: send what is ready before waiting for a request to end.
                            await writer.ReleaseAsync().ConfigureAwait(false);
                            await entered.ConfigureAwait(false);
                            writer.Hold();
                        }

                        if (Stopwatch.GetElapsedTime(started) < InlineBatchTime)
                        {
                            _ = AnswerAsync(frame, writer, inFlight, client, session);
                        }
                        else
                        {
                            var queued = frame;
                            _ = Task.Run(() => AnswerAsync(queued, writer, inFlight, client, session), CancellationToken.None);
                        }
                    }
                    while (input.TryReadBuffered(limit, out frame));
                }
                finally
                {
                    await writer.ReleaseAsync().ConfigureAwait(false);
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
            await stream.DisposeAsync().ConfigureAwait(false);
            client.Dispose();
            logger.LogInformation("Client {EndPoint} disconnected", endPoint);
        }
    }

    /// <summary>Runs one request of a multiplexed client and queues its answer, with the request's id.</summary>
    /// <summary>Answers one request; <paramref name="frame"/> goes back to the pool when it is done (the handlers copy what they keep).</summary>
    private async Task AnswerAsync(RentedFrame frame, FrameWriter writer, RequestGate inFlight, TcpClient client, ClientSession session)
    {
        try
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(frame.Span[1..]);
            if (await HandleClientRequestAsync((MessageKind)frame.Span[0], frame.Memory[(1 + FrameWriter.IdSize)..], session).ConfigureAwait(false) is { } answer)
            {
                await writer.SendAsync(answer.Kind, id, answer.Body).ConfigureAwait(false);
            }
            else
            {
                logger.LogWarning("Ignored unexpected frame from client {EndPoint}", client.Client.RemoteEndPoint);
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // The client is gone, or the node is stopping: the read loop ends too.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Client request failed; closing the connection");
            client.Dispose();
        }
        finally
        {
            frame.Return();
            inFlight.Exit();
        }
    }

    /// <summary>
    /// The answer to one client request (kind and body), or null for a kind clients do not send. With an access list,
    /// a request beyond the client's role is answered <see cref="MessageKind.Forbidden"/> (<see cref="Authorize"/>).
    /// </summary>
    private async Task<(MessageKind Kind, byte[] Body)?> HandleClientRequestAsync(MessageKind kind, ReadOnlyMemory<byte> body, ClientSession session)
    {
        switch (kind)
        {
            case MessageKind.TopologyRequest:
                return (MessageKind.TopologyResponse, GetTopology().Serialize());

            case MessageKind.NodeCommandRequest:
                if (Authorize(session, AccessRole.Admin) is { } commandRefused)
                {
                    return commandRefused;
                }

                var result = await ExecuteClientCommandAsync(body).ConfigureAwait(false);
                return (MessageKind.NodeCommandResponse, NodeCommandMessages.SerializeResult(result));

            case MessageKind.CollectionChangeRequest:
                if (Authorize(session, AccessRole.Admin) is { } changeRefused)
                {
                    return changeRefused;
                }

                var change = CollectionChangeMessages.TryParseRequest(body.Span, out var parsed)
                    ? await ExecuteCollectionChangeAsync(parsed, lifetime.Token).ConfigureAwait(false)
                    : new CollectionChangeResult(CollectionChangeStatus.InvalidName, Metadata.Version, null);
                return (MessageKind.CollectionChangeResponse, CollectionChangeMessages.SerializeResult(change));

            case MessageKind.MetadataRequest:
                return Authorize(session, AccessRole.Read) ?? (MessageKind.Metadata, Metadata.Serialize());

            case MessageKind.DataPutRequest:
                if (!DataMessages.TryParseChange(body.Span, out var collection, out var dataChange))
                {
                    return (MessageKind.DataPutResponse, DataMessages.SerializeResult(new DataChangeResult(DataChangeStatus.InvalidItem, 0, null)));
                }

                if (Authorize(session, MeshAccess.IsReserved(collection) ? AccessRole.Admin : AccessRole.Write) is { } putRefused)
                {
                    return putRefused;
                }

                var put = await ChangeAsync(collection, dataChange, lifetime.Token).ConfigureAwait(false);
                return (MessageKind.DataPutResponse, DataMessages.SerializeResult(put));

            case MessageKind.ProductRequest:
                if (!DataMessages.TryParseProductRequest(body.Span, out var productRequest))
                {
                    return (MessageKind.ProductResponse, DataMessages.SerializeProductResult(new ProductResult(ProductStatus.UnknownOperation, 0, null, [])));
                }

                var reserved = MeshAccess.IsReserved(productRequest.Collection);
                if (Authorize(session, reserved ? AccessRole.Admin : product?.RequiredRole(productRequest.Operation) ?? AccessRole.Read) is { } productRefused)
                {
                    return productRefused;
                }

                // No product hook on the mesh's own collections.
                var answer = reserved
                    ? new ProductResult(ProductStatus.UnknownOperation, 0, null, [])
                    : await RequestAsync(productRequest, lifetime.Token).ConfigureAwait(false);
                return (MessageKind.ProductResponse, DataMessages.SerializeProductResult(answer));

            case MessageKind.DataQueryRequest:
                if (!DataMessages.TryParseQuery(body.Span, out var query, out var queried, out var key))
                {
                    return (MessageKind.DataQueryResponse, DataMessages.SerializeQueryResult(new DataQueryResult(DataChangeStatus.UnknownCollection, 0, null, [])));
                }

                if (Authorize(session, MeshAccess.IsReserved(queried) ? AccessRole.Admin : AccessRole.Read) is { } readRefused)
                {
                    return readRefused;
                }

                var read = await QueryAsync(query, queried, key, lifetime.Token).ConfigureAwait(false);
                return (MessageKind.DataQueryResponse, DataMessages.SerializeQueryResult(read));

            default:
                return null;
        }
    }

    /// <summary>A client connection: its token (null: none), and its role in the access list it was last checked against.</summary>
    private sealed class ClientSession(byte[]? token)
    {
        public byte[]? Token { get; } = token;

        /// <summary>The role under one state of the access list (replaced, never changed: requests run concurrently).</summary>
        public volatile Grant? Granted;
    }

    private sealed record Grant(AccessList List, AccessRole Role);

    // The access list as this node last read it (MeshAccess): rebuilt when its copy, or the metadata, moves.
    private volatile AccessList accessList = AccessList.Closed(null, 0, false, null);

    // The highest metadata version an active peer announced: a node behind it does not know the access list yet.
    private long peerMetadataVersion;

    /// <summary>Null if the client's role allows what needs <paramref name="needed"/>, else the Forbidden answer.</summary>
    private (MessageKind Kind, byte[] Body)? Authorize(ClientSession session, AccessRole needed)
    {
        var list = CurrentAccess();
        var granted = session.Granted;
        if (granted is null || !ReferenceEquals(granted.List, list))
        {
            // Once per connection and state of the list: a token renewed or removed stops working at the next request.
            session.Granted = granted = new Grant(list, list.RoleOf(session.Token));
        }

        if (granted.Role >= needed)
        {
            return null;
        }

        // Flags (bit 0: the list is not known yet, so the client may try again or elsewhere), then the reason.
        var reason = list.Refusal(session.Token, granted.Role, needed);
        var body = new byte[1 + Encoding.UTF8.GetByteCount(reason)];
        body[0] = list.Kind == AccessList.AccessKind.Closed ? (byte)1 : (byte)0;
        Encoding.UTF8.GetBytes(reason, body.AsSpan(1));
        return (MessageKind.Forbidden, body);
    }

    /// <summary>
    /// This node's access list: open without the collection (or with it empty), closed while it is not known (the
    /// collection exists but this copy has not synced yet, or the metadata is behind a peer's), else its identities.
    /// Cheap when nothing moved: the version is read without the lock, as a hint that the copy changed.
    /// </summary>
    internal AccessList CurrentAccess()
    {
        if (options.OpenAccess)
        {
            return AccessList.AlwaysOpen;
        }

        var cached = accessList;
        if (!stores.TryGetValue(MeshAccess.Collection, out var state))
        {
            var metadata = Metadata;
            var behind = metadata.Version < Interlocked.Read(ref peerMetadataVersion);
            if (cached.Source is null && ReferenceEquals(cached.Metadata, metadata) && cached.Kind == AccessList.AccessKind.Open && !behind)
            {
                return cached;
            }

            // A collection in the metadata without its store yet is not known either.
            var known = !behind && !metadata.Contains(MeshAccess.Collection);
            return accessList = known ? AccessList.Open(metadata) : AccessList.Closed(null, 0, false, metadata);
        }

        var synced = state.Lineage.Length > 0;
        if (ReferenceEquals(cached.Source, state) && cached.Version == state.Store.Version && cached.Synced == synced)
        {
            return cached;
        }

        AccessList built;
        lock (state.Sync)
        {
            built = state.Lineage.Length == 0
                ? AccessList.Closed(state, state.Store.Version, false, null)
                : AccessList.Of(state, state.Store.Version, state.Store.Items);
        }

        if (built.Kind != cached.Kind)
        {
            if (built.Kind == AccessList.AccessKind.Enforced && tls is null)
            {
                logger.LogWarning("The mesh has an access list but no TLS (Mesh:Tls): client tokens travel in clear");
            }

            logger.LogInformation("Access list: {Kind} ({Count} identities)", built.Kind, built.Count);
        }

        return accessList = built;
    }

    /// <summary>The highest metadata version among the active peers' last heartbeats (each heartbeat cycle).</summary>
    private void RefreshPeerMetadataVersion()
    {
        NodeAddress[] peers;
        lock (sync)
        {
            peers = [.. connections.Keys];
        }

        long highest = 0;
        foreach (var peer in peers)
        {
            var peerHealth = health.Get(peer);
            if (peerHealth.State == NodeState.Active && peerHealth.MetadataVersion is { } version)
            {
                highest = Math.Max(highest, version);
            }
        }

        Interlocked.Exchange(ref peerMetadataVersion, highest);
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
        Stream? stream = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);

            await client.ConnectAsync(peer.ToEndPoint(), timeout.Token).ConfigureAwait(false);
            stream = tls is null ? client.GetStream() : await tls.ConnectAsync(client.GetStream(), peer, timeout.Token).ConfigureAwait(false);
            await MessageFraming.WriteAsync(stream, Handshake.Create(Self), timeout.Token).ConfigureAwait(false);
            tlsFailures.TryRemove(peer, out _);
            Register(peer, client, stream, ConnectionDirection.Outgoing);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (ex is System.Security.Authentication.AuthenticationException)
            {
                LogTlsFailure(peer, $"TLS handshake failed ({ex.Message}): the same Mesh:Tls certificate on every node?");
            }
            else
            {
                logger.LogDebug("Could not connect to {Peer}: {Reason}", peer, ex.Message);
            }

            stream?.Dispose();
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

    private void Register(NodeAddress remote, TcpClient client, Stream stream, ConnectionDirection direction)
    {
        var connection = new PeerConnection(remote, client, stream, direction, counters.GetOrAdd(remote, _ => new PeerCounters()), () => IsActive);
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
            health.OnNewConnection(remote);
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
            var header = new byte[MessageFraming.HeaderSize];
            while (true)
            {
                if (await MessageFraming.ReadRentedAsync(connection.Stream, header, options.MaxMessageSize, connection.Token).ConfigureAwait(false)
                    is not { } frame)
                {
                    break;
                }

                // Handlers parse the payload before returning and copy what they keep: a pooled buffer goes back here.
                try
                {
                    Dispatch(connection, frame);
                }
                finally
                {
                    frame.Return();
                }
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

    private void Dispatch(PeerConnection connection, RentedFrame frame)
    {
        ReadOnlySpan<byte> payload = frame.Span;
        if (payload.Length == 0)
        {
            logger.LogWarning("Ignored empty frame from {Remote}", connection.Remote);
            return;
        }

        // A frame the peer sent while active proves it alive, like a heartbeat: a heartbeat queued behind large
        // frames on the connection may arrive late, but the frames before it do not.
        if ((payload[0] & MessageFraming.LiveFlag) != 0)
        {
            health.OnFrame(connection.Remote);
        }

        switch ((MessageKind)(payload[0] & ~MessageFraming.LiveFlag))
        {
            case MessageKind.Data:
                connection.Counters.OnReceived(payload.Length - 1);
                Raise(MessageReceived, new MessageReceivedEventArgs(connection.Remote, frame.Detach(1)));
                break;

            case MessageKind.Heartbeat:
                OnHeartbeat(connection, payload[1..]);
                break;

            case MessageKind.NodeCommandForward:
                OnForwardedCommand(connection, payload[1..]);
                break;

            case MessageKind.NodeCommandAck or MessageKind.CollectionChangeAck or MessageKind.MetadataProposalAck or MessageKind.PeerContentResponse
                or MessageKind.DataPutAck or MessageKind.DataSnapshot or MessageKind.DataQueryAck or MessageKind.DataReplicateAck
                or MessageKind.ProductAck:
                if (payload.Length >= 1 + sizeof(uint)
                    && pendingRequests.TryGetValue(BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]), out var answer))
                {
                    answer.TrySetResult(payload[(1 + sizeof(uint))..].ToArray());
                }

                break;

            case MessageKind.CollectionChangeForward:
                OnForwardedCollectionChange(connection, payload[1..]);
                break;

            case MessageKind.PeerContentRequest when payload.Length == 1 + sizeof(uint):
                _ = SendQuietlyAsync(connection, MessageKind.PeerContentResponse,
                    DataMessages.SerializeContent(BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]), Metadata, DataStatus));
                break;

            case MessageKind.DataPutForward:
                OnForwardedChange(connection, payload[1..]);
                break;

            case MessageKind.ProductForward:
                OnForwardedProductRequest(connection, payload[1..]);
                break;

            case MessageKind.DataQueryForward:
                OnForwardedQuery(connection, payload[1..]);
                break;

            case MessageKind.DataReplicate:
                OnDataReplicate(connection, payload[1..]);
                break;

            case MessageKind.DataSyncRequest:
                OnDataSyncRequest(connection, payload[1..]);
                break;

            case MessageKind.DataVersionNotice:
                OnDataVersionNotice(connection, payload[1..]);
                break;

            case MessageKind.MetadataProposal:
                OnMetadataProposal(connection, payload[1..]);
                break;

            case MessageKind.MetadataRequest:
                _ = SendQuietlyAsync(connection, MessageKind.Metadata, Metadata.Serialize());
                break;

            case MessageKind.Metadata:
                if (MeshMetadata.TryParse(payload[1..], out var received))
                {
                    AdoptMetadata(received, connection.Remote);
                }
                else
                {
                    logger.LogWarning("Ignored invalid metadata from {Remote}", connection.Remote);
                }

                break;

            default:
                logger.LogWarning("Ignored frame of unknown kind {Kind} from {Remote}", payload[0] & ~MessageFraming.LiveFlag, connection.Remote);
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
        RequestMetadataIfNewer(connection, heartbeat.MetadataVersion);
        var activated = health.OnHeartbeat(connection.Remote, heartbeat.MetadataVersion, heartbeat.Role, heartbeat.Leader, heartbeat.Location);
        CheckCollectionMarks(connection, heartbeat);
        if (activated)
        {
            logger.LogInformation("Node {Remote} is active (metadata version {Version})", connection.Remote, heartbeat.MetadataVersion);
            Raise(NodeStateChanged, new NodeStateChangedEventArgs(connection.Remote, NodeState.Active));
            OnPeerActivated(connection);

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

    private Task AcknowledgeAsync(PeerConnection connection, byte[] ack) => SendQuietlyAsync(connection, MessageKind.NodeCommandAck, ack);

    /// <summary>A peer routes a client's collection change to this node, which it sees as the controller.</summary>
    private void OnForwardedCollectionChange(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!CollectionChangeMessages.TryParseForward(body, out var id, out var change))
        {
            logger.LogWarning("Ignored invalid collection change from {Remote}", connection.Remote);
            return;
        }

        _ = ApplyForwardedCollectionChangeAsync(connection, id, change);
    }

    private async Task ApplyForwardedCollectionChangeAsync(PeerConnection connection, uint id, CollectionChange change)
    {
        try
        {
            var result = await ApplyCollectionChangeAsync(change, lifetime.Token).ConfigureAwait(false);
            await SendQuietlyAsync(connection, MessageKind.CollectionChangeAck, CollectionChangeMessages.SerializeAck(id, result.Status, result.MetadataVersion, result.Message))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Asks the peer for its metadata when its heartbeat shows a newer version than ours: a push was missed (the node
    /// was disabled, inactive or not yet connected). At most one request per heartbeat interval.
    /// </summary>
    private void RequestMetadataIfNewer(PeerConnection connection, long peerVersion)
    {
        // At once (the cycle's refresh also forgets peers gone): the access list is not known while behind.
        for (var known = Interlocked.Read(ref peerMetadataVersion); peerVersion > known; known = Interlocked.Read(ref peerMetadataVersion))
        {
            if (Interlocked.CompareExchange(ref peerMetadataVersion, peerVersion, known) == known)
            {
                break;
            }
        }

        if (peerVersion <= Metadata.Version)
        {
            return;
        }

        var last = Interlocked.Read(ref lastMetadataPull);
        var now = timeProvider.GetTimestamp();
        if ((last != 0 && timeProvider.GetElapsedTime(last, now) < options.HeartbeatInterval)
            || Interlocked.CompareExchange(ref lastMetadataPull, now, last) != last)
        {
            return;
        }

        logger.LogInformation("{Remote} has metadata v{Version} (ours v{Ours}): requesting it", connection.Remote, peerVersion, Metadata.Version);
        _ = SendQuietlyAsync(connection, MessageKind.MetadataRequest, []);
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
                    // Announce the new role or leader now rather than at the next cycle.
                    await SendHeartbeatsToActivePeersAsync().ConfigureAwait(false);
                }

                if (IsActive && Role == NodeRole.Controller)
                {
                    // In the background: a proposal waits for acks, the heartbeats must not.
                    _ = RebalanceMastersAsync();
                }

                if (IsActive)
                {
                    RetryTakeOvers();
                }

                Interlocked.Increment(ref heartbeatRound);
                RefreshPeerMetadataVersion();
                ExpireSyncSessions();
                ExpireFeeds();
                PurgeOldMarkers();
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

    /// <summary>
    /// Within <c>interval × missed</c> of <see cref="Start"/> and not yet heard from every known peer: a peer not heard
    /// from may simply not be connected yet.
    /// </summary>
    private bool StartingUp =>
        timeProvider.GetElapsedTime(startTimestamp) <= health.Timeout
        && Topology.Peers.Any(p => Topology.CanConnect(p) && health.Get(p).SinceLastHeartbeat is null);

    /// <summary>
    /// Applies one step of the controller election. Returns <c>true</c> if this node's role or the node it follows changed.
    /// </summary>
    private bool UpdateRole()
    {
        var current = Topology;

        // Startup grace: a peer not heard from yet may simply not be connected yet. Without this, nodes started
        // together each see no active peer and all promote themselves.
        if (StartingUp)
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

        var inPosition = ControllerElection.InPosition(contenders);
        var newLeader = activePeers.Count > 0 ? inPosition : null;
        var leaderChanged = Interlocked.Exchange(ref leader, newLeader) != newLeader;
        if (leaderChanged)
        {
            logger.LogInformation("Now following {Leader}", newLeader?.ToString() ?? "nobody");
        }

        var followers = 1 + activePeers.Count(p => p.Health.Role == NodeRole.Slave && p.Health.Leader == Self);
        var hasQuorum = followers >= ControllerElection.Quorum(current.Nodes.Count);
        var allActivePeersAreSlaves = activePeers.All(p => p.Health.Role == NodeRole.Slave);

        var previous = Role;
        var next = ControllerElection.NextRole(previous, activePeers.Count > 0, inPosition == Self, hasQuorum, allActivePeersAreSlaves);
        var roleChanged = next != previous && TrySetRole(previous, next);
        return roleChanged || leaderChanged;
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

    /// <summary>Tests only: stop sending heartbeats while staying active (other frames still carry the live flag).</summary>
    internal bool HeartbeatsPaused { get; set; }

    private async Task SendHeartbeatAsync(PeerConnection connection)
    {
        if (!IsActive || HeartbeatsPaused)
        {
            return;
        }

        try
        {
            var metadata = Metadata;
            var heartbeat = new HeartbeatMessage(Self, metadata.Version, Role, Volatile.Read(ref leader), Location, CollectionMarks(metadata)).Serialize();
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
