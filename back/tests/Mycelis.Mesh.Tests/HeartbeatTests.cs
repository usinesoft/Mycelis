using Microsoft.Extensions.Time.Testing;

namespace Mycelis.Mesh.Tests;

public class HeartbeatMessageTests
{
    [TestCase("127.0.0.1:6100", 0L, NodeRole.Slave)]
    [TestCase("10.1.2.3:65535", long.MaxValue, NodeRole.ControllerCandidate)]
    [TestCase("[::1]:6100", 42L, NodeRole.Controller)]
    public void Heartbeat_round_trips(string sender, long version, NodeRole role)
    {
        var heartbeat = new HeartbeatMessage(NodeAddress.Parse(sender), version, role);

        Assert.That(HeartbeatMessage.TryParse(heartbeat.Serialize(), out var parsed) ? parsed : null, Is.EqualTo(heartbeat));
    }

    [Test]
    public void Ipv4_heartbeat_has_the_documented_layout()
    {
        var bytes = new HeartbeatMessage(NodeAddress.Parse("10.0.0.1:258"), 1, NodeRole.Controller).Serialize();

        Assert.That(bytes, Is.EqualTo(new byte[] { 4, 10, 0, 0, 1, 0x02, 0x01, 1, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0 }));
    }

    [Test]
    public void Heartbeat_carries_the_location()
    {
        var heartbeat = new HeartbeatMessage(NodeAddress.Parse("10.0.0.2:6100"), 3, NodeRole.Slave, null, new NodeLocation("dc", "r1"));
        var bytes = heartbeat.Serialize();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bytes[^7..], Is.EqualTo(new byte[] { 0, 2, (byte)'d', (byte)'c', 2, (byte)'r', (byte)'1' }), "no leader, then datacenter and rack");
            Assert.That(HeartbeatMessage.TryParse(bytes, out var parsed) ? parsed : null, Is.EqualTo(heartbeat));
        }
    }

    [Test]
    public void A_heartbeat_without_location_is_read_as_none()
    {
        byte[] withoutLocation = [4, 10, 0, 0, 1, 0x02, 0x01, 1, 0, 0, 0, 0, 0, 0, 0, 2, 0];

        Assert.That(HeartbeatMessage.TryParse(withoutLocation, out var parsed) ? parsed : null,
            Is.EqualTo(new HeartbeatMessage(NodeAddress.Parse("10.0.0.1:258"), 1, NodeRole.Controller)));
    }

    [Test]
    public void Heartbeat_carries_the_followed_node()
    {
        var heartbeat = new HeartbeatMessage(NodeAddress.Parse("10.0.0.2:6100"), 3, NodeRole.Slave, NodeAddress.Parse("10.0.0.1:258"));
        var bytes = heartbeat.Serialize();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bytes[^10..], Is.EqualTo(new byte[] { 0, 4, 10, 0, 0, 1, 0x02, 0x01, 0, 0 }), "role, the leader address, no location");
            Assert.That(HeartbeatMessage.TryParse(bytes, out var parsed) ? parsed : null, Is.EqualTo(heartbeat));
        }
    }

    [Test]
    public void Heartbeat_carries_the_collections_its_sender_masters()
    {
        var heartbeat = new HeartbeatMessage(NodeAddress.Parse("10.0.0.1:258"), 1, NodeRole.Controller, Collections: [new CollectionMark(2, 0x0102, 3)]);
        var bytes = heartbeat.Serialize();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bytes[^22..], Is.EqualTo(new byte[] { 1, 0, 2, 0, 0, 0, 2, 1, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0 }),
                "count (uint16), index (uint32), version and segment start (int64)");
            Assert.That(bytes[..^22], Is.EqualTo(new HeartbeatMessage(NodeAddress.Parse("10.0.0.1:258"), 1, NodeRole.Controller).Serialize()), "after the location");
            Assert.That(HeartbeatMessage.TryParse(bytes, out var parsed) ? parsed : null, Is.EqualTo(heartbeat));
            Assert.That(HeartbeatMessage.TryParse(bytes.AsSpan(..^1), out _), Is.False, "cut short");
            Assert.That(HeartbeatMessage.TryParse([.. bytes[..^22], 0, 0], out _), Is.False, "an empty block is not written");
            Assert.That(() => new HeartbeatMessage(NodeAddress.Parse("10.0.0.1:258"), 1, NodeRole.Controller,
                Collections: [.. Enumerable.Range(0, HeartbeatMessage.MaxCollections + 1).Select(i => new CollectionMark((uint)i, 1, 1))]).Serialize(), Throws.ArgumentException);
        }
    }

    [Test]
    public void Heartbeat_with_trailing_bytes_is_rejected()
    {
        var bytes = new HeartbeatMessage(NodeAddress.Parse("10.0.0.1:6100"), 1, NodeRole.Slave).Serialize();

        Assert.That(HeartbeatMessage.TryParse([.. bytes, 0], out _), Is.False);
    }

    [Test]
    public void Truncated_heartbeat_is_rejected()
    {
        var bytes = new HeartbeatMessage(NodeAddress.Parse("10.0.0.1:6100"), 1, NodeRole.Slave).Serialize();

        Assert.That(HeartbeatMessage.TryParse(bytes.AsSpan(..^1), out _), Is.False);
    }

    [Test]
    public void Heartbeat_with_invalid_address_length_is_rejected()
    {
        Assert.That(HeartbeatMessage.TryParse([5, 1, 2, 3, 4, 5, 0x10, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], out _), Is.False);
    }

    [Test]
    public void Heartbeat_with_unknown_role_is_rejected()
    {
        var bytes = new HeartbeatMessage(NodeAddress.Parse("10.0.0.1:6100"), 1, NodeRole.Slave).Serialize();
        bytes[^4] = 9;

        Assert.That(HeartbeatMessage.TryParse(bytes, out _), Is.False);
    }
}

