namespace Mycelis.Mesh.Tests;

/// <summary>Datacenter and rack: nodes announce theirs, clients move to the closest active node.</summary>
[CancelAfter(20_000)]
public class AffinityTests
{
    private static readonly NodeLocation[] Locations = [new("dc1", "r1"), new("dc2", "r1"), new("dc2", "r2")];

    [TestCase(null, null, "dc1", "r1", 0)]
    [TestCase("dc1", null, "DC1", "r9", 2)]
    [TestCase("dc1", "r1", "dc1", "r1", 3)]
    [TestCase("dc1", "r1", "dc1", "r2", 2)]
    [TestCase("dc1", "r1", "dc2", "r1", 0)]
    [TestCase(null, "r1", "dc2", "r1", 1)]
    [TestCase("dc1", "r1", null, null, 0)]
    public void Closeness_counts_the_datacenter_then_the_rack(string? wantedDatacenter, string? wantedRack, string? datacenter, string? rack, int expected)
    {
        Assert.That(NodeLocation.Closeness(new NodeLocation(wantedDatacenter, wantedRack), new NodeLocation(datacenter, rack)), Is.EqualTo(expected));
    }

    [Test]
    public void Names_are_trimmed_and_checked()
    {
        var location = new NodeLocation("  dc1 ", " ");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(location.Datacenter, Is.EqualTo("dc1"));
            Assert.That(location.Rack, Is.Null);
            Assert.That(new NodeLocation("", null).IsNone, Is.True);
            Assert.That(location, Is.EqualTo(new NodeLocation("DC1", null)), "names ignore case");
            Assert.That(location.ToString(), Is.EqualTo("dc1/-"));
            Assert.That(() => new NodeLocation("dc\n1", null), Throws.ArgumentException);
            Assert.That(() => new NodeLocation(null, new string('r', 256)), Throws.ArgumentException);
        }
    }

    [Test]
    public void Topology_carries_the_locations()
    {
        var snapshot = new MeshTopologySnapshot(NodeAddress.Parse("10.0.0.1:6100"), 4,
        [
            new TopologyNode(NodeAddress.Parse("10.0.0.1:6100"), 0, NodeState.Active, NodeRole.Controller, new NodeLocation("dc1", "r1")),
            new TopologyNode(NodeAddress.Parse("10.0.0.2:6100"), 1, NodeState.Disabled, null, new NodeLocation(null, "r2"), OutboundOnly: true),
            new TopologyNode(NodeAddress.Parse("10.0.0.3:6100"), 2, NodeState.Active, NodeRole.Slave),
        ]);

        Assert.That(MeshTopologySnapshot.TryParse(snapshot.Serialize(), out var parsed) ? parsed.Nodes : null, Is.EqualTo(snapshot.Nodes));
    }

    [Test]
    public async Task Nodes_learn_each_other_s_location_from_heartbeats(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3, locations: Locations);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[0].GetStatus().Select(s => s.Location), Is.EqualTo(Locations));
            Assert.That(mesh[2].GetTopology().Nodes.Select(n => n.Location), Is.EqualTo(Locations));
        }
    }

    [Test]
    public async Task A_client_moves_to_the_closest_node_when_it_connects(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], new MeshClientOptions { Datacenter = "dc2", Rack = "r2" });

        var connected = await client.ConnectAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connected, Is.EqualTo(mesh[2].Self));
            Assert.That(client.ConnectedNode, Is.EqualTo(mesh[2].Self));
        }
    }

    [Test]
    public async Task A_first_request_goes_to_the_closest_node(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], new MeshClientOptions { Datacenter = "dc2", HealthCheckInterval = TimeSpan.Zero });

        await client.GetMetadataAsync(cancellationToken);

        Assert.That(client.ConnectedNode, Is.AnyOf(mesh[1].Self, mesh[2].Self), "any node of dc2");
    }

    [Test]
    public async Task A_client_uses_the_next_closest_node_and_comes_back_when_the_closest_returns(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        mesh[2].Deactivate();
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        await using var client = new MeshClient(
            [mesh[0].Self], new MeshClientOptions { Datacenter = "dc2", Rack = "r2", HealthCheckInterval = TimeSpan.FromMilliseconds(100) });

        var fallback = await client.ConnectAsync(cancellationToken);
        mesh[2].Activate();
        while (client.ConnectedNode != mesh[2].Self)
        {
            await Task.Delay(20, cancellationToken);
        }

        Assert.That(fallback, Is.EqualTo(mesh[1].Self), "same datacenter, other rack, rather than the given node");
    }

    [Test]
    public async Task A_client_whose_node_stops_moves_to_the_next_closest(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], new MeshClientOptions { Datacenter = "dc2", Rack = "r2", HealthCheckInterval = TimeSpan.Zero });
        await client.ConnectAsync(cancellationToken);

        mesh[2].Deactivate();
        var topology = await client.GetTopologyAsync(cancellationToken);

        Assert.That(topology.Source, Is.EqualTo(mesh[1].Self), "dc2 rather than the first given node");
    }

    [Test]
    public async Task A_client_without_location_stays_on_the_first_node(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        await using var client = new MeshClient([mesh[0].Self, mesh[2].Self]);

        await client.ConnectAsync(cancellationToken);
        await client.GetTopologyAsync(cancellationToken);

        Assert.That(client.ConnectedNode, Is.EqualTo(mesh[0].Self));
    }

    private static async Task<TestMesh> StartAsync(CancellationToken cancellationToken)
    {
        var mesh = TestMesh.Create(3, locations: Locations);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        return mesh;
    }
}
