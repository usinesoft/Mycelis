namespace Mycelis.Mesh;

/// <summary>Mesh configuration, bound from the <c>Mesh</c> configuration section.</summary>
public sealed class MeshOptions
{
    public const string SectionName = "Mesh";

    /// <summary>Host (IP or host name) this node listens on. Host names are resolved at startup.</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>TCP port this node listens on.</summary>
    public int Port { get; set; } = 6100;

    /// <summary>
    /// The datacenter this node runs in (optional). Sent to the peers in heartbeats and to clients in the topology:
    /// a client that gives its own (<see cref="MeshClientOptions.Datacenter"/>) moves to a node in the same one.
    /// </summary>
    public string? Datacenter { get; set; }

    /// <summary>The rack this node runs in (optional): after the datacenter, a client prefers a node in its own rack.</summary>
    public string? Rack { get; set; }

    /// <summary>
    /// TLS on every connection, set the same on every node (<see cref="MeshTlsOptions"/>): a node accepts a peer only
    /// with the same certificate, and clients must use TLS (<see cref="MeshClientOptions.UseTls"/>).
    /// </summary>
    public MeshTlsOptions Tls { get; set; } = new();

    /// <summary>All nodes of the mesh (this node may be included or not).</summary>
    public List<NodeEndpointOptions> Nodes { get; set; } = [];

    /// <summary>Delay between attempts to connect to higher-rank nodes that are not connected.</summary>
    public TimeSpan ConnectRetryInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Time allowed for a TCP connect plus handshake.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Largest frame payload accepted or sent, in bytes (includes the 1-byte message kind).</summary>
    public uint MaxMessageSize { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// Largest page of a sync answer (catch-up of a replica or a new master), in bytes, capped by
    /// <see cref="MaxMessageSize"/>. A larger answer goes in several pages, one request each, so a catch-up of any size
    /// fits and other traffic to the peer waits for at most one page.
    /// </summary>
    public int SyncPageSize { get; set; } = 1024 * 1024;

    /// <summary>
    /// How long a node keeps a paged sync answer after the requester last asked for a page. The requester then has to
    /// start again.
    /// </summary>
    public TimeSpan SyncSessionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A streamed feed (<see cref="DataChangeKind.FeedPage"/>) holds its collection's changes from its first page to
    /// its last: the master drops it (and lets the changes go on) when its sender sends no page for this long. It is also
    /// how long the master waits for a replica to take a page (the last one builds the indexes); a replica that takes
    /// longer leaves the feed and catches up afterwards.
    /// </summary>
    public TimeSpan FeedSessionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a node keeps the delete markers of its collections: each node drops, about every sixteenth of it, the
    /// markers up to the version the collection had this long ago (<see cref="CollectionStore.PurgeMarkers"/>). A node
    /// that comes back after more than this (behind that version) catches up with a full copy instead of the changes.
    /// <see cref="Timeout.InfiniteTimeSpan"/> keeps them forever.
    /// </summary>
    public TimeSpan MarkerRetention { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How many versions a node's copy of a collection may be behind its master for the controller to move the
    /// collection's master there when it balances (the copy must also follow that master). A node that holds less
    /// waits until it has synchronized: it never becomes master of data it does not hold.
    /// </summary>
    public long RebalanceMaxLag { get; set; } = 1000;

    /// <summary>
    /// Recovery only: this node ignores the mesh's access list (<see cref="MeshAccess"/>), so any client connected to it
    /// is admin, token or not, e.g. to replace lost admin tokens. Restart the node without it right after: it is as open
    /// as a mesh without access control, to anyone who reaches its port.
    /// </summary>
    public bool OpenAccess { get; set; }

    /// <summary>How often every node sends a heartbeat to every active peer.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>A peer is disabled after this many heartbeat intervals without a heartbeat from it.</summary>
    public int MissedHeartbeatsBeforeDisabled { get; set; } = 3;

    /// <summary>Time a node waits for a peer to acknowledge a client command routed to it.</summary>
    public TimeSpan ForwardTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Where the node saves its metadata and data (<see cref="JsonFileMeshStorage"/>), in a sub-folder named after its
    /// address, so several nodes can share it. Relative paths start at the executable's folder. Null or empty: memory
    /// only, everything is lost when the node stops.
    /// </summary>
    public string? DataDirectory { get; set; }

    /// <summary>The folder of node <paramref name="self"/> under <see cref="DataDirectory"/>, or null when there is none.</summary>
    public string? NodeDataDirectory(NodeAddress self, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(self);
        if (string.IsNullOrWhiteSpace(DataDirectory))
        {
            return null;
        }

        var folder = string.Concat(self.ToString().Select(c => c is ':' or '[' or ']' ? '_' : c));
        return Path.GetFullPath(Path.Combine(baseDirectory, DataDirectory, folder));
    }
}

public sealed class NodeEndpointOptions
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; }

    /// <summary>
    /// The node can only open connections (e.g. a PC behind NAT or a firewall): it connects to every other node and
    /// nobody connects to it; two such nodes are not connected at all. Set it in the node list of every node, the
    /// node's own entry included: that is where every node, the node itself too, reads it.
    /// </summary>
    public bool OutboundOnly { get; set; }
}
