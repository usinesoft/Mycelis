using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mycelis.Mesh;

public sealed class MeshClientOptions
{
    /// <summary>Time allowed for a TCP connect plus handshake to one node.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Time allowed for a node to answer a request.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Largest response accepted, in bytes.</summary>
    public uint MaxMessageSize { get; set; } = 16 * 1024 * 1024;
}

/// <summary>Raised when no node can be reached, or a request fails on every attempt.</summary>
public sealed class MeshClientException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>Access to a mesh from outside: what <see cref="MeshClient"/> offers.</summary>
public interface IMeshClient
{
    /// <summary>Nodes the client may connect to, in order of preference.</summary>
    IReadOnlyList<NodeAddress> Nodes { get; }

    /// <summary>Node the client is connected to, or null.</summary>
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
}

/// <summary>
/// Connects to one node of a mesh, the first available of the given ones, and sends it requests.
/// A client is not a mesh member: it sends a client handshake, gets no heartbeats and takes no part in the election.
/// If the connected node goes away, the next request fails over to the first available node, once.
/// Requests are sent one at a time.
/// </summary>
public sealed class MeshClient : IMeshClient, IAsyncDisposable
{
    private readonly NodeAddress[] nodes;
    private readonly MeshClientOptions options;
    private readonly ILogger logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private TcpClient? connection;

    public MeshClient(IEnumerable<NodeAddress> nodes, MeshClientOptions? options = null, ILogger<MeshClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        this.nodes = [.. nodes];
        if (this.nodes.Length == 0)
        {
            throw new ArgumentException("At least one node is required.", nameof(nodes));
        }

        this.options = options ?? new MeshClientOptions();
        this.logger = logger ?? NullLogger<MeshClient>.Instance;
    }

    public IReadOnlyList<NodeAddress> Nodes => nodes;

    public NodeAddress? ConnectedNode { get; private set; }

    public async Task<NodeAddress> ConnectAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ConnectCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<MeshTopologySnapshot> GetTopologyAsync(CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync(MessageKind.TopologyRequest, ReadOnlyMemory<byte>.Empty, MessageKind.TopologyResponse, cancellationToken)
            .ConfigureAwait(false);
        var topology = MeshTopologySnapshot.TryParse(response, out var snapshot)
            ? snapshot
            : throw new MeshClientException($"Malformed topology received from {ConnectedNode}.");

        return topology.SourceIsActive
            ? topology
            : await SwitchToActiveNodeAsync(topology, cancellationToken).ConfigureAwait(false) ?? topology;
    }

    /// <summary>
    /// Asks the other known nodes for their topology and moves the connection to the first active one.
    /// Returns its topology, or null if no other node is active (the current connection is then kept).
    /// </summary>
    private async Task<MeshTopologySnapshot?> SwitchToActiveNodeAsync(MeshTopologySnapshot inactive, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var candidates = nodes.Concat(inactive.Nodes.Select(n => n.Address)).Distinct().Where(n => n != inactive.Source);
            foreach (var node in candidates)
            {
                TcpClient candidate;
                try
                {
                    candidate = await OpenAsync(node, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (WireFormat.IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
                {
                    continue;
                }

                try
                {
                    var response = await ExchangeAsync(
                        candidate.GetStream(), MessageKind.TopologyRequest, ReadOnlyMemory<byte>.Empty, MessageKind.TopologyResponse, cancellationToken)
                        .ConfigureAwait(false);
                    if (MeshTopologySnapshot.TryParse(response, out var topology) && topology.SourceIsActive)
                    {
                        Disconnect();
                        connection = candidate;
                        ConnectedNode = node;
                        logger.LogInformation("{Inactive} is inactive; switched to {Node}", inactive.Source, node);
                        return topology;
                    }
                }
                catch (Exception ex) when (WireFormat.IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
                {
                }

                candidate.Dispose();
            }

            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<NodeCommandResult> SendCommandAsync(NodeCommand command, int rank, CancellationToken cancellationToken = default)
    {
        var request = NodeCommandMessages.SerializeRequest(command, rank);
        var response = await RequestAsync(MessageKind.NodeCommandRequest, request, MessageKind.NodeCommandResponse, cancellationToken)
            .ConfigureAwait(false);
        return NodeCommandMessages.TryParseResult(response, out var result)
            ? result
            : throw new MeshClientException($"Malformed command result received from {ConnectedNode}.");
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Disconnect();
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<byte[]> RequestAsync(MessageKind request, ReadOnlyMemory<byte> body, MessageKind expected, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (connection is null)
                {
                    await ConnectCoreAsync(cancellationToken).ConfigureAwait(false);
                }

                var node = ConnectedNode;
                try
                {
                    return await ExchangeAsync(connection!.GetStream(), request, body, expected, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (WireFormat.IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
                {
                    // The stream may hold a partial frame: never reuse it.
                    Disconnect();
                    if (attempt == 2)
                    {
                        throw new MeshClientException($"Request to {node} failed: {ex.Message}", ex);
                    }

                    logger.LogInformation("Request to {Node} failed ({Reason}); failing over", node, ex.Message);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<byte[]> ExchangeAsync(NetworkStream stream, MessageKind request, ReadOnlyMemory<byte> body, MessageKind expected, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.RequestTimeout);

        await MessageFraming.WriteAsync(stream, request, body, timeout.Token).ConfigureAwait(false);
        while (true)
        {
            var frame = await MessageFraming.ReadAsync(stream, options.MaxMessageSize, timeout.Token).ConfigureAwait(false)
                ?? throw new IOException("The node closed the connection.");

            if (frame.Length > 0 && (MessageKind)frame[0] == expected)
            {
                return frame[1..];
            }
        }
    }

    private async Task<NodeAddress> ConnectCoreAsync(CancellationToken cancellationToken)
    {
        Disconnect();
        List<string> failures = [];

        foreach (var node in nodes)
        {
            try
            {
                connection = await OpenAsync(node, cancellationToken).ConfigureAwait(false);
                ConnectedNode = node;
                logger.LogInformation("Connected to {Node}", node);
                return node;
            }
            catch (Exception ex) when (WireFormat.IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
            {
                failures.Add($"{node}: {ex.Message}");
            }
        }

        throw new MeshClientException($"No node available ({string.Join("; ", failures)}).");
    }

    /// <summary>Connects to <paramref name="node"/> and sends the client handshake.</summary>
    private async Task<TcpClient> OpenAsync(NodeAddress node, CancellationToken cancellationToken)
    {
        var client = new TcpClient(node.Address.AddressFamily) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);
            await client.ConnectAsync(node.ToEndPoint(), timeout.Token).ConfigureAwait(false);
            await MessageFraming.WriteAsync(client.GetStream(), Handshake.CreateClient(), timeout.Token).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private void Disconnect()
    {
        connection?.Dispose();
        connection = null;
        ConnectedNode = null;
    }
}
