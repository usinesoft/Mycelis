namespace Mycelis.Mesh;

public sealed class NodeEventArgs(NodeAddress node) : EventArgs
{
    public NodeAddress Node { get; } = node;
}

public sealed class NodeStateChangedEventArgs(NodeAddress node, NodeState state) : EventArgs
{
    public NodeAddress Node { get; } = node;

    public NodeState State { get; } = state;
}

public sealed class RoleChangedEventArgs(NodeRole previous, NodeRole current) : EventArgs
{
    public NodeRole Previous { get; } = previous;

    public NodeRole Current { get; } = current;
}

/// <param name="source">Where the new metadata came from: this node (it applied a change as controller) or a peer.</param>
public sealed class MetadataChangedEventArgs(MeshMetadata metadata, NodeAddress source) : EventArgs
{
    public MeshMetadata Metadata { get; } = metadata;

    public NodeAddress Source { get; } = source;
}

public sealed class MessageReceivedEventArgs(NodeAddress from, ReadOnlyMemory<byte> payload) : EventArgs
{
    public NodeAddress From { get; } = from;

    public ReadOnlyMemory<byte> Payload { get; } = payload;
}

public enum ConnectionDirection
{
    None,
    Outgoing,
    Incoming,
}

/// <summary>Monitoring snapshot of one node, as seen from the local node.</summary>
/// <param name="MetadataVersion">Version from the node's last heartbeat (own version for self); null if none yet.</param>
/// <param name="Role">Role from the node's last heartbeat (own role for self); null if none yet.</param>
/// <param name="SinceLastHeartbeat">Time since the node's last heartbeat; null for self or if none yet.</param>
/// <param name="Location">Where the node runs (own options for self, else from its heartbeats); null if not heard from yet.</param>
/// <param name="IsOutboundOnly">The node can only open connections (node list); with an outbound-only self, such a node is never connected.</param>
public sealed record NodeStatus(
    NodeAddress Address,
    int Rank,
    bool IsSelf,
    bool IsConnected,
    ConnectionDirection Direction,
    NodeState State,
    long? MetadataVersion,
    NodeRole? Role,
    TimeSpan? SinceLastHeartbeat,
    long MessagesSent,
    long MessagesReceived,
    long BytesSent,
    long BytesReceived,
    long HeartbeatsSent,
    long HeartbeatsReceived,
    NodeLocation? Location = null,
    bool IsOutboundOnly = false);
