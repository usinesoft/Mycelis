namespace Mycelis.Mesh.Tests;

public class MeshTopologyTests
{
    private static readonly NodeAddress A = NodeAddress.Parse("10.0.0.1:6100");
    private static readonly NodeAddress B = NodeAddress.Parse("10.0.0.2:6100");
    private static readonly NodeAddress C = NodeAddress.Parse("10.0.0.2:6101");
    private static readonly NodeAddress D = NodeAddress.Parse("10.0.0.3:6100");

    [TestCase(0, new[] { 2 })]
    [TestCase(1, new[] { 0, 2 })]
    [TestCase(2, new int[0])]
    [TestCase(3, new[] { 0, 2 })]
    public void Outbound_only_nodes_open_every_connection_and_never_reach_each_other(int self, int[] expected)
    {
        // B (rank 1) and D (rank 3) can only open connections.
        NodeAddress[] nodes = [A, B, C, D];
        var topology = new MeshTopology(nodes[self], nodes, [B, D]);

        Assert.That(topology.OutgoingPeers, Is.EqualTo(expected.Select(i => nodes[i])));
    }

    [Test]
    public void Two_outbound_only_nodes_can_not_connect()
    {
        var fromB = new MeshTopology(B, [A, B, C, D], [B, D]);
        var fromA = new MeshTopology(A, [A, B, C, D], [B, D]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fromB.CanConnect(D), Is.False);
            Assert.That(fromB.CanConnect(A), Is.True);
            Assert.That(fromA.CanConnect(B), Is.True);
            Assert.That(fromB.SelfIsOutboundOnly && fromB.IsOutboundOnly(D) && !fromB.IsOutboundOnly(C), Is.True);
        }
    }

    [Test]
    public void Rank_is_the_position_in_the_sorted_list()
    {
        var topology = new MeshTopology(C, [D, B, A, C]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(topology.Nodes, Is.EqualTo(new[] { A, B, C, D }));
            Assert.That(topology.SelfRank, Is.EqualTo(2));
            Assert.That(topology.RankOf(A), Is.Zero);
            Assert.That(topology.RankOf(D), Is.EqualTo(3));
        }
    }

    [Test]
    public void Self_is_added_when_missing_and_duplicates_are_removed()
    {
        var topology = new MeshTopology(B, [A, A, D]);

        Assert.That(topology.Nodes, Is.EqualTo(new[] { A, B, D }));
    }

    [Test]
    public void Unknown_node_has_rank_minus_one()
    {
        var topology = new MeshTopology(A, [B]);

        Assert.That(topology.RankOf(D), Is.EqualTo(-1));
    }

    [Test]
    public void A_node_connects_only_to_higher_ranks()
    {
        var topology = new MeshTopology(B, [A, B, C, D]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(topology.OutgoingPeers, Is.EqualTo(new[] { C, D }));
            Assert.That(topology.Peers, Is.EqualTo(new[] { A, C, D }));
        }
    }

    [Test]
    public void Highest_rank_node_has_no_outgoing_peers()
    {
        var topology = new MeshTopology(D, [A, B, C, D]);

        Assert.That(topology.OutgoingPeers, Is.Empty);
    }

    [Test]
    public void Ranks_shift_when_a_lower_node_joins()
    {
        var before = new MeshTopology(C, [B, C]);
        var after = new MeshTopology(C, [A, B, C]);

        Assert.That((before.SelfRank, after.SelfRank), Is.EqualTo((1, 2)));
    }
}
