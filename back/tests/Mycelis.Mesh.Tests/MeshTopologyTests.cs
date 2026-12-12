namespace Mycelis.Mesh.Tests;

public class MeshTopologyTests
{
    private static readonly NodeAddress A = NodeAddress.Parse("10.0.0.1:6100");
    private static readonly NodeAddress B = NodeAddress.Parse("10.0.0.2:6100");
    private static readonly NodeAddress C = NodeAddress.Parse("10.0.0.2:6101");
    private static readonly NodeAddress D = NodeAddress.Parse("10.0.0.3:6100");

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
