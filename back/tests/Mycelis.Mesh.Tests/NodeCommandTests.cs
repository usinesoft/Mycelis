namespace Mycelis.Mesh.Tests;

public class NodeCommandMessagesTests
{
    [Test]
    public void Request_round_trips()
    {
        var body = NodeCommandMessages.SerializeRequest(NodeCommand.Stop, 2);

        Assert.That(NodeCommandMessages.TryParseRequest(body, out var command, out var rank), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(command, Is.EqualTo(NodeCommand.Stop));
            Assert.That(rank, Is.EqualTo(2));
        }
    }

    [TestCase(NodeCommandStatus.Done, "127.0.0.1:6101")]
    [TestCase(NodeCommandStatus.Unreachable, "[::1]:6102")]
    [TestCase(NodeCommandStatus.UnknownNode, null)]
    public void Result_round_trips(NodeCommandStatus status, string? node)
    {
        var result = new NodeCommandResult(status, node is null ? null : NodeAddress.Parse(node));

        Assert.That(NodeCommandMessages.TryParseResult(NodeCommandMessages.SerializeResult(result), out var parsed), Is.True);
        Assert.That(parsed, Is.EqualTo(result));
    }

    [Test]
    public void Forward_and_ack_round_trip()
    {
        Assert.That(NodeCommandMessages.TryParseForward(NodeCommandMessages.SerializeForward(42, NodeCommand.Start), out var id, out var command), Is.True);
        Assert.That(NodeCommandMessages.TryParseAck(NodeCommandMessages.SerializeAck(43, NodeCommandStatus.Unchanged), out var ackId, out var status), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((id, command), Is.EqualTo((42u, NodeCommand.Start)));
            Assert.That((ackId, status), Is.EqualTo((43u, NodeCommandStatus.Unchanged)));
        }
    }

    [Test]
    public void Malformed_frames_are_rejected()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(NodeCommandMessages.TryParseRequest([9, 0, 0, 0, 0], out _, out _), Is.False, "unknown command");
            Assert.That(NodeCommandMessages.TryParseRequest([0, 0, 0], out _, out _), Is.False, "truncated");
            Assert.That(NodeCommandMessages.TryParseResult([], out _), Is.False, "empty");
            Assert.That(NodeCommandMessages.TryParseResult([0, 4, 127], out _), Is.False, "truncated address");
            Assert.That(NodeCommandMessages.TryParseAck([1, 0, 0, 0, 9], out _, out _), Is.False, "unknown status");
        }
    }
}

