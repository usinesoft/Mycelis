namespace Mycelis.Mesh.Tests;

/// <summary>
/// Nodes that can only open connections, on a real mesh of four: ranks 0 and 2 are outbound-only, so rank 0 connects to
/// a higher rank (2 is skipped), and rank 1 does not connect to rank 2 although 2 is higher.
/// </summary>
[CancelAfter(20_000)]
public class OutboundOnlyTests
{
    private static readonly int[] Outbound = [0, 2];

    [Test]
    public async Task Outbound_only_nodes_connect_to_every_other_node_but_each_other(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(4, outboundOnly: Outbound);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        var fromO0 = mesh[0].GetStatus();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[1].ConnectedPeers, Has.Count.EqualTo(3), "a normal node is connected to every node");
            Assert.That(mesh[0].ConnectedPeers, Is.EquivalentTo(new[] { mesh[1].Self, mesh[3].Self }));
            Assert.That(mesh[2].ConnectedPeers, Is.EquivalentTo(new[] { mesh[1].Self, mesh[3].Self }));
            Assert.That(fromO0.Where(s => s.IsConnected).Select(s => s.Direction), Is.All.EqualTo(ConnectionDirection.Outgoing), "it opened them all");
            Assert.That(mesh[1].GetStatus().Single(s => s.Address == mesh[2].Self).Direction, Is.EqualTo(ConnectionDirection.Incoming), "rank 1 did not dial rank 2");
            Assert.That(fromO0.Single(s => s.Address == mesh[2].Self).State, Is.EqualTo(NodeState.Disabled), "never heard from");
            Assert.That(fromO0.Where(s => s.IsOutboundOnly).Select(s => s.Address), Is.EquivalentTo(new[] { mesh[0].Self, mesh[2].Self }));
            Assert.That(mesh[1].GetTopology().Nodes.Select(n => n.OutboundOnly), Is.EqualTo(new[] { true, false, true, false }));
        }
    }

    [Test]
    public async Task The_mesh_elects_a_controller_and_replicates_to_outbound_only_nodes(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(4, outboundOnly: Outbound);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        while (!(mesh[0].Role == NodeRole.Controller && mesh.Nodes.Count(n => n.Controller == mesh[0].Self) == 3))
        {
            await Task.Delay(20, cancellationToken);
        }

        await using var client = new MeshClient([mesh[1].Self]);
        await client.ChangeCollectionAsync(new CollectionChange(CollectionOperation.Add, "first"), cancellationToken);
        var added = await client.ChangeCollectionAsync(new CollectionChange(CollectionOperation.Add, "orders"), cancellationToken);
        var put = await client.PutAsync("orders", new DataItem("k", [], "v"u8.ToArray()), cancellationToken);
        while (mesh.Nodes.Any(n => n.GetItem("orders", "k") is null))
        {
            await Task.Delay(20, cancellationToken);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(added.Status, Is.EqualTo(CollectionChangeStatus.Done));
            Assert.That(mesh[0].Metadata.MasterOf("orders"), Is.EqualTo(mesh[1].Self), "the second collection goes to a normal node");
            Assert.That(put.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(mesh[2].Metadata.Version, Is.EqualTo(mesh[0].Metadata.Version), "an outbound-only node gets the metadata through the others");
        }
    }

    [Test]
    public async Task A_restarted_outbound_only_node_connects_again(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(4, outboundOnly: Outbound);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        await mesh.RestartAsync(2);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        Assert.That(mesh[2].ConnectedPeers, Is.EquivalentTo(new[] { mesh[1].Self, mesh[3].Self }));
    }
}
