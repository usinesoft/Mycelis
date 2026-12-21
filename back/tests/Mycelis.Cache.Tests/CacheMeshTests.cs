using System.Net;
using System.Net.Sockets;
using System.Text;
using Mycelis.Mesh;

namespace Mycelis.Cache.Tests;

public class CacheMeshTests
{
    private static readonly MeshOptions Options = new()
    {
        ConnectRetryInterval = TimeSpan.FromMilliseconds(50),
        ConnectTimeout = TimeSpan.FromSeconds(2),
        HeartbeatInterval = TimeSpan.FromMilliseconds(100),
        MissedHeartbeatsBeforeDisabled = 3,
        ForwardTimeout = TimeSpan.FromSeconds(1),
    };

    [Test, CancelAfter(30_000)]
    public async Task Puts_gets_and_queries_go_through_the_mesh_and_replicate(CancellationToken cancellationToken)
    {
        var inventory = new StaticNodeInventory([.. FreePorts(3).Select(p => new NodeAddress(IPAddress.Loopback, p))]);
        var product = new CacheProduct(2);
        MeshNode[] nodes = [.. inventory.Nodes.Select(a => new MeshNode(a, inventory, Options, storeFactory: product.CreateStore, product: product))];
        try
        {
            foreach (var node in nodes)
            {
                node.Start();
            }

            while (!(nodes[0].Role == NodeRole.Controller && nodes.Skip(1).All(n => n.Role == NodeRole.Slave)))
            {
                await Task.Delay(20, cancellationToken);
            }

            await using var mesh = new MeshClient(inventory.Nodes, new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });
            var cache = new CacheClient(mesh);
            Assert.That(await cache.EnsureCollectionAsync("orders", cancellationToken: cancellationToken), Is.True);
            await cache.PutManyAsync("orders", [.. Enumerable.Range(1, 100).Select(i => new CacheItem([i, i % 10], Encoding.UTF8.GetBytes($"order {i}")))], cancellationToken);
            await cache.PutAsync("orders", [5, 42], Encoding.UTF8.GetBytes("moved"), cancellationToken);
            await cache.DeleteAsync("orders", 15, cancellationToken);

            var values = await cache.GetManyAsync("orders", [5, 15, 99, 1000], cancellationToken);
            var byCustomer = await cache.QueryAsync("orders", 1, 5, 5, cancellationToken: cancellationToken);
            var limited = await cache.QueryAsync("orders", 0, 1, 100, limit: 3, cancellationToken: cancellationToken);
            var ranged = await cache.QueryAsync("orders", "1=[3..5) 0>50", cancellationToken: cancellationToken);
            var open = await cache.QueryAsync("orders", "0=(95..)", cancellationToken: cancellationToken);
            var master = nodes.Single(n => n.Metadata.MasterOf("orders") == n.Self);
            while (nodes.Any(n => n.GetDataVersion("orders") != master.GetDataVersion("orders")))
            {
                await Task.Delay(20, cancellationToken);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(values.Select(v => v is null ? null : Encoding.UTF8.GetString(v)), Is.EqualTo(new[] { "moved", null, "order 99", null }));
                Assert.That(byCustomer.Select(i => i.Key), Is.EqualTo(new[] { 25L, 35, 45, 55, 65, 75, 85, 95 }), "5 moved to 42, 15 deleted");
                Assert.That(Encoding.UTF8.GetString((await cache.QueryAsync("orders", 1, 42, 42, cancellationToken: cancellationToken)).Single().Value), Is.EqualTo("moved"));
                Assert.That(limited.Select(i => i.Key), Is.EqualTo(new[] { 1L, 2, 3 }));
                Assert.That(ranged.Select(i => i.Key), Is.EquivalentTo(new[] { 53L, 63, 73, 83, 93, 54, 64, 74, 84, 94 }));
                Assert.That(ranged.Take(5).Select(i => i.Key % 10), Is.All.EqualTo(3), "ordered by key 1");
                Assert.That(open.Select(i => i.Key), Is.EqualTo(new[] { 96L, 97, 98, 99, 100 }));
                foreach (var node in nodes)
                {
                    Assert.That(((CacheStore)node.GetStore("orders")!).Count, Is.EqualTo(99), node.Self.ToString());
                    Assert.That(node.GetItem("orders", "5")?.Indexes, Is.EqualTo(new long[] { 5, 42 }), node.Self.ToString());
                }
            }
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Test, CancelAfter(30_000)]
    public async Task Each_collection_has_its_own_key_count_set_once_by_the_controller(CancellationToken cancellationToken)
    {
        var inventory = new StaticNodeInventory([.. FreePorts(3).Select(p => new NodeAddress(IPAddress.Loopback, p))]);
        // Node 0 (the controller) defaults to 2 keys, the others to 5: only the controller's default is kept.
        MeshNode[] nodes = [.. inventory.Nodes.Order().Select((a, rank) =>
        {
            var product = new CacheProduct(rank == 0 ? 2 : 5);
            return new MeshNode(a, inventory, Options, storeFactory: product.CreateStore, product: product);
        })];
        try
        {
            foreach (var node in nodes)
            {
                node.Start();
            }

            while (!(nodes[0].Role == NodeRole.Controller && nodes.Skip(1).All(n => n.Role == NodeRole.Slave)))
            {
                await Task.Delay(20, cancellationToken);
            }

            await using var mesh = new MeshClient([nodes[2].Self], new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });
            var cache = new CacheClient(mesh);
            Assert.That(await cache.EnsureCollectionAsync("narrow", cancellationToken: cancellationToken), Is.True);
            Assert.That(await cache.EnsureCollectionAsync("wide", keys: 4, cancellationToken: cancellationToken), Is.True);
            Assert.That(await cache.EnsureCollectionAsync("wide", keys: 4, cancellationToken: cancellationToken), Is.False);
            var otherCount = await Assert.ThrowsAsync<CacheException>(() => cache.EnsureCollectionAsync("wide", keys: 3, cancellationToken: cancellationToken));
            var tooMany = await Assert.ThrowsAsync<CacheException>(() => cache.EnsureCollectionAsync("huge", keys: 65, cancellationToken: cancellationToken));
            while (nodes.Any(n => n.GetStore("wide") is null || n.GetStore("narrow") is null))
            {
                await Task.Delay(20, cancellationToken);
            }

            await cache.PutAsync("narrow", [1, 10], "n"u8.ToArray(), cancellationToken);
            await cache.PutAsync("wide", [1, 10, 20, 30], "w"u8.ToArray(), cancellationToken);
            var wrongWidth = await Assert.ThrowsAsync<CacheException>(() => cache.PutAsync("wide", [2, 10], "x"u8.ToArray(), cancellationToken));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodes.Select(n => ((CacheStore)n.GetStore("narrow")!).KeyCount), Is.All.EqualTo(2));
                Assert.That(nodes.Select(n => ((CacheStore)n.GetStore("wide")!).KeyCount), Is.All.EqualTo(4));
                Assert.That(nodes.Select(n => n.Metadata.SettingsOf("narrow")), Is.All.EqualTo("{\"keys\":2}"));
                Assert.That((await cache.KeyCountAsync("wide", cancellationToken), await cache.KeyCountAsync("none", cancellationToken)), Is.EqualTo((4, (int?)null)));
                Assert.That(otherCount!.Message, Does.Contain("4 keys"));
                Assert.That(tooMany!.Message, Does.Contain("InvalidSettings").And.Contain("1 to 64"));
                Assert.That(wrongWidth, Is.Not.Null);
                Assert.That((await cache.QueryAsync("wide", 3, 30, 30, cancellationToken: cancellationToken)).Single().Key, Is.EqualTo(1));
            }
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Test, CancelAfter(30_000)]
    public async Task Reads_from_replicas_always_see_the_client_s_own_writes(CancellationToken cancellationToken)
    {
        var inventory = new StaticNodeInventory([.. FreePorts(3).Select(p => new NodeAddress(IPAddress.Loopback, p))]);
        var product = new CacheProduct(2);
        MeshNode[] nodes = [.. inventory.Nodes.Select(a => new MeshNode(a, inventory, Options, storeFactory: product.CreateStore, product: product))];
        try
        {
            foreach (var node in nodes)
            {
                node.Start();
            }

            while (!(nodes[0].Role == NodeRole.Controller && nodes.Skip(1).All(n => n.Role == NodeRole.Slave)))
            {
                await Task.Delay(20, cancellationToken);
            }

            await using var mesh = new MeshClient(inventory.Nodes, new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });
            var cache = new CacheClient(mesh, readFromReplicas: true);
            await cache.EnsureCollectionAsync("orders", cancellationToken: cancellationToken);
            for (var i = 0; i < 50; i++)
            {
                await cache.PutAsync("orders", [i % 5, i], Encoding.UTF8.GetBytes($"v{i}"), cancellationToken);
                var value = await cache.GetAsync("orders", i % 5, cancellationToken);
                var byCustomer = await cache.QueryAsync("orders", 1, i, i, cancellationToken: cancellationToken);
                Assert.That((Encoding.UTF8.GetString(value!), byCustomer.Single().Key), Is.EqualTo(($"v{i}", (long)(i % 5))), $"write {i}");
            }

            var master = nodes.Single(n => n.Metadata.MasterOf("orders") == n.Self);
            while (nodes.Any(n => n.GetDataVersion("orders") != master.GetDataVersion("orders")))
            {
                await Task.Delay(20, cancellationToken);
            }

            var before = nodes.Sum(n => n.ReplicaReads);
            for (var i = 0; i < 30; i++)
            {
                Assert.That(Encoding.UTF8.GetString((await cache.GetAsync("orders", 4, cancellationToken))!), Is.EqualTo("v49"));
            }

            Assert.That(nodes.Sum(n => n.ReplicaReads) - before, Is.EqualTo(20), "two reads in three go to the two replicas once they caught up");
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Test, CancelAfter(60_000)]
    public async Task A_mesh_with_mapped_values_restarts_with_its_data(CancellationToken cancellationToken)
    {
        var inventory = new StaticNodeInventory([.. FreePorts(3).Select(p => new NodeAddress(IPAddress.Loopback, p))]);
        var root = Directory.CreateTempSubdirectory("mycelis-cache-mesh-").FullName;
        string FolderOf(NodeAddress node) => Path.Combine(root, node.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        MeshNode[] Start()
        {
            MeshNode[] started = [.. inventory.Nodes.Select(a =>
            {
                var product = new CacheProduct(2, Path.Combine(FolderOf(a), "cache"), flushToDisk: false) { SegmentSize = 1 << 16 };
                return new MeshNode(a, inventory, Options, storeFactory: product.CreateStore, storage: new LogFileMeshStorage(FolderOf(a), flushToDisk: false), product: product);
            })];
            foreach (var node in started)
            {
                node.Start();
            }

            return started;
        }

        var nodes = Start();
        try
        {
            await using (var mesh = new MeshClient(inventory.Nodes, new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero }))
            {
                var cache = new CacheClient(mesh);
                while (!await TryEnsureAsync(cache, "orders", cancellationToken))
                {
                    await Task.Delay(50, cancellationToken);
                }

                for (var batch = 0; batch < 10; batch++)
                {
                    await cache.PutManyAsync("orders", [.. Enumerable.Range(batch * 100, 100).Select(i => new CacheItem([i, i % 10], Encoding.UTF8.GetBytes($"order {i} " + new string('o', 200))))], cancellationToken);
                }

                await cache.DeleteAsync("orders", 7, cancellationToken);
                await cache.PutAsync("orders", [8, 3], "eight"u8.ToArray(), cancellationToken);
                var master = nodes.Single(n => n.Metadata.MasterOf("orders") == n.Self);
                while (nodes.Any(n => n.GetDataVersion("orders") != master.GetDataVersion("orders")))
                {
                    await Task.Delay(20, cancellationToken);
                }
            }

            var versions = nodes.Select(n => n.GetDataVersion("orders")).ToArray();
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }

            nodes = Start();
            await using (var mesh = new MeshClient(inventory.Nodes, new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero }))
            {
                var cache = new CacheClient(mesh);
                byte[]?[] values;
                while (true)
                {
                    try
                    {
                        values = await cache.GetManyAsync("orders", [7, 8, 999], cancellationToken);
                        break;
                    }
                    catch (Exception e) when (e is CacheException or MeshClientException)
                    {
                        await Task.Delay(50, cancellationToken);
                    }
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(nodes.Select(n => n.GetDataVersion("orders")), Is.EqualTo(versions));
                    Assert.That(values[0], Is.Null);
                    Assert.That(values[1], Is.EqualTo("eight"u8.ToArray()));
                    Assert.That(Encoding.UTF8.GetString(values[2]!), Does.StartWith("order 999 "));
                    Assert.That((await cache.QueryAsync("orders", 1, 3, 3, cancellationToken: cancellationToken)).Select(i => i.Key), Does.Contain(8L));
                    foreach (var node in nodes)
                    {
                        var store = (CacheStore)node.GetStore("orders")!;
                        Assert.That(store.Count, Is.EqualTo(999), node.Self.ToString());
                        Assert.That(store.ValueBytes.Reserved, Is.GreaterThan(0), "values in files");
                    }
                }
            }
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Test, CancelAfter(60_000)]
    public async Task A_streamed_feed_and_a_paged_full_copy_build_mapped_generations_aside(CancellationToken cancellationToken)
    {
        var inventory = new StaticNodeInventory([.. FreePorts(3).Select(p => new NodeAddress(IPAddress.Loopback, p))]);
        var root = Directory.CreateTempSubdirectory("mycelis-cache-feed-").FullName;
        string FolderOf(NodeAddress node) => Path.Combine(root, node.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var options = new MeshOptions
        {
            ConnectRetryInterval = Options.ConnectRetryInterval,
            ConnectTimeout = Options.ConnectTimeout,
            HeartbeatInterval = Options.HeartbeatInterval,
            MissedHeartbeatsBeforeDisabled = Options.MissedHeartbeatsBeforeDisabled,
            ForwardTimeout = Options.ForwardTimeout,
            MaxMessageSize = 256 * 1024,
            SyncPageSize = 32 * 1024,
        };
        MeshNode[] nodes = [.. inventory.Nodes.Order().Select(a =>
        {
            var product = new CacheProduct(2, Path.Combine(FolderOf(a), "cache"), flushToDisk: false) { SegmentSize = 1 << 16 };
            return new MeshNode(a, inventory, options, storeFactory: product.CreateStore, storage: new LogFileMeshStorage(FolderOf(a), flushToDisk: false), product: product);
        })];
        static IEnumerable<CacheItem> Items(int count, string text) =>
            Enumerable.Range(0, count).Select(i => new CacheItem([i, i % 10], Encoding.UTF8.GetBytes($"{text} {i} " + new string('x', 200))));
        try
        {
            foreach (var node in nodes)
            {
                node.Start();
            }

            await using var mesh = new MeshClient(
                inventory.Nodes, new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero, MaxMessageSize = options.MaxMessageSize, FeedPageSize = 32 * 1024 });
            var cache = new CacheClient(mesh);
            while (!await TryEnsureAsync(cache, "orders", cancellationToken))
            {
                await Task.Delay(50, cancellationToken);
            }

            var first = await cache.FeedAsync("orders", Items(3000, "first"), cancellationToken);
            var master = nodes.Single(n => n.Metadata.MasterOf("orders") == n.Self);
            var replica = nodes.Last(n => n != master);
            while (nodes.Any(n => n.GetDataVersion("orders") != first))
            {
                await Task.Delay(20, cancellationToken);
            }

            Assert.That(nodes.Select(n => ((CacheStore)n.GetStore("orders")!).Count), Is.All.EqualTo(3000), "about 700 KB: streamed");

            // A replica away during the next feed gets it as a full copy, in pages, built aside.
            replica.Deactivate();
            while (master.GetState(replica.Self) != NodeState.Disabled)
            {
                await Task.Delay(20, cancellationToken);
            }

            var second = await cache.FeedAsync("orders", Items(2000, "second"), cancellationToken);
            await cache.DeleteAsync("orders", 5, cancellationToken);
            replica.Activate();
            while (nodes.Any(n => n.GetDataVersion("orders") != second + 1))
            {
                await Task.Delay(20, cancellationToken);
            }

            var store = (CacheStore)replica.GetStore("orders")!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.Count, Is.EqualTo(1999));
                Assert.That(Encoding.UTF8.GetString(store.Get("1999")!.Item!.Value), Does.StartWith("second 1999 "));
                Assert.That(store.GetEntry("5"), Is.EqualTo(new DataEntry("5", second + 1, null)));
                Assert.That(store.Get("2500"), Is.Null);
            }
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<bool> TryEnsureAsync(CacheClient cache, string collection, CancellationToken cancellationToken)
    {
        try
        {
            await cache.EnsureCollectionAsync(collection, cancellationToken: cancellationToken);
            return true;
        }
        catch (Exception e) when (e is CacheException or MeshClientException)
        {
            return false;
        }
    }

    [Test, CancelAfter(30_000)]
    public async Task Typed_objects_go_in_and_come_out_by_id_query_and_stream(CancellationToken cancellationToken)
    {
        var inventory = new StaticNodeInventory([.. FreePorts(3).Select(p => new NodeAddress(IPAddress.Loopback, p))]);
        var product = new CacheProduct();
        MeshNode[] nodes = [.. inventory.Nodes.Select(a => new MeshNode(a, inventory, Options, storeFactory: product.CreateStore, product: product))];
        try
        {
            foreach (var node in nodes)
            {
                node.Start();
            }

            while (!(nodes[0].Role == NodeRole.Controller && nodes.Skip(1).All(n => n.Role == NodeRole.Slave)))
            {
                await Task.Delay(20, cancellationToken);
            }

            await using var mesh = new MeshClient(inventory.Nodes, new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });
            var schema = CacheSchema.Json(TestJson.Default.Order, ("id", o => o.Id), ("customer", o => o.Customer), ("day", o => o.Day));
            var orders = new CacheCollection<Order>(new CacheClient(mesh, readFromReplicas: true), "orders", schema);
            Assert.That(await orders.EnsureCreatedAsync(cancellationToken), Is.True);
            Assert.That(await orders.PutAllAsync(Generate(1, 2000), batchSize: 300, cancellationToken: cancellationToken), Is.EqualTo(2000));
            await orders.PutAsync(new Order(7, 3, 25_000, "changed"), cancellationToken);
            await orders.DeleteAsync(8, cancellationToken);

            var one = await orders.GetAsync(7, cancellationToken);
            var many = await orders.GetManyAsync([1, 8, 9999, 2000], cancellationToken);
            var queried = await orders.QueryAsync("customer=3 day>=24000", cancellationToken: cancellationToken);
            List<Order> streamed = [];
            await foreach (var order in orders.StreamAsync(schema.Parse("day=[20000..30000)"), pageItems: 64, cancellationToken: cancellationToken))
            {
                streamed.Add(order);
            }

            List<Order> all = [];
            await foreach (var order in orders.StreamAllAsync(cancellationToken))
            {
                all.Add(order);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(one, Is.EqualTo(new Order(7, 3, 25_000, "changed")));
                Assert.That(many.Select(o => o?.Id), Is.EqualTo(new long?[] { 1, null, null, 2000 }));
                Assert.That(queried, Is.EqualTo(new[] { new Order(7, 3, 25_000, "changed") }), "the only day >= 24000 (others: 20000-23649)");
                Assert.That(streamed.Select(o => (o.Day, o.Id)), Is.Ordered, "by day, then id");
                Assert.That(streamed.Select(o => o.Id), Is.EquivalentTo(Enumerable.Range(1, 2000).Where(i => i != 8).Select(i => (long)i)),
                    "every day is in the range (7's moved to 25000), 8 deleted");
                Assert.That(all.Select(o => o.Id), Is.EqualTo(Enumerable.Range(1, 2000).Where(i => i != 8).Select(i => (long)i)));
            }

            // A feed replaces everything at once.
            await orders.FeedAsync(Generate2(5000, 10), cancellationToken);
            List<long> fed = [];
            await foreach (var order in orders.StreamAllAsync(cancellationToken))
            {
                fed.Add(order.Id);
            }

            Assert.That(fed, Is.EqualTo(Enumerable.Range(5000, 10).Select(i => (long)i)));
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }

        static async IAsyncEnumerable<Order> Generate(int start, int count)
        {
            foreach (var order in Generate2(start, count))
            {
                await Task.Yield();
                yield return order;
            }
        }

        static IEnumerable<Order> Generate2(int start, int count) =>
            Enumerable.Range(start, count).Select(i => new Order(i, i % 13, 20_000 + (i * 7 % 3650), $"order {i}"));
    }

    private static int[] FreePorts(int count)
    {
        TcpListener[] listeners = [.. Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0))];
        foreach (var listener in listeners)
        {
            listener.Start();
        }

        var ports = listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port).ToArray();
        foreach (var listener in listeners)
        {
            listener.Stop();
        }

        return ports;
    }
}

public sealed record Order(long Id, long Customer, long Day, string Note);

[System.Text.Json.Serialization.JsonSerializable(typeof(Order))]
internal sealed partial class TestJson : System.Text.Json.Serialization.JsonSerializerContext;
