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

        mesh[2].Deactivate();
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[1], mesh[2].Self, NodeState.Disabled, cancellationToken);

        mesh[2].Activate();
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
    public async Task Disabled_node_is_only_probed(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        mesh[1].Deactivate();
        await TestMesh.WaitForStateAsync(mesh[0], mesh[1].Self, NodeState.Disabled, cancellationToken);
        var sentWhenDisabled = HeartbeatsSentTo(mesh[0], mesh[1]);
        await Task.Delay(TestMesh.Options.HeartbeatInterval * 6, cancellationToken);
        var sentWhileDisabled = HeartbeatsSentTo(mesh[0], mesh[1]) - sentWhenDisabled;

        mesh[1].Activate();
        await TestMesh.WaitForStateAsync(mesh[0], mesh[1].Self, NodeState.Active, cancellationToken);
        var sentWhenReactivated = HeartbeatsSentTo(mesh[0], mesh[1]);
        await Task.Delay(TestMesh.Options.HeartbeatInterval * 3, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sentWhileDisabled, Is.InRange(1, 3), "a probe every 3 intervals only (6 intervals, timer drift allowed)");
            Assert.That(HeartbeatsSentTo(mesh[0], mesh[1]), Is.GreaterThan(sentWhenReactivated), "heartbeats resume once active");
        }
    }

    [Test]
    public async Task Two_nodes_that_disabled_each_other_find_each_other_again(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        // Node 2's heartbeats are lost (one way): its peers disable it and stop sending to it every cycle, so it
        // disables them in turn (without probes it never heard from them again).
        mesh[2].HeartbeatsPaused = true;
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[1], mesh[2].Self, NodeState.Disabled, cancellationToken);
        await Task.Delay(TestMesh.Options.HeartbeatInterval * 10, cancellationToken);

        // The link heals: the probes bring everybody back.
        mesh[2].HeartbeatsPaused = false;
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.Count(n => n.Role == NodeRole.Controller) == 1 && mesh.Nodes.Count(n => n.Role == NodeRole.Slave) == 2, cancellationToken);
    }

    [Test]
    public async Task Frames_keep_a_node_active_when_its_heartbeats_are_late(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        // Node 2 stays active but sends no heartbeats; it keeps sending data to node 0 only.
        mesh[2].HeartbeatsPaused = true;
        var timeout = TestMesh.Options.HeartbeatInterval * TestMesh.Options.MissedHeartbeatsBeforeDisabled;
        var until = DateTime.UtcNow + timeout * 4;
        while (DateTime.UtcNow < until)
        {
            Assert.That(await mesh[2].SendAsync(mesh[0].Self, "ping"u8.ToArray(), cancellationToken), Is.True);
            await Task.Delay(TestMesh.Options.HeartbeatInterval / 2, cancellationToken);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[0].GetState(mesh[2].Self), Is.EqualTo(NodeState.Active), "data frames prove node 2 alive");
            Assert.That(mesh[1].GetState(mesh[2].Self), Is.EqualTo(NodeState.Disabled), "node 1 heard nothing from node 2");
        }
    }

    [Test]
    public async Task Frames_of_an_inactive_node_do_not_keep_it_active(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        mesh[2].Deactivate();
        var disabled = TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        while (!disabled.IsCompleted)
        {
            // Node 2 still answers content reads, and sends data, while inactive.
            await mesh[0].ReadAllContentAsync(TimeSpan.FromSeconds(1), cancellationToken);
            await mesh[2].SendAsync(mesh[0].Self, "ping"u8.ToArray(), cancellationToken);
            await Task.Delay(TestMesh.Options.HeartbeatInterval / 2, cancellationToken);
        }

        await disabled;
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
