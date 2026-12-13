namespace Mycelis.Mesh.Tests;

public class ControllerElectionTests
{
    private static readonly NodeAddress A = NodeAddress.Parse("10.0.0.1:6100");
    private static readonly NodeAddress B = NodeAddress.Parse("10.0.0.2:6100");
    private static readonly NodeAddress C = NodeAddress.Parse("10.0.0.3:6100");

    [Test]
    public void Lowest_rank_wins_when_versions_are_equal()
    {
        Assert.That(ControllerElection.InPosition([new(B, 1, 0), new(A, 0, 0), new(C, 2, 0)]), Is.EqualTo(A));
    }

    [Test]
    public void Highest_metadata_version_wins_over_rank()
    {
        Assert.That(ControllerElection.InPosition([new(A, 0, 3), new(B, 1, 5), new(C, 2, 5)]), Is.EqualTo(B));
    }

    [TestCase(NodeRole.Slave, ExpectedResult = NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.HomeAlone, ExpectedResult = NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.ControllerCandidate, ExpectedResult = NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.Controller, ExpectedResult = NodeRole.Controller)]
    public NodeRole In_position_while_some_peer_is_not_a_slave(NodeRole current) =>
        ControllerElection.NextRole(current, hasActivePeers: true, isInPosition: true, hasQuorum: true, allActivePeersAreSlaves: false);

    [TestCase(NodeRole.Slave, ExpectedResult = NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.HomeAlone, ExpectedResult = NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.ControllerCandidate, ExpectedResult = NodeRole.Controller)]
    [TestCase(NodeRole.Controller, ExpectedResult = NodeRole.Controller)]
    public NodeRole In_position_with_all_peers_slaves(NodeRole current) =>
        ControllerElection.NextRole(current, hasActivePeers: true, isInPosition: true, hasQuorum: true, allActivePeersAreSlaves: true);

    [TestCase(NodeRole.Slave, ExpectedResult = NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.HomeAlone, ExpectedResult = NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.ControllerCandidate, ExpectedResult = NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.Controller, ExpectedResult = NodeRole.ControllerCandidate)]
    public NodeRole In_position_without_a_majority_never_controller(NodeRole current) =>
        ControllerElection.NextRole(current, hasActivePeers: true, isInPosition: true, hasQuorum: false, allActivePeersAreSlaves: true);

    [TestCase(1, ExpectedResult = 1)]
    [TestCase(2, ExpectedResult = 2)]
    [TestCase(3, ExpectedResult = 2)]
    [TestCase(4, ExpectedResult = 3)]
    [TestCase(5, ExpectedResult = 3)]
    public int Quorum_is_a_strict_majority(int nodes) => ControllerElection.Quorum(nodes);

    [TestCase(NodeRole.Slave)]
    [TestCase(NodeRole.HomeAlone)]
    [TestCase(NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.Controller)]
    public void Not_in_position_means_slave(NodeRole current)
    {
        Assert.That(
            ControllerElection.NextRole(current, hasActivePeers: true, isInPosition: false, hasQuorum: true, allActivePeersAreSlaves: true),
            Is.EqualTo(NodeRole.Slave));
    }

    [TestCase(NodeRole.Slave)]
    [TestCase(NodeRole.HomeAlone)]
    [TestCase(NodeRole.ControllerCandidate)]
    [TestCase(NodeRole.Controller)]
    public void A_node_without_active_peers_is_home_alone(NodeRole current)
    {
        // Alone, a node is always "in position" and has vacuously only slave peers: it must still not be controller.
        Assert.That(
            ControllerElection.NextRole(current, hasActivePeers: false, isInPosition: true, hasQuorum: true, allActivePeersAreSlaves: true),
            Is.EqualTo(NodeRole.HomeAlone));
    }
}

