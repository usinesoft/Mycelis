namespace Mycelis.Mesh;

/// <summary>
/// Immutable snapshot of the mesh as seen by one node: the sorted node list and the ranks derived from it.
/// A node's rank is its 0-based position in the sorted list.
/// </summary>
public sealed class MeshTopology
{
    private readonly NodeAddress[] nodes;
    private readonly HashSet<NodeAddress> outboundOnly;

    /// <param name="outboundOnly">Nodes that can only open connections (see <see cref="INodeInventory.OutboundOnly"/>).</param>
    public MeshTopology(NodeAddress self, IEnumerable<NodeAddress> nodes, IEnumerable<NodeAddress>? outboundOnly = null)
    {
        ArgumentNullException.ThrowIfNull(self);
        ArgumentNullException.ThrowIfNull(nodes);

        Self = self;
        this.nodes = [.. nodes.Append(self).Distinct().Order()];
        SelfRank = Array.BinarySearch(this.nodes, self);
        this.outboundOnly = [.. (outboundOnly ?? []).Where(n => RankOf(n) >= 0)];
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

    /// <summary>
    /// Nodes this node opens connections to: every node with a higher rank, except outbound-only nodes (nobody connects
    /// to them); an outbound-only node connects to every node that is not outbound-only, whatever its rank.
    /// </summary>
    public IEnumerable<NodeAddress> OutgoingPeers => SelfIsOutboundOnly
        ? Peers.Where(n => !IsOutboundOnly(n))
        : nodes.Skip(SelfRank + 1).Where(n => !IsOutboundOnly(n));

    public bool SelfIsOutboundOnly => IsOutboundOnly(Self);

    /// <summary>Whether <paramref name="node"/> can only open connections.</summary>
    public bool IsOutboundOnly(NodeAddress node) => outboundOnly.Contains(node);

    /// <summary>False for a pair of outbound-only nodes: neither can reach the other, so they are never connected.</summary>
    public bool CanConnect(NodeAddress peer) => !(SelfIsOutboundOnly && IsOutboundOnly(peer));

    /// <summary>All known nodes except this one.</summary>
    public IEnumerable<NodeAddress> Peers => nodes.Where(n => n != Self);
}