public class HeartbeatMonitorTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private static readonly NodeAddress Peer = NodeAddress.Parse("10.0.0.2:6100");

    private FakeTimeProvider time = null!;
    private HeartbeatMonitor monitor = null!;

    [SetUp]
    public void SetUp()
    {
        time = new FakeTimeProvider();
        monitor = new HeartbeatMonitor(time, Interval * 3);
    }

    [Test]
    public void Peer_never_heard_from_is_disabled()
    {
        Assert.That(monitor.Get(Peer), Is.EqualTo(new PeerHealth(NodeState.Disabled, null, null, null)));
    }

    [Test]
    public void A_connected_peer_version_never_goes_down_until_it_reconnects()
    {
        monitor.OnHeartbeat(Peer, 3, NodeRole.Controller);
        monitor.NoteMetadataVersion(Peer, 5); // It pushed version 5 ...
        monitor.OnHeartbeat(Peer, 4, NodeRole.Controller); // ... after building this heartbeat.
        var afterLateHeartbeat = monitor.Get(Peer).MetadataVersion;
        monitor.NoteMetadataVersion(NodeAddress.Parse("10.0.0.9:6100"), 9); // Unknown peer: ignored.

        monitor.OnNewConnection(Peer); // It restarted, without its metadata.
        monitor.OnHeartbeat(Peer, 0, NodeRole.HomeAlone);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterLateHeartbeat, Is.EqualTo(5));
            Assert.That(monitor.Get(Peer).MetadataVersion, Is.Zero);
            Assert.That(monitor.Get(NodeAddress.Parse("10.0.0.9:6100")).MetadataVersion, Is.Null);
        }
    }

    [Test]
    public void First_heartbeat_activates_the_peer()
    {
        var activated = monitor.OnHeartbeat(Peer, 7, NodeRole.Slave);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activated, Is.True);
            Assert.That(monitor.Get(Peer).State, Is.EqualTo(NodeState.Active));
            Assert.That(monitor.Get(Peer).MetadataVersion, Is.EqualTo(7));
        }
    }

    [Test]
    public void Further_heartbeats_do_not_report_a_change()
    {
        monitor.OnHeartbeat(Peer, 0, NodeRole.Slave);
        time.Advance(Interval);

        Assert.That(monitor.OnHeartbeat(Peer, 0, NodeRole.Slave), Is.False);
    }

    [Test]
    public void Peer_stays_active_up_to_three_missed_heartbeats()
    {
        monitor.OnHeartbeat(Peer, 0, NodeRole.Slave);
        time.Advance(Interval * 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(monitor.Sweep(), Is.Empty);
            Assert.That(monitor.IsActive(Peer), Is.True);
        }
    }

    [Test]
    public void Peer_is_disabled_after_three_missed_heartbeats()
    {
        monitor.OnHeartbeat(Peer, 0, NodeRole.Slave);
        time.Advance(Interval * 3 + TimeSpan.FromMilliseconds(1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(monitor.Sweep(), Is.EqualTo(new[] { Peer }));
            Assert.That(monitor.IsActive(Peer), Is.False);
            Assert.That(monitor.Sweep(), Is.Empty, "a disabled peer is reported once");
        }
    }

    [Test]
    public void Disabled_peer_is_reactivated_by_a_heartbeat()
    {
        monitor.OnHeartbeat(Peer, 0, NodeRole.Slave);
        time.Advance(Interval * 4);
        monitor.Sweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(monitor.OnHeartbeat(Peer, 1, NodeRole.Slave), Is.True);
            Assert.That(monitor.Get(Peer), Is.EqualTo(new PeerHealth(NodeState.Active, 1, NodeRole.Slave, TimeSpan.Zero)));
        }
    }

    [Test]
    public void A_live_frame_keeps_an_active_peer_active()
    {
        monitor.OnHeartbeat(Peer, 0, NodeRole.Slave);
        time.Advance(Interval * 3);
        monitor.OnFrame(Peer);
        time.Advance(Interval * 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(monitor.Sweep(), Is.Empty);
            Assert.That(monitor.IsActive(Peer), Is.True);
            Assert.That(monitor.Get(Peer).SinceLastHeartbeat, Is.EqualTo(Interval * 6), "a frame is not a heartbeat");
        }

        time.Advance(Interval);
        Assert.That(monitor.Sweep(), Is.EqualTo(new[] { Peer }), "disabled once frames stop too");
    }

    [Test]
    public void A_live_frame_never_activates_a_peer()
    {
        monitor.OnFrame(Peer);
        Assert.That(monitor.Get(Peer).State, Is.EqualTo(NodeState.Disabled), "unknown peer");

        monitor.OnHeartbeat(Peer, 0, NodeRole.Slave);
        time.Advance(Interval * 4);
        monitor.Sweep();
        monitor.OnFrame(Peer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(monitor.IsActive(Peer), Is.False, "only a heartbeat re-activates");
            Assert.That(monitor.OnHeartbeat(Peer, 0, NodeRole.Slave), Is.True);
        }
    }
}
