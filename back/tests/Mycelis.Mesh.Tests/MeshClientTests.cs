using System.Net;
using System.Net.Sockets;

namespace Mycelis.Mesh.Tests;

public class MeshTopologySnapshotTests
{
    [Test]
    public void Snapshot_round_trips()
    {
        var snapshot = new MeshTopologySnapshot(
            NodeAddress.Parse("127.0.0.1:6101"),
            7,
            [
                new TopologyNode(NodeAddress.Parse("127.0.0.1:6100"), 0, NodeState.Active, NodeRole.Controller),
                new TopologyNode(NodeAddress.Parse("127.0.0.1:6101"), 1, NodeState.Active, NodeRole.Slave),
                new TopologyNode(NodeAddress.Parse("[::1]:6102"), 2, NodeState.Disabled, null),
            ]);

        Assert.That(MeshTopologySnapshot.TryParse(snapshot.Serialize(), out var parsed), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed!.Source, Is.EqualTo(snapshot.Source));
            Assert.That(parsed.MetadataVersion, Is.EqualTo(7));
            Assert.That(parsed.Nodes, Is.EqualTo(snapshot.Nodes));
            Assert.That(parsed.Controller, Is.EqualTo(NodeAddress.Parse("127.0.0.1:6100")));
        }
    }

    [Test]
    public void Truncated_snapshot_is_rejected()
    {
        var snapshot = new MeshTopologySnapshot(
            NodeAddress.Parse("127.0.0.1:6100"), 0, [new TopologyNode(NodeAddress.Parse("127.0.0.1:6100"), 0, NodeState.Active, NodeRole.HomeAlone)]);

        Assert.That(MeshTopologySnapshot.TryParse(snapshot.Serialize().AsSpan(..^1), out _), Is.False);
    }

    [Test]
    public void Disabled_controller_is_not_the_controller()
    {
        var snapshot = new MeshTopologySnapshot(
            NodeAddress.Parse("127.0.0.1:6101"), 0, [new TopologyNode(NodeAddress.Parse("127.0.0.1:6100"), 0, NodeState.Disabled, NodeRole.Controller)]);

        Assert.That(snapshot.Controller, Is.Null);
    }
}

public class EndpointResolutionTests
{
    [TestCase("10.0.0.1:80", "10.0.0.1:80")]
    [TestCase("[::1]:6100", "[::1]:6100")]
    [TestCase("localhost:6100", "127.0.0.1:6100")]
    public async Task Endpoint_is_resolved(string endpoint, string expected)
    {
        Assert.That((await NodeAddressResolver.ResolveAsync(endpoint)).ToString(), Is.EqualTo(expected));
    }

    [TestCase("localhost")]
    [TestCase("localhost:")]
    [TestCase("localhost:0")]
    [TestCase("localhost:99999")]
    [TestCase(":6100")]
    [TestCase("::1:6100")]
    public void Invalid_endpoint_is_rejected(string endpoint)
    {
        Assert.That(() => NodeAddressResolver.ResolveAsync(endpoint), Throws.InstanceOf<FormatException>());
    }
}

[CancelAfter(20_000)]
public class MeshClientTests
{
    private static readonly MeshClientOptions ClientOptions = new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(2),
        RequestTimeout = TimeSpan.FromSeconds(2),
    };

    [Test]
    public async Task Client_connects_to_the_first_available_node(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        var nowhere = new NodeAddress(IPAddress.Loopback, ClosedPort());
        await using var client = new MeshClient([nowhere, mesh[1].Self, mesh[0].Self], ClientOptions);

        var connected = await client.ConnectAsync(cancellationToken);

        Assert.That(connected, Is.EqualTo(mesh[1].Self));
    }

    [Test]
    public async Task Client_reads_the_topology_of_the_connected_node(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[2].Self], ClientOptions);

        var topology = await client.GetTopologyAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(topology.Source, Is.EqualTo(mesh[2].Self));
            Assert.That(topology.MetadataVersion, Is.Zero);
            Assert.That(topology.Nodes.Select(n => n.Address), Is.EqualTo(mesh.Nodes.Select(n => n.Self)));
            Assert.That(topology.Nodes.Select(n => n.Rank), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(topology.Nodes.Select(n => n.State), Is.All.EqualTo(NodeState.Active));
            Assert.That(topology.Nodes.Select(n => n.Role), Is.EqualTo(new NodeRole?[] { NodeRole.Controller, NodeRole.Slave, NodeRole.Slave }));
            Assert.That(topology.Controller, Is.EqualTo(mesh[0].Self));
        }
    }

    [Test]
    public async Task Client_is_not_a_mesh_member(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        var joined = 0;
        mesh[0].NodeJoined += (_, _) => Interlocked.Increment(ref joined);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], ClientOptions);

        await client.GetTopologyAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[0].ClientCount, Is.EqualTo(1));
            Assert.That(mesh[0].ConnectedPeers, Has.Count.EqualTo(1));
            Assert.That(joined, Is.EqualTo(1), "only the peer node joined");
            Assert.That(mesh[0].Role, Is.EqualTo(NodeRole.Controller));
        }
    }

    [Test]
    public async Task Client_fails_over_when_its_node_goes_away(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await using var client = new MeshClient([mesh[0].Self, mesh[1].Self], ClientOptions);
        await client.GetTopologyAsync(cancellationToken);

        await mesh[0].StopAsync();
        var topology = await client.GetTopologyAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.ConnectedNode, Is.EqualTo(mesh[1].Self));
            Assert.That(topology.Source, Is.EqualTo(mesh[1].Self));
        }
    }

    [Test]
    public async Task No_available_node_raises_a_client_exception(CancellationToken cancellationToken)
    {
        await using var client = new MeshClient([new NodeAddress(IPAddress.Loopback, ClosedPort())], ClientOptions);

        Assert.That(() => client.GetTopologyAsync(cancellationToken), Throws.InstanceOf<MeshClientException>());
        Assert.That(client.ConnectedNode, Is.Null);
    }

    [Test]
    public void Client_requires_at_least_one_node()
    {
        Assert.That(() => new MeshClient([]), Throws.ArgumentException);
    }

    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