/// <summary>Election over real loopback sockets (heartbeat interval 100 ms).</summary>
[CancelAfter(15_000)]
public class MeshControllerTests
{
    [Test]
    public async Task Lowest_rank_node_becomes_the_only_controller(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        var roles = new List<NodeRole>();
        mesh[0].RoleChanged += (_, e) => roles.Add(e.Current);

        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh.Nodes.Select(n => n.Role), Is.EqualTo(new[] { NodeRole.Controller, NodeRole.Slave, NodeRole.Slave }));
            Assert.That(roles, Is.EqualTo(new[] { NodeRole.ControllerCandidate, NodeRole.Controller }));
            Assert.That(mesh[2].GetStatus()[0].Role, Is.EqualTo(NodeRole.Controller), "peers store the role sent in heartbeats");
        }
    }

    [Test]
    public async Task Single_node_stays_home_alone(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        var changes = 0;
        mesh[0].RoleChanged += (_, _) => Interlocked.Increment(ref changes);

        mesh.StartAll();
        await Task.Delay(TestMesh.Options.HeartbeatInterval * 8, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[0].Role, Is.EqualTo(NodeRole.HomeAlone));
            Assert.That(mesh[0].Controller, Is.Null);
            Assert.That(changes, Is.Zero);
        }
    }

    [Test]
    public async Task Controller_left_alone_becomes_home_alone_and_a_peer_restores_the_election(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        mesh[1].Deactivate();
        await TestMesh.WaitUntilAsync(() => mesh[0].Role == NodeRole.HomeAlone, cancellationToken);
        Assert.That(mesh[0].Controller, Is.Null);

        mesh[1].Activate();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
    }

    [Test]
    public async Task Next_node_takes_over_when_the_controller_is_disabled_and_hands_back_on_return(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        mesh[0].Deactivate();
        await TestMesh.WaitForStateAsync(mesh[1], mesh[0].Self, NodeState.Disabled, cancellationToken);
        await TestMesh.WaitForStateAsync(mesh[2], mesh[0].Self, NodeState.Disabled, cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh[1].Role == NodeRole.Controller && mesh[2].Controller == mesh[1].Self, cancellationToken);

        mesh[0].Activate();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        Assert.That(mesh.Nodes.Select(n => n.Role), Is.EqualTo(new[] { NodeRole.Controller, NodeRole.Slave, NodeRole.Slave }));
    }

    [Test]
    public async Task Nodes_started_together_elect_a_single_controller(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(4);
        var promotions = 0;
        foreach (var node in mesh.Nodes)
        {
            node.RoleChanged += (_, e) =>
            {
                if (e.Current == NodeRole.Controller)
                {
                    Interlocked.Increment(ref promotions);
                }
            };
        }

        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        Assert.That(promotions, Is.EqualTo(1));
    }

    [Test]
    public async Task Late_lower_rank_node_takes_over_only_after_the_controller_steps_down(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        var controllers = 0;
        var maxSimultaneousControllers = 0;
        foreach (var node in mesh.Nodes)
        {
            node.RoleChanged += (_, e) =>
            {
                var count = e.Current == NodeRole.Controller
                    ? Interlocked.Increment(ref controllers)
                    : e.Previous == NodeRole.Controller ? Interlocked.Decrement(ref controllers) : controllers;
                InterlockedMax(ref maxSimultaneousControllers, count);
            };
        }

        // Listener of the higher rank first: on Windows a refused loopback connect takes ~0.5 s to fail.
        mesh[2].Start();
        mesh[1].Start();
        await mesh.WaitForControllerAsync(mesh[1], [mesh[1], mesh[2]], cancellationToken);

        mesh[0].Start();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        Assert.That(maxSimultaneousControllers, Is.EqualTo(1));
    }

    [Test]
    public async Task Half_of_the_mesh_elects_no_controller(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(4);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        // Nodes 0 and 1 see each other but not 2 and 3: two of four nodes are not a majority.
        mesh[2].Deactivate();
        mesh[3].Deactivate();
        await TestMesh.WaitUntilAsync(() => mesh[0].Role == NodeRole.ControllerCandidate && mesh[1].Controller is null, cancellationToken);
        await Task.Delay(TestMesh.Options.HeartbeatInterval * 5, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[0].Role, Is.EqualTo(NodeRole.ControllerCandidate), "in position, but without a majority");
            Assert.That(mesh[1].Role, Is.EqualTo(NodeRole.Slave));
            Assert.That(mesh[0].Controller, Is.Null);
            Assert.That(
                (await mesh[1].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken)).Status,
                Is.EqualTo(CollectionChangeStatus.NoController));
        }

        mesh[2].Activate();
        await mesh.WaitForControllerAsync(mesh[0], [mesh[0], mesh[1], mesh[2]], cancellationToken);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
