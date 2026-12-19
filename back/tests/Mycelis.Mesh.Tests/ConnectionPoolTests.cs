using System.Text;

namespace Mycelis.Mesh.Tests;

[CancelAfter(20_000)]
public class NodeConnectionPoolTests
{
    private static MeshClientOptions Options(int poolSize) => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(2),
        RequestTimeout = TimeSpan.FromSeconds(2),
        PoolSize = poolSize,
    };

    private static async Task<MeshTopologySnapshot> TopologyAsync(NodeConnectionPool pool, CancellationToken cancellationToken)
    {
        var response = await pool.ExchangeAsync(MessageKind.TopologyRequest, ReadOnlyMemory<byte>.Empty, MessageKind.TopologyResponse, TimeSpan.FromSeconds(2), cancellationToken);
        return MeshTopologySnapshot.TryParse(response, out var topology) ? topology : throw new InvalidDataException("not a topology");
    }

    [Test]
    public async Task A_lone_caller_uses_one_connection(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        using var pool = new NodeConnectionPool(mesh[0].Self, Options(4));

        for (var i = 0; i < 10; i++)
        {
            Assert.That((await TopologyAsync(pool, cancellationToken)).Source, Is.EqualTo(mesh[0].Self));
        }

        Assert.That((pool.ConnectionCount, mesh[0].ClientCount), Is.EqualTo((1, 1)));
    }

    [Test]
    public async Task Concurrent_requests_share_at_most_pool_size_connections(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        using var pool = new NodeConnectionPool(mesh[0].Self, Options(2));

        var topologies = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => TopologyAsync(pool, cancellationToken)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(topologies.Select(t => t.Source), Is.All.EqualTo(mesh[0].Self));
            Assert.That(pool.ConnectionCount, Is.InRange(1, 2));
            Assert.That(mesh[0].ClientCount, Is.InRange(1, 2));
            Assert.That(pool.PendingCount, Is.Zero);
        }
    }

    [Test]
    public async Task A_failure_marks_the_node_down_until_it_is_reached_again(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        using var pool = new NodeConnectionPool(mesh[0].Self, Options(1));
        var connection = await pool.GetAsync(cancellationToken);

        pool.Fail(connection, "test failure");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.IsDown, Is.True);
            Assert.That(pool.LastError, Is.EqualTo("test failure"));
            Assert.That(() => TopologyAsync(pool, cancellationToken), Throws.InstanceOf<NodeUnavailableException>(), "a down node fails fast");
        }

        Assert.That(await pool.TryRecoverAsync(force: true, cancellationToken), Is.True);
        var again = await pool.GetAsync(cancellationToken);
        await TopologyAsync(pool, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.IsDown, Is.False);
            Assert.That(again, Is.Not.SameAs(connection), "a connection from before the node went down is not reused");
        }
    }

    [Test]
    public async Task A_closed_connection_is_replaced_without_marking_the_node_down(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        using var pool = new NodeConnectionPool(mesh[0].Self, Options(1));
        var connection = await pool.GetAsync(cancellationToken);

        connection.Dispose();
        await TopologyAsync(pool, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.IsDown, Is.False);
            Assert.That(await pool.GetAsync(cancellationToken), Is.Not.SameAs(connection));
        }
    }
}

