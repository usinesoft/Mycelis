using System.Net;
using System.Net.Sockets;
using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

/// <summary>Three real nodes running <see cref="ConfigProduct"/> on free loopback ports, node 0 elected controller.</summary>
internal sealed class ConfigTestMesh : IAsyncDisposable
{
    private static readonly MeshOptions Options = new()
    {
        ConnectRetryInterval = TimeSpan.FromMilliseconds(50),
        ConnectTimeout = TimeSpan.FromSeconds(2),
        HeartbeatInterval = TimeSpan.FromMilliseconds(100),
        MissedHeartbeatsBeforeDisabled = 3,
        ForwardTimeout = TimeSpan.FromSeconds(1),
    };

    private ConfigTestMesh(MeshNode[] nodes) => Nodes = nodes;

    public IReadOnlyList<MeshNode> Nodes { get; }

    /// <summary>The nodes' mesh endpoints, as <c>ip:port</c>.</summary>
    public IEnumerable<string> Endpoints => Nodes.Select(n => n.Self.ToString());

    /// <param name="tls">If given, the mesh's TLS (clients then need <see cref="MeshClientOptions.UseTls"/>).</param>
    public static async Task<ConfigTestMesh> StartAsync(CancellationToken cancellationToken, MeshTlsOptions? tls = null)
    {
        var inventory = new StaticNodeInventory(FreePorts(3).Select(p => new NodeAddress(IPAddress.Loopback, p)).ToList());
        var options = tls is null ? Options : new MeshOptions
        {
            ConnectRetryInterval = Options.ConnectRetryInterval,
            ConnectTimeout = Options.ConnectTimeout,
            HeartbeatInterval = Options.HeartbeatInterval,
            MissedHeartbeatsBeforeDisabled = Options.MissedHeartbeatsBeforeDisabled,
            ForwardTimeout = Options.ForwardTimeout,
            Tls = tls,
        };
        MeshNode[] nodes = [.. inventory.Nodes.Select(a => new MeshNode(a, inventory, options, product: new ConfigProduct()))];
        foreach (var node in nodes)
        {
            node.Start();
        }

        while (!(nodes[0].Role == NodeRole.Controller && nodes.Skip(1).All(n => n.Role == NodeRole.Slave && n.Controller == nodes[0].Self)))
        {
            await Task.Delay(20, cancellationToken);
        }

        return new ConfigTestMesh(nodes);
    }

    public static int[] FreePorts(int count)
    {
        TcpListener[] listeners = [.. Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0))];
        foreach (var listener in listeners)
        {
            listener.Start();
        }

        var ports = listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port).ToArray();
        foreach (var listener in listeners)
        {
            listener.Stop();
        }

        return ports;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var node in Nodes)
        {
            await node.DisposeAsync();
        }
    }
}
