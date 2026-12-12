using System.Collections.Concurrent;

namespace Mycelis.Mesh.Tests;

/// <summary>Heartbeats over real loopback sockets (interval 100 ms, disabled after 3 missed).</summary>
[CancelAfter(15_000)]
public class MeshHeartbeatTests
{
    [Test]
    public async Task All_nodes_become_active_for_each_other(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);

        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        var status = mesh[0].GetStatus();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Select(s => s.State), Is.All.EqualTo(NodeState.Active));
            Assert.That(status.Select(s => s.MetadataVersion), Is.All.EqualTo(0L));
            Assert.That(status.Where(s => !s.IsSelf).Select(s => s.SinceLastHeartbeat), Is.All.Not.Null);
        }
    }

    [Test]
    public async Task Silent_node_is_disabled_then_reactivated(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        var changes = new ConcurrentQueue<(NodeAddress Node, NodeState State)>();
        mesh[0].NodeStateChanged += (_, e) => changes.Enqueue((e.Node, e.State));
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        mesh[2].IsPaused = true;
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[1], mesh[2].Self, NodeState.Disabled, cancellationToken);

        mesh[2].IsPaused = false;
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Active, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[1], mesh[2].Self, NodeState.Active, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Where(c => c.Node == mesh[2].Self).Select(c => c.State),
                Is.EqualTo(new[] { NodeState.Active, NodeState.Disabled, NodeState.Active }));
            Assert.That(mesh[0].GetState(mesh[1].Self), Is.EqualTo(NodeState.Active), "other peers are unaffected");
            Assert.That(mesh[0].ConnectedPeers, Has.Count.EqualTo(2), "disabled is a status only: the connection stays");
        }
    }

    [Test]
    public async Task Disabled_node_is_not_sent_heartbeats(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        mesh[1].IsPaused = true;
        await TestMesh.WaitForStateAsync(mesh[0], mesh[1].Self, NodeState.Disabled, cancellationToken);
        var sentWhenDisabled = HeartbeatsSentTo(mesh[0], mesh[1]);
        await Task.Delay(TestMesh.Options.HeartbeatInterval * 5, cancellationToken);
        var sentWhileDisabled = HeartbeatsSentTo(mesh[0], mesh[1]) - sentWhenDisabled;

        mesh[1].IsPaused = false;
        await TestMesh.WaitForStateAsync(mesh[0], mesh[1].Self, NodeState.Active, cancellationToken);
        var sentWhenReactivated = HeartbeatsSentTo(mesh[0], mesh[1]);
        await Task.Delay(TestMesh.Options.HeartbeatInterval * 3, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sentWhileDisabled, Is.Zero, "no heartbeats to a disabled node");
            Assert.That(HeartbeatsSentTo(mesh[0], mesh[1]), Is.GreaterThan(sentWhenReactivated), "heartbeats resume once active");
        }
    }

    private static long HeartbeatsSentTo(MeshNode from, MeshNode to) =>
        from.GetStatus().Single(s => s.Address == to.Self).HeartbeatsSent;

    [Test]
    public async Task Heartbeats_are_not_delivered_as_messages(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        var received = 0;
        mesh[1].MessageReceived += (_, _) => Interlocked.Increment(ref received);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        await Task.Delay(300, cancellationToken);

        var status = mesh[1].GetStatus()[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(received, Is.Zero);
            Assert.That((status.MessagesReceived, status.BytesReceived), Is.EqualTo((0L, 0L)));
        }
    }

    [Test]
    public void Invalid_heartbeat_settings_are_rejected()
    {
        var inventory = new StaticNodeInventory([]);
        var self = NodeAddress.Parse("127.0.0.1:6100");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => new MeshNode(self, inventory, new MeshOptions { HeartbeatInterval = TimeSpan.Zero }),
                Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => new MeshNode(self, inventory, new MeshOptions { MissedHeartbeatsBeforeDisabled = 0 }),
                Throws.InstanceOf<ArgumentOutOfRangeException>());
        }
    }
}