[CancelAfter(30_000)]
public class PooledMeshClientTests
{
    private static MeshClientOptions Options(int poolSize = 4) => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(2),
        RequestTimeout = TimeSpan.FromSeconds(3),
        PoolSize = poolSize,
        HealthCheckInterval = TimeSpan.FromMilliseconds(200),
    };

    private static DataItem Item(string key, string value) => new(key, [], Encoding.UTF8.GetBytes(value));

    /// <summary>"first" goes to rank 0 and "orders" to rank 1, so rank 2 masters nothing.</summary>
    private static async Task<TestMesh> StartWithOrdersOnRank1Async(CancellationToken cancellationToken)
    {
        var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("first"), cancellationToken);
        await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 0), cancellationToken);
        Assert.That(mesh[0].Metadata.MasterOf("orders"), Is.EqualTo(mesh[1].Self));
        return mesh;
    }

    [Test]
    public async Task Concurrent_requests_share_a_bounded_pool_per_node(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithOrdersOnRank1Async(cancellationToken);
        await using var client = new MeshClient([mesh[2].Self], Options(poolSize: 3));

        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => client.PutAsync("orders", Item($"k{i}", "v"), cancellationToken)));
        var last = results.Max(r => r.Version);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == last), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Select(r => r.Status), Is.All.EqualTo(DataChangeStatus.Done));
            Assert.That(last, Is.InRange(1, 60), "puts that wait together are committed together");
            Assert.That(mesh.Nodes.Select(n => n.GetItems("orders")!.Count), Is.All.EqualTo(60));
            Assert.That(mesh.Nodes.Select(n => n.ClientCount), Is.All.LessThanOrEqualTo(3));
        }
    }

    [Test]
    public async Task Data_requests_go_straight_to_the_master_once_it_is_known(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithOrdersOnRank1Async(cancellationToken);
        var (master, router) = (mesh[1], mesh[2]);
        await using var client = new MeshClient([router.Self], Options());

        var first = await client.PutAsync("orders", Item("a", "1"), cancellationToken);
        var forwards = router.FramesSent(MessageKind.DataPutForward);
        var queries = router.FramesSent(MessageKind.DataQueryForward);
        var second = await client.PutAsync("orders", Item("b", "2"), cancellationToken);
        var read = await client.GetOneAsync("orders", "a", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((first.Status, first.Master), Is.EqualTo((DataChangeStatus.Done, master.Self)), "routed by the connected node");
            Assert.That((second.Status, second.Version), Is.EqualTo((DataChangeStatus.Done, 2L)));
            Assert.That(read.Item, Is.EqualTo(Item("a", "1")));
            Assert.That(router.FramesSent(MessageKind.DataPutForward), Is.EqualTo(forwards), "no routing hop for the second put");
            Assert.That(router.FramesSent(MessageKind.DataQueryForward), Is.EqualTo(queries), "nor for the read");
            Assert.That(master.ClientCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(client.ConnectedNode, Is.EqualTo(router.Self), "data requests do not move the connected node");
        }
    }

    [Test]
    public async Task A_learned_master_that_lost_the_collection_is_bypassed(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithOrdersOnRank1Async(cancellationToken);
        var (controller, master) = (mesh[0], mesh[1]);
        await using var client = new MeshClient([mesh[2].Self], Options());
        await client.PutAsync("orders", Item("a", "1"), cancellationToken);

        master.Deactivate();
        await TestMesh.WaitUntilAsync(() => controller.Metadata.MasterOf("orders") is { } m && m != master.Self, cancellationToken);
        var next = await client.PutAsync("orders", Item("b", "2"), cancellationToken);

        Assert.That((next.Status, next.Version, next.Master), Is.EqualTo((DataChangeStatus.Done, 2L, controller.Metadata.MasterOf("orders"))));
    }

    [Test]
    public async Task A_node_that_comes_back_is_used_again(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        await using var client = new MeshClient([mesh[0].Self], Options());
        Assert.That(() => client.GetTopologyAsync(cancellationToken), Throws.InstanceOf<MeshClientException>(), "not started yet");

        mesh.StartAll();
        await TestMesh.WaitUntilAsync(() => client.PoolOf(mesh[0].Self) is { IsDown: false }, cancellationToken);
        var topology = await client.GetTopologyAsync(cancellationToken);

        Assert.That(topology.Source, Is.EqualTo(mesh[0].Self));
    }

    [Test]
    public async Task The_watchdog_learns_the_mesh_and_which_nodes_are_inactive(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], Options());
        await client.GetTopologyAsync(cancellationToken);

        mesh[0].Deactivate();
        await TestMesh.WaitUntilAsync(() => client.PoolOf(mesh[0].Self)?.IsActive == false, cancellationToken);
        var metadata = await client.GetMetadataAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.KnownNodes, Is.EquivalentTo(mesh.Nodes.Select(n => n.Self)));
            Assert.That(metadata.Version, Is.Zero);
            Assert.That(client.ConnectedNode, Is.Not.EqualTo(mesh[0].Self), "requests go to an active node first");
        }
    }
}
