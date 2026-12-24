using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Mycelis.Mesh.Tests;

public class ProductMessageTests
{
    [Test]
    public void Product_messages_round_trip()
    {
        var master = new NodeAddress(IPAddress.Loopback, 6100);
        var request = new ProductRequest("orders", "resolve", [1, 2, 3]);
        var result = new ProductResult(ProductStatus.Failed, 9, master, Encoding.UTF8.GetBytes("boom"));
        var ack = DataMessages.SerializeProductAck(5, ProductStatus.Done, 4, [7]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DataMessages.TryParseProductRequest(DataMessages.SerializeProductRequest(request), out var parsed) ? (parsed.Collection, parsed.Operation, parsed.Body) : default,
                Is.EqualTo(("orders", "resolve", new byte[] { 1, 2, 3 })));
            Assert.That(DataMessages.TryParseProductForward(DataMessages.SerializeProductForward(8, request), out var id, out var forwarded) ? (id, forwarded.Operation) : default,
                Is.EqualTo((8u, "resolve")));
            Assert.That(DataMessages.TryParseProductResult(DataMessages.SerializeProductResult(result), out var parsedResult)
                ? (parsedResult.Status, parsedResult.Version, parsedResult.Master, parsedResult.Error) : default,
                Is.EqualTo((ProductStatus.Failed, 9L, master, "boom")));
            Assert.That(DataMessages.TryParseProductAckBody(ack.AsSpan(sizeof(uint)), out var status, out var version, out var body) ? (status, version, body) : default,
                Is.EqualTo((ProductStatus.Done, 4L, new byte[] { 7 })));
            Assert.That(DataMessages.TryParseProductRequest(DataMessages.SerializeProductRequest(request with { ReadFrom = ReadFrom.Replica, MinVersion = 12 }), out var replica)
                ? (replica.ReadFrom, replica.MinVersion, replica.Body) : default,
                Is.EqualTo((ReadFrom.Replica, 12L, new byte[] { 1, 2, 3 })));
            Assert.That(DataMessages.TryParseProductRequest(DataMessages.SerializeProductRequest(request with { Operation = "" }), out _), Is.False, "an operation is needed");
            Assert.That(DataMessages.TryParseProductRequest(DataMessages.SerializeProductRequest(request with { MinVersion = -1 }), out _), Is.False, "a negative version");
            Assert.That(DataMessages.TryParseProductResult([99, 0, 0, 0, 0, 0, 0, 0, 0, 0], out _), Is.False, "unknown status");
        }
    }
}

/// <summary>A product over real loopback sockets: its validation and its requests run on the collection's master.</summary>
[CancelAfter(20_000)]
public class MeshProductTests
{
    private static DataItem Item(string key, string value) => new(key, [], Encoding.UTF8.GetBytes(value));

    /// <summary>Refuses values "bad"; answers count, lookup (in another collection), throw and big.</summary>
    private sealed class TestProduct : MeshProduct
    {
        public ConcurrentBag<NodeAddress> ValidatedOn { get; } = [];

        public override bool CanServeFromReplica(string operation) => operation == "count";

        public override string? ValidateChange(MeshNode node, string collection, DataChange change)
        {
            ValidatedOn.Add(node.Self);
            var bad = change.Operations.FirstOrDefault(o => o.Item is { } item && Encoding.UTF8.GetString(item.Value) == "bad");
            return bad is null ? null : $"'{bad.Key}' is bad";
        }

        public override Task<ProductReply> HandleRequestAsync(MeshNode node, ProductRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(request.Operation switch
            {
                "count" => ProductReply.Done(Encoding.UTF8.GetBytes($"{node.Self} {node.GetItems(request.Collection)!.Count}")),
                "lookup" => Encoding.UTF8.GetString(request.Body).Split('/') is [var other, var key] && node.GetItem(other, key) is { } item
                    ? ProductReply.Done(item.Value)
                    : ProductReply.Failed("not found"),
                "throw" => throw new InvalidOperationException("boom"),
                "big" => ProductReply.Done(new byte[TestMesh.Options.MaxMessageSize]),
                _ => ProductReply.UnknownOperation,
            });
    }

