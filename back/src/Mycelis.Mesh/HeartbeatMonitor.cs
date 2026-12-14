namespace Mycelis.Mesh;

/// <summary>Liveness of a peer, as judged from its heartbeats.</summary>
public enum NodeState
{
    /// <summary>No heartbeat received yet, or too many heartbeats missed. Not sent heartbeats.</summary>
    Disabled = 0,

    /// <summary>Heartbeats arrive regularly.</summary>
    Active = 1,
}

/// <summary>What a node knows about a peer from its heartbeats; version, role and leader come from the last one.</summary>
/// <param name="Location">From the last heartbeat; kept while disabled (a node does not move).</param>
internal readonly record struct PeerHealth(NodeState State, long? MetadataVersion, NodeRole? Role, TimeSpan? SinceLastHeartbeat, NodeAddress? Leader = null, NodeLocation? Location = null);

/// <summary>
/// Tracks the last heartbeat of every peer, with the metadata version and role it reported. A peer becomes <see cref="NodeState.Active"/> when a heartbeat arrives
/// and <see cref="NodeState.Disabled"/> when neither a heartbeat nor another frame sent while active (<see cref="OnFrame"/>)
/// arrived for longer than <c>timeout</c>. Only a heartbeat re-activates a disabled peer: it brings its version and role.
/// <para>
/// A peer's metadata version never goes down while it stays connected (a node never lowers its own): a heartbeat built
/// before the peer committed a change may arrive after the metadata it pushed, and must not undo
/// <see cref="NoteMetadataVersion"/>. Only on a new connection (<see cref="OnNewConnection"/>; the peer may have
/// restarted without its metadata) does the next heartbeat set the version as reported.
/// </para>
/// </summary>
internal sealed class HeartbeatMonitor(TimeProvider time, TimeSpan timeout)
{
    private readonly Lock sync = new();
    private readonly Dictionary<NodeAddress, Entry> peers = [];

    public TimeSpan Timeout => timeout;

    /// <summary>Records a heartbeat. Returns <c>true</c> if the peer was disabled and is now active.</summary>
    public bool OnHeartbeat(NodeAddress peer, long metadataVersion, NodeRole role, NodeAddress? leader = null, NodeLocation? location = null)
    {
        lock (sync)
        {
            if (!peers.TryGetValue(peer, out var entry))
            {
                peers[peer] = entry = new Entry();
            }

            entry.LastHeartbeat = time.GetTimestamp();
            entry.MetadataVersion = entry.ExactNext ? metadataVersion : Math.Max(entry.MetadataVersion, metadataVersion);
            entry.ExactNext = false;
            entry.Role = role;
            entry.Location = location;
            entry.Leader = leader;
            var activated = entry.State == NodeState.Disabled;
            entry.State = NodeState.Active;
            return activated;
        }
    }

    /// <summary>
    /// A frame the peer sent while active: it is alive. Keeps an active peer active; never activates a disabled or unknown
    /// one, and leaves <see cref="PeerHealth.SinceLastHeartbeat"/> alone.
    /// </summary>
    public void OnFrame(NodeAddress peer)
    {
        lock (sync)
        {
            if (peers.TryGetValue(peer, out var entry) && entry.State == NodeState.Active)
            {
                entry.LastFrame = time.GetTimestamp();
            }
        }
    }

    /// <summary>
    /// The peer has at least <paramref name="metadataVersion"/>: it sent us that metadata. Without this a node that
    /// adopted the controller's push would, until the controller's next heartbeat, see itself ahead of the controller,
    /// put itself in position and refuse the controller's next proposal.
    /// </summary>
    public void NoteMetadataVersion(NodeAddress peer, long metadataVersion)
    {
        lock (sync)
        {
            if (peers.TryGetValue(peer, out var entry))
            {
                entry.MetadataVersion = Math.Max(entry.MetadataVersion, metadataVersion);
            }
        }
    }

    /// <summary>A new connection with the peer: its next heartbeat gives its version as it is (it may have restarted).</summary>
    public void OnNewConnection(NodeAddress peer)
    {
        lock (sync)
        {
            if (peers.TryGetValue(peer, out var entry))
            {
                entry.ExactNext = true;
            }
        }
    }

    /// <summary>Disables every active peer whose last heartbeat and last live frame are older than the timeout; returns them.</summary>
    public IReadOnlyList<NodeAddress> Sweep()
    {
        List<NodeAddress> disabled = [];
        lock (sync)
        {
            foreach (var (peer, entry) in peers)
            {
                if (entry.State == NodeState.Active && time.GetElapsedTime(Math.Max(entry.LastHeartbeat, entry.LastFrame)) > timeout)
                {
                    entry.State = NodeState.Disabled;
                    disabled.Add(peer);
                }
            }
        }

        return disabled;
    }

    public bool IsActive(NodeAddress peer) => Get(peer).State == NodeState.Active;

    public PeerHealth Get(NodeAddress peer)
    {
        lock (sync)
        {
            return peers.TryGetValue(peer, out var entry)
                ? new PeerHealth(entry.State, entry.MetadataVersion, entry.Role, time.GetElapsedTime(entry.LastHeartbeat), entry.Leader, entry.Location)
                : new PeerHealth(NodeState.Disabled, null, null, null);
        }
    }

    private sealed class Entry
    {
        public long LastHeartbeat { get; set; }

        /// <summary>Timestamp of the last frame other than a heartbeat that proved the peer alive.</summary>
        public long LastFrame { get; set; }

        public long MetadataVersion { get; set; }

        /// <summary>The next heartbeat sets <see cref="MetadataVersion"/> as reported, even lower.</summary>
        public bool ExactNext { get; set; } = true;

        public NodeRole Role { get; set; }

        public NodeLocation? Location { get; set; }

        public NodeAddress? Leader { get; set; }

        public NodeState State { get; set; }
    }
}
