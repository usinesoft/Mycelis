namespace Mycelis.Mesh;

/// <summary>Role of a node in the controller election. Sent in every heartbeat.</summary>
public enum NodeRole : byte
{
    Slave = 0,
    ControllerCandidate = 1,
    Controller = 2,

    /// <summary>The node has no active peer. A single node can not be controller. Initial role.</summary>
    HomeAlone = 3,
}

public static class NodeRoleExtensions
{
    /// <summary>Lower-case name used by the monitoring API, the dashboard and the console client.</summary>
    public static string ToDisplayName(this NodeRole role) => role switch
    {
        NodeRole.Controller => "controller",
        NodeRole.ControllerCandidate => "candidate",
        NodeRole.HomeAlone => "home-alone",
        _ => "slave",
    };
}

/// <summary>A node competing for the controller role: itself or one of its active peers.</summary>
internal readonly record struct Contender(NodeAddress Node, int Rank, long MetadataVersion);

/// <summary>
/// Controller election rules, evaluated by every node at each heartbeat cycle.
/// <list type="bullet">
/// <item>A node without any active peer is <see cref="NodeRole.HomeAlone"/>, whatever its previous role.</item>
/// <item>The node in position to be controller is, among the node itself and its active peers, the lowest-rank
/// node of those with the highest metadata version. Each node follows (votes for) the node it sees in position and
/// sends it in its heartbeats.</item>
/// <item>A node not in that position becomes a slave.</item>
/// <item>A slave (or home-alone node) in that position becomes <see cref="NodeRole.ControllerCandidate"/>.</item>
/// <item>A candidate becomes <see cref="NodeRole.Controller"/> once a majority of all the nodes in the inventory
/// (itself included) follows it as slaves, and every active peer reports <see cref="NodeRole.Slave"/>.
/// A sitting controller therefore blocks any candidate until it steps down.</item>
/// <item>A controller that loses that majority goes back to candidate.</item>
/// </list>
/// Every node votes for one node at a time and two majorities always share a node, so two groups that can not see
/// each other can not both elect a controller.
/// During startup (the first <c>HeartbeatInterval × MissedHeartbeatsBeforeDisabled</c>) a node keeps its role until
/// it has heard from every known peer: a peer not heard from yet is not known to be absent.
/// </summary>
internal static class ControllerElection
{
    /// <summary>Smallest majority of <paramref name="nodeCount"/> nodes.</summary>
    public static int Quorum(int nodeCount) => (nodeCount / 2) + 1;

    public static NodeAddress InPosition(IEnumerable<Contender> contenders) =>
        contenders
            .OrderByDescending(c => c.MetadataVersion)
            .ThenBy(c => c.Rank)
            .First()
            .Node;

    /// <param name="hasQuorum">The node and the active slave peers that follow it make a majority of all nodes.</param>
    public static NodeRole NextRole(NodeRole current, bool hasActivePeers, bool isInPosition, bool hasQuorum, bool allActivePeersAreSlaves)
    {
        if (!hasActivePeers)
        {
            return NodeRole.HomeAlone;
        }

        if (!isInPosition)
        {
            return NodeRole.Slave;
        }

        return current switch
        {
            NodeRole.Slave or NodeRole.HomeAlone => NodeRole.ControllerCandidate,
            NodeRole.ControllerCandidate when hasQuorum && allActivePeersAreSlaves => NodeRole.Controller,
            NodeRole.Controller when !hasQuorum => NodeRole.ControllerCandidate,
            _ => current,
        };
    }
}