    private static async Task<TestMesh> StartAsync(MeshProduct? product, CancellationToken cancellationToken, params string[] collections)
    {
        var mesh = TestMesh.Create(3, product: product);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        foreach (var collection in collections)
        {
            Assert.That((await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add(collection), cancellationToken)).Status, Is.EqualTo(CollectionChangeStatus.Done));
        }

        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => collections.All(c => n.GetDataVersion(c) == 0)), cancellationToken);
        return mesh;
    }

    [Test]
    public async Task The_master_validates_changes_and_a_rejected_one_changes_nothing(CancellationToken cancellationToken)
    {
        var product = new TestProduct();
        await using var mesh = await StartAsync(product, cancellationToken, "orders");
        var master = mesh[0].Metadata.MasterOf("orders")!;
        var other = mesh.Nodes.First(n => n.Self != master);

        var rejected = await other.PutManyAsync("orders", [Item("a", "1"), Item("b", "bad")], cancellationToken);
        var rejectedFeed = await other.FeedAsync("orders", [Item("c", "bad")], cancellationToken);
        var accepted = await other.PutAsync("orders", Item("a", "1"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 1), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((rejected.Status, rejected.Version, rejected.Master, rejected.Message), Is.EqualTo((DataChangeStatus.Rejected, 0L, master, "'b' is bad")));
            Assert.That((rejectedFeed.Status, rejectedFeed.Message), Is.EqualTo((DataChangeStatus.Rejected, "'c' is bad")));
            Assert.That((accepted.Status, accepted.Version), Is.EqualTo((DataChangeStatus.Done, 1L)));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "b")), Is.All.Null);
            Assert.That(product.ValidatedOn, Has.Count.EqualTo(3).And.All.EqualTo(master), "on the master only, once per change");
        }
    }

    [Test]
    public async Task Requests_run_on_the_master_from_any_node(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(new TestProduct(), cancellationToken, "orders", "users");
        var master = mesh[0].Metadata.MasterOf("orders")!;
        await mesh[1].PutManyAsync("orders", [Item("a", "1"), Item("b", "2")], cancellationToken);
        await mesh[1].PutAsync("users", Item("ann", "admin"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("users") == 1), cancellationToken);

        var counts = await Task.WhenAll(mesh.Nodes.Select(n => n.RequestAsync(new ProductRequest("orders", "count", []), cancellationToken)));
        var lookup = await mesh[2].RequestAsync(new ProductRequest("orders", "lookup", Encoding.UTF8.GetBytes("users/ann")), cancellationToken);
        var failed = await mesh[2].RequestAsync(new ProductRequest("orders", "throw", []), cancellationToken);
        var unknown = await mesh[2].RequestAsync(new ProductRequest("orders", "nope", []), cancellationToken);
        var big = await mesh[2].RequestAsync(new ProductRequest("orders", "big", []), cancellationToken);
        var noCollection = await mesh[2].RequestAsync(new ProductRequest("nope", "count", []), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counts.Select(c => (c.Status, c.Version, c.Master, Encoding.UTF8.GetString(c.Body))),
                Is.All.EqualTo((ProductStatus.Done, 1L, master, $"{master} 2")), "answered by the master, at its version");
            Assert.That((lookup.Status, Encoding.UTF8.GetString(lookup.Body)), Is.EqualTo((ProductStatus.Done, "admin")), "reads another collection locally");
            Assert.That((failed.Status, failed.Error), Is.EqualTo((ProductStatus.Failed, "boom")));
            Assert.That(unknown.Status, Is.EqualTo(ProductStatus.UnknownOperation));
            Assert.That((big.Status, big.Body), Is.EqualTo((ProductStatus.TooLarge, Array.Empty<byte>())));
            Assert.That(noCollection.Status, Is.EqualTo(ProductStatus.UnknownCollection));
        }
    }

    [Test]
    public async Task A_mesh_without_product_accepts_every_change_and_knows_no_operation(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(null, cancellationToken, "orders");

        var put = await mesh[1].PutAsync("orders", Item("a", "bad"), cancellationToken);
        var request = await mesh[1].RequestAsync(new ProductRequest("orders", "count", []), cancellationToken);

        Assert.That((put.Status, request.Status), Is.EqualTo((DataChangeStatus.Done, ProductStatus.UnknownOperation)));
    }

    [Test]
    public async Task The_client_sends_requests_to_the_master_it_learned(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(new TestProduct(), cancellationToken, "orders");
        var master = mesh[0].Metadata.MasterOf("orders")!;
        var other = mesh.Nodes.Last(n => n.Self != master);
        await using var client = new MeshClient([other.Self], new MeshClientOptions { ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3) });

        var first = await client.RequestAsync("orders", "count", [], cancellationToken);
        var forwardsBefore = other.FramesSent(MessageKind.ProductForward);
        var second = await client.RequestAsync("orders", "count", [], cancellationToken);
        var rejected = await client.PutAsync("orders", Item("k", "bad"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((first.Status, first.Master, second.Status), Is.EqualTo((ProductStatus.Done, master, ProductStatus.Done)));
            Assert.That(other.FramesSent(MessageKind.ProductForward), Is.EqualTo(forwardsBefore), "the second one went straight to the master");
            Assert.That((rejected.Status, rejected.Message), Is.EqualTo((DataChangeStatus.Rejected, "'k' is bad")));
            Assert.That(() => client.RequestAsync("orders", "", []), Throws.ArgumentException);
        }
    }

    [Test]
    public async Task Reads_from_replicas_spread_over_the_nodes_unless_behind_not_allowed_or_inactive(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(new TestProduct(), cancellationToken, "orders");
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var replicas = mesh.Nodes.Where(n => n != master).ToArray();
        await master.PutManyAsync("orders", [Item("a", "1"), Item("b", "2")], cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 1), cancellationToken);
        await using var client = new MeshClient([.. mesh.Nodes.Select(n => n.Self)], new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });
        var count = new ProductRequest("orders", "count", []) { ReadFrom = ReadFrom.Replica };

        async Task<string[]> ServedByAsync(MeshClient via, ProductRequest request, int times)
        {
            var answers = new string[times];
            for (var i = 0; i < times; i++)
            {
                var result = await via.RequestAsync(request, cancellationToken);
                Assert.That((result.Status, result.Master), Is.EqualTo((ProductStatus.Done, master.Self)));
                answers[i] = Encoding.UTF8.GetString(result.Body);
            }

            return answers;
        }

        var spread = await ServedByAsync(client, count, 30);
        var replicaReads = replicas.Sum(r => r.ReplicaReads);
        var behind = await ServedByAsync(client, count with { MinVersion = 2 }, 6);
        var fromMaster = await ServedByAsync(client, new ProductRequest("orders", "count", []), 6);
        await client.RequestAsync(new ProductRequest("orders", "lookup", Encoding.UTF8.GetBytes("orders/a")) { ReadFrom = ReadFrom.Replica }, cancellationToken);
        var afterOthers = replicas.Sum(r => r.ReplicaReads);

        replicas[0].Deactivate();
        await using var toInactive = new MeshClient([replicas[0].Self], new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });
        var inactive = await ServedByAsync(toInactive, count, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spread.Distinct().Order(), Is.EqualTo(mesh.Nodes.Select(n => $"{n.Self} 2").Order()), "every node answered from its copy");
            Assert.That(replicaReads, Is.EqualTo(spread.Count(a => !a.StartsWith(master.Self.ToString(), StringComparison.Ordinal))));
            Assert.That(behind, Is.All.EqualTo($"{master.Self} 2"), "version 2 is not there yet: the master answers");
            Assert.That(fromMaster, Is.All.EqualTo($"{master.Self} 2"));
            Assert.That(afterOthers, Is.EqualTo(replicaReads), "lookup is not allowed on replicas, and the rest asked for the master");
            Assert.That(inactive, Is.All.EqualTo($"{master.Self} 2"), "an inactive node gets no changes: it routes to the master");
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Concurrent_reads_from_replicas_stay_spread_over_the_nodes(CancellationToken cancellationToken)
    {
        // A caller resumed with other answers sends its next read to the same node (one write for all of them), as long
        // as that node is not busier than the others: callers must not gather on one node. A tenth each, not a third: on a
        // small CI runner the scheduling is lumpy (one node got ~17 %).
        await using var mesh = await StartAsync(new TestProduct(), cancellationToken, "orders");
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        await master.PutManyAsync("orders", [Item("a", "1")], cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 1), cancellationToken);
        await using var client = new MeshClient([.. mesh.Nodes.Select(n => n.Self)], new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });
        var count = new ProductRequest("orders", "count", []) { ReadFrom = ReadFrom.Replica };
        var served = new ConcurrentDictionary<string, int>();

        // On the thread pool, without the test's synchronization context: callers resume on the read loops, as in an application.
        await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 200; i++)
            {
                var result = await client.RequestAsync(count, cancellationToken);
                Assert.That(result.Status, Is.EqualTo(ProductStatus.Done));
                served.AddOrUpdate(Encoding.UTF8.GetString(result.Body).Split(' ')[0], 1, (_, n) => n + 1);
            }
        }, cancellationToken)));

        Assert.That(mesh.Nodes.Select(n => served.GetValueOrDefault(n.Self.ToString())), Is.All.GreaterThan(24 * 200 / 10),
            $"every node served a fair share: {string.Join(", ", served.Select(p => $"{p.Key} {p.Value}"))}");
    }
}