[CancelAfter(20_000)]
public class NodeCommandTests
{
    private static readonly MeshClientOptions ClientOptions = new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(2),
        RequestTimeout = TimeSpan.FromSeconds(3),
    };

    [Test]
    public async Task Stop_and_start_the_connected_node(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        await using var client = new MeshClient([mesh[1].Self], ClientOptions);

        var stopped = await client.SendCommandAsync(NodeCommand.Stop, 1, cancellationToken);
        var stoppedAgain = await client.SendCommandAsync(NodeCommand.Stop, 1, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[0], mesh[1].Self, NodeState.Disabled, cancellationToken);
        var topology = await client.GetTopologyAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.EqualTo(new NodeCommandResult(NodeCommandStatus.Done, mesh[1].Self)));
            Assert.That(stoppedAgain.Status, Is.EqualTo(NodeCommandStatus.Unchanged));
            Assert.That(mesh[1].IsActive, Is.False);
            Assert.That(topology.Nodes[1].State, Is.EqualTo(NodeState.Disabled), "the node reports itself inactive");
        }

        var started = await client.SendCommandAsync(NodeCommand.Start, 1, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[0], mesh[1].Self, NodeState.Active, cancellationToken);

        Assert.That(started.Status, Is.EqualTo(NodeCommandStatus.Done));
    }

    [Test]
    public async Task Command_for_another_node_is_routed_to_it(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], ClientOptions);

        var stopped = await client.SendCommandAsync(NodeCommand.Stop, 2, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[1], mesh[2].Self, NodeState.Disabled, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.EqualTo(new NodeCommandResult(NodeCommandStatus.Done, mesh[2].Self)));
            Assert.That(mesh[2].IsActive, Is.False);
            Assert.That(mesh[0].IsActive, Is.True, "the routing node is unaffected");
        }

        // The stopped node is disabled but still connected, so a start reaches it.
        var started = await client.SendCommandAsync(NodeCommand.Start, 2, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Active, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[1], mesh[2].Self, NodeState.Active, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(started.Status, Is.EqualTo(NodeCommandStatus.Done));
            Assert.That(mesh[2].IsActive, Is.True);
        }
    }

    [Test]
    public async Task Stopping_the_controller_elects_another_and_starting_it_hands_back(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[2].Self], ClientOptions);

        await client.SendCommandAsync(NodeCommand.Stop, 0, cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh[1].Role == NodeRole.Controller && mesh[2].Controller == mesh[1].Self, cancellationToken);
        // Its peers send it nothing any more, so its own view of them must not freeze as active slaves.
        await TestMesh.WaitForStateAsync(mesh[0], mesh[1].Self, NodeState.Disabled, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        var seenByPeer = mesh[1].GetStatus()[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[0].Role, Is.EqualTo(NodeRole.HomeAlone), "an inactive node gives up its role");
            Assert.That(mesh[0].Controller, Is.Null);
            Assert.That(seenByPeer.State, Is.EqualTo(NodeState.Disabled));
            Assert.That(seenByPeer.Role, Is.Null, "the stale controller role of a disabled node is not reported");
        }

        await client.SendCommandAsync(NodeCommand.Start, 0, cancellationToken);
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Topology_read_from_an_inactive_node_switches_to_an_active_one(bool clientKnowsOtherNodes, CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        // Without other endpoints the client falls back on the nodes listed in the topology.
        NodeAddress[] endpoints = clientKnowsOtherNodes ? [mesh[0].Self, mesh[2].Self] : [mesh[0].Self];
        await using var client = new MeshClient(endpoints, ClientOptions);

        await client.SendCommandAsync(NodeCommand.Stop, 0, cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh[1].Role == NodeRole.Controller && mesh[2].Controller == mesh[1].Self, cancellationToken);
        var topology = await client.GetTopologyAsync(cancellationToken);

        var expected = clientKnowsOtherNodes ? mesh[2].Self : mesh[1].Self;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.ConnectedNode, Is.EqualTo(expected));
            Assert.That(topology.Source, Is.EqualTo(expected));
            Assert.That(topology.SourceIsActive, Is.True);
            Assert.That(topology.Controller, Is.EqualTo(mesh[1].Self));
            Assert.That(topology.Nodes[0].State, Is.EqualTo(NodeState.Disabled));
        }
    }

    [Test]
    public async Task Topology_of_an_inactive_node_is_returned_when_no_node_is_active(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        mesh[0].Deactivate();
        mesh[1].Deactivate();
        await using var client = new MeshClient([mesh[0].Self], ClientOptions);

        var topology = await client.GetTopologyAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.ConnectedNode, Is.EqualTo(mesh[0].Self), "the client stays where it was");
            Assert.That(topology.Source, Is.EqualTo(mesh[0].Self));
            Assert.That(topology.SourceIsActive, Is.False);
        }
    }

    [TestCase(3)]
    [TestCase(-1)]
    public async Task Unknown_rank_is_reported(int rank, CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await using var client = new MeshClient([mesh[0].Self], ClientOptions);

        var result = await client.SendCommandAsync(NodeCommand.Stop, rank, cancellationToken);

        Assert.That(result, Is.EqualTo(new NodeCommandResult(NodeCommandStatus.UnknownNode, null)));
    }

    [Test]
    public async Task Node_not_connected_is_unreachable(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);
        await mesh[2].StopAsync();
        await TestMesh.WaitUntilAsync(() => !mesh[0].ConnectedPeers.Contains(mesh[2].Self), cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], ClientOptions);

        var result = await client.SendCommandAsync(NodeCommand.Stop, 2, cancellationToken);

        Assert.That(result, Is.EqualTo(new NodeCommandResult(NodeCommandStatus.Unreachable, mesh[2].Self)));
    }
}
