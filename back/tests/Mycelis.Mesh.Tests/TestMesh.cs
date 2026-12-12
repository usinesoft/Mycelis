using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Mycelis.Mesh.Tests;

/// <summary>A set of mesh nodes on loopback with free ports, indexed by rank.</summary>
internal sealed class TestMesh : IAsyncDisposable
{
    private readonly Dictionary<MeshNode, Channel<MessageReceivedEventArgs>> inboxes = [];

    private TestMesh(IReadOnlyList<NodeAddress> addresses)
    {
        var inventory = new StaticNodeInventory(addresses);
        Nodes = [.. inventory.Nodes.Select(a => new MeshNode(a, inventory, Options))];

        foreach (var node in Nodes)
        {
            var inbox = Channel.CreateUnbounded<MessageReceivedEventArgs>();
            node.MessageReceived += (_, e) => inbox.Writer.TryWrite(e);
            inboxes[node] = inbox;
        }
    }

    public static MeshOptions Options { get; } = new()
    {
        ConnectRetryInterval = TimeSpan.FromMilliseconds(50),
        ConnectTimeout = TimeSpan.FromSeconds(2),
        MaxMessageSize = 1024 * 1024,
        HeartbeatInterval = TimeSpan.FromMilliseconds(100),
        MissedHeartbeatsBeforeDisabled = 3,
        ForwardTimeout = TimeSpan.FromSeconds(1),
    };

    /// <summary>Nodes in rank order: <c>Nodes[i].Rank == i</c>.</summary>
    public IReadOnlyList<MeshNode> Nodes { get; }

    public MeshNode this[int rank] => Nodes[rank];

    public static TestMesh Create(int count) =>
        new([.. FreeLoopbackPorts(count).Select(port => new NodeAddress(IPAddress.Loopback, port))]);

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
            foreach (var node in Nodes)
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
