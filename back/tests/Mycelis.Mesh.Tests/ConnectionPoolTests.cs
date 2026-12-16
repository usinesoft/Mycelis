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

    [Test]
    public async Task At_most_pool_size_connections_are_open_and_a_returned_one_is_reused(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        using var pool = new NodeConnectionPool(mesh[0].Self, Options(2));

        var first = await pool.GetAsync(cancellationToken);
        var second = await pool.GetAsync(cancellationToken);
        var third = pool.GetAsync(cancellationToken);
        await Task.Delay(100, cancellationToken);
        Assert.That(third.IsCompleted, Is.False, "the third caller waits");

        pool.Return(first);
        var reused = await third;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reused, Is.SameAs(first));
            Assert.That(pool.InUseCount, Is.EqualTo(2));
            Assert.That(mesh[0].ClientCount, Is.EqualTo(2));
        }

        pool.Return(second);
        pool.Return(reused);
        Assert.That((pool.InUseCount, pool.IdleCount), Is.EqualTo((0, 2)));
    }

    [Test]
    public async Task A_failure_marks_the_node_down_and_releases_waiting_callers_at_once(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        using var pool = new NodeConnectionPool(mesh[0].Self, Options(1));
        var held = await pool.GetAsync(cancellationToken);
        var waiting = pool.GetAsync(cancellationToken);

        pool.Fail(held, "test failure");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await waiting, Throws.InstanceOf<NodeUnavailableException>());
            Assert.That(pool.IsDown, Is.True);
            Assert.That(pool.LastError, Is.EqualTo("test failure"));
            Assert.That(() => pool.GetAsync(cancellationToken), Throws.InstanceOf<NodeUnavailableException>(), "a down node fails fast");
        }

        Assert.That(await pool.TryRecoverAsync(force: true, cancellationToken), Is.True);
        var again = await pool.GetAsync(cancellationToken);
        pool.Return(again);
        Assert.That(pool.IsDown, Is.False);
    }

    [Test]
    public async Task A_connection_from_before_the_node_went_down_is_not_reused(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        using var pool = new NodeConnectionPool(mesh[0].Self, Options(2));
        var old = await pool.GetAsync(cancellationToken);
        var failing = await pool.GetAsync(cancellationToken);

        pool.Fail(failing, "broken");
        await pool.TryRecoverAsync(force: true, cancellationToken);
        pool.Return(old);

        Assert.That(pool.IdleCount, Is.EqualTo(1), "only the connection opened by the recovery");
        var next = await pool.GetAsync(cancellationToken);
        Assert.That(next, Is.Not.SameAs(old));
        pool.Return(next);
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
