namespace Mycelis.Mesh;

/// <summary>Mesh configuration, bound from the <c>Mesh</c> configuration section.</summary>
public sealed class MeshOptions
{
    public const string SectionName = "Mesh";

    /// <summary>Host (IP or host name) this node listens on. Host names are resolved at startup.</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>TCP port this node listens on.</summary>
    public int Port { get; set; } = 6100;

    /// <summary>All nodes of the mesh (this node may be included or not).</summary>
    public List<NodeEndpointOptions> Nodes { get; set; } = [];

    /// <summary>Delay between attempts to connect to higher-rank nodes that are not connected.</summary>
    public TimeSpan ConnectRetryInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Time allowed for a TCP connect plus handshake.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Largest frame payload accepted or sent, in bytes (includes the 1-byte message kind).</summary>
    public uint MaxMessageSize { get; set; } = 16 * 1024 * 1024;

    /// <summary>How often every node sends a heartbeat to every active peer.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>A peer is disabled after this many heartbeat intervals without a heartbeat from it.</summary>
    public int MissedHeartbeatsBeforeDisabled { get; set; } = 3;

    /// <summary>Time a node waits for a peer to acknowledge a client command routed to it.</summary>
    public TimeSpan ForwardTimeout { get; set; } = TimeSpan.FromSeconds(2);
}

public sealed class NodeEndpointOptions
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; }
}
