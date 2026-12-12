namespace Mycelis.Mesh;

/// <summary>
/// Immutable snapshot of the mesh as seen by one node: the sorted node list and the ranks derived from it.
/// A node's rank is its 0-based position in the sorted list.
/// </summary>
public sealed class MeshTopology
{
    private readonly NodeAddress[] nodes;

    public MeshTopology(NodeAddress self, IEnumerable<NodeAddress> nodes)
    {
        ArgumentNullException.ThrowIfNull(self);
        ArgumentNullException.ThrowIfNull(nodes);

        Self = self;
        this.nodes = [.. nodes.Append(self).Distinct().Order()];
        SelfRank = Array.BinarySearch(this.nodes, self);
    }

    public NodeAddress Self { get; }

    public int SelfRank { get; }

    public IReadOnlyList<NodeAddress> Nodes => nodes;

    /// <summary>Rank of <paramref name="node"/>, or -1 if the node is unknown.</summary>
    public int RankOf(NodeAddress node)
    {
        var index = Array.BinarySearch(nodes, node);
        return index >= 0 ? index : -1;
    }

    /// <summary>Nodes this node initiates connections to: every node with a higher rank.</summary>
    public IEnumerable<NodeAddress> OutgoingPeers => nodes.Skip(SelfRank + 1);

    /// <summary>All known nodes except this one.</summary>
    public IEnumerable<NodeAddress> Peers => nodes.Where(n => n != Self);
}
