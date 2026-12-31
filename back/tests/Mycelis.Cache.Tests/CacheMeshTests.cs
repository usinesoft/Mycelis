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
            var secret = await Assert.ThrowsAsync<CacheException>(() => cache.EnsureCollectionAsync("#secret", cancellationToken: cancellationToken));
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
                Assert.That(secret!.Message, Does.Contain("no secret collections"));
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
    public async Task A_mesh_with_mapped_values_restarts_with_its_data_and_its_transient_collections_empty(CancellationToken cancellationToken)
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
            // the whole mesh first: a collection can be added with 2 of 3 nodes, and a change then replicated to a
            // node that does not know the collection yet is NotReplicated
            while (!(nodes[0].Role == NodeRole.Controller && nodes.Skip(1).All(n => n.Role == NodeRole.Slave)))
            {
                await Task.Delay(20, cancellationToken);
            }

            await using (var mesh = new MeshClient(inventory.Nodes, new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero }))
            {
                var cache = new CacheClient(mesh);
                while (!await TryEnsureAsync(cache, "orders", cancellationToken))
                {
                    await Task.Delay(50, cancellationToken);
                }

                await cache.EnsureCollectionAsync("@hot", 2, cancellationToken);
                while (!nodes.All(n => n.Metadata.Contains("orders") && n.Metadata.Contains("@hot")))
                {
                    await Task.Delay(20, cancellationToken);
                }

                await cache.PutManyAsync("@hot", [.. Enumerable.Range(0, 100).Select(i => new CacheItem([i, 0], "hot"u8.ToArray()))], cancellationToken);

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
            var named = Directory.GetFiles(root, "name", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
            Assert.That(named, Does.Contain("orders").And.Not.Contain("@hot"), "a transient collection has no files");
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

                    Assert.That(nodes.Select(n => n.GetItems("@hot")?.Count), Has.All.EqualTo(0), "back empty");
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
    public async Task Conditional_changes_use_the_versions_reads_give(CancellationToken cancellationToken)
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
            await orders.EnsureCreatedAsync(cancellationToken);

            var created = await orders.PutAsync(new Order(1, 7, 20_000, "new"), DataOperation.Absent, cancellationToken);
            var twice = await Assert.ThrowsAsync<CacheConflictException>(() => orders.PutAsync(new Order(1, 7, 20_000, "again"), DataOperation.Absent, cancellationToken));
            await orders.PutAsync(new Order(2, 7, 20_001, "other"), cancellationToken);

            // Read, change, write back: the first writer wins, the second learns the new version.
            var read = await orders.GetVersionedAsync(1, cancellationToken);
            var updated = await orders.PutAsync(read!.Item with { Note = "paid" }, read.Version, cancellationToken);
            var stale = await Assert.ThrowsAsync<CacheConflictException>(() => orders.PutAsync(read.Item with { Note = "lost" }, read.Version, cancellationToken));

            // Both or neither: 2's version is stale, so 1 is not changed either.
            var both = await orders.GetManyVersionedAsync([1, 2, 3], cancellationToken);
            await orders.PutAsync(new Order(2, 7, 20_001, "changed meanwhile"), cancellationToken);
            var transaction = await Assert.ThrowsAsync<CacheConflictException>(() => orders.PutManyAsync(
                [(both[0]!.Item with { Note = "t" }, both[0]!.Version), (both[1]!.Item with { Note = "t" }, both[1]!.Version)], cancellationToken));

            var deleteStale = await Assert.ThrowsAsync<CacheConflictException>(() => orders.DeleteAsync(1, read.Version, cancellationToken));
            await orders.DeleteAsync(1, updated, cancellationToken);

            using (Assert.EnterMultipleScope())
            {
                Assert.That((twice!.Key, twice.Version), Is.EqualTo((1L, created)));
                Assert.That(read.Version, Is.EqualTo(created));
                Assert.That((stale!.Key, stale.Version), Is.EqualTo((1L, updated)));
                Assert.That(both[2], Is.Null);
                Assert.That(transaction!.Key, Is.EqualTo(2));
                Assert.That((await orders.GetAsync(1, cancellationToken))?.Note, Is.Null, "deleted");
                Assert.That(deleteStale!.Version, Is.EqualTo(updated));
                Assert.That((await orders.GetVersionedAsync(2, cancellationToken))?.Item.Note, Is.EqualTo("changed meanwhile"));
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
            Assert.That(await orders.EnsureCreatedAsync(cancellationToken), Is.False);
            var renamed = CacheSchema.Json(TestJson.Default.Order, ("id", o => o.Id), ("client", o => o.Customer), ("day", o => o.Day));
            var otherNames = await Assert.ThrowsAsync<CacheException>(() => new CacheCollection<Order>(orders.Client, "orders", renamed).EnsureCreatedAsync(cancellationToken));
            Assert.That(otherNames!.Message, Does.Contain("3 keys (id, customer, day)"));
            Assert.That(await orders.Client.KeyNamesAsync("orders", cancellationToken), Is.EqualTo(new[] { "id", "customer", "day" }));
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

    [Test, CancelAfter(60_000)]
    public async Task The_cli_mocks_customers_and_invoices_shows_and_benchmarks_queries(CancellationToken cancellationToken)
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
            var output = new StringWriter();
            var shell = new Mycelis.Shell.CommandShell(mesh, new StringReader(""), output, interactive: false);
            Mycelis.Cache.Cli.CacheCommands.Register(shell);

            async Task<string> Run(string line)
            {
                output.GetStringBuilder().Clear();
                Assert.That(await shell.ExecuteAsync(line, cancellationToken), Is.True, line);
                return output.ToString();
            }

            var customers = await Run("mock customers 200");
            var invoices = await Run("mock invoices 1000 --customers=200");
            var upserted = await Run("mock invoice 10 put --start=1001 --customers=200");
            var one = await Run("show invoices id=1005");
            var three = await Run("show customers id=[1..3]");
            var limited = await Run("show invoices date>=20220101 --limit=4");
            var benchmark = await Run("query invoices customer=1 date=[20250101..) --seconds=1 --concurrency=2");
            var streamed = await Run("query customers --stream --seconds=1 --concurrency=1");
            var unknownKey = await Run("show invoices nope=1");
            var unknownType = await Run("show orders");
            var keys = await Run("keys invoices");
            await mesh.ChangeCollectionAsync(CollectionChange.Add("bills", "{\"keys\":[\"id\",\"client\"]}"), cancellationToken);
            await mesh.ChangeCollectionAsync(CollectionChange.Add("plain", "{\"keys\":2}"), cancellationToken);
            var billKeys = await Run("keys bills");
            var plainKeys = await Run("keys plain");
            var noKeys = await Run("keys nothing");
            var named = await Run("query bills client=3 --seconds=1 --concurrency=1");
            var byIndex = await Run("query plain 1=3 --seconds=1 --concurrency=1");

            var expected = new Mycelis.Cache.Cli.MockData().Invoice(1005, 200);
            var shown = System.Text.Json.JsonDocument.Parse(one[..(one.LastIndexOf(']') + 1)]).RootElement;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(customers, Does.StartWith("Fed 200 customers (ids 1-200)"));
                Assert.That(invoices, Does.StartWith("Fed 1,000 invoices (ids 1-1,000)"));
                Assert.That(upserted, Does.StartWith("Put 10 invoices (ids 1,001-1,010)"));
                Assert.That(shown.GetArrayLength(), Is.EqualTo(1));
                Assert.That(shown[0].GetProperty("number").GetString(), Is.EqualTo(expected.Number));
                Assert.That(shown[0].GetProperty("customerId").GetInt64(), Is.EqualTo(expected.CustomerId));
                Assert.That(shown[0].GetProperty("total").GetDecimal(), Is.EqualTo(expected.Total));
                Assert.That(one, Does.EndWith("1 item." + Environment.NewLine));
                Assert.That(three, Does.Contain("\"id\": 1,").And.Contain("\"id\": 3,").And.EndsWith("3 items." + Environment.NewLine));
                Assert.That(limited, Does.EndWith("4 shown, more match (--limit=N or --all)." + Environment.NewLine));
                Assert.That(benchmark, Does.StartWith("customer=1 date=[20250101..): "));
                Assert.That(benchmark, Does.Contain("queries/s").And.Contain("errors 0."));
                Assert.That(streamed, Does.StartWith("(all): 200 items").And.Contain("streamed"));
                Assert.That(unknownKey, Does.StartWith("error: Unknown key 'nope'"));
                Assert.That(unknownType, Does.StartWith("error: Unknown type 'orders'"));
                Assert.That(keys, Is.EqualTo("invoices: id, customer, date, total" + Environment.NewLine), "named by mock");
                Assert.That(nodes.Select(n => n.Metadata.SettingsOf("invoices")), Is.All.EqualTo("{\"keys\":[\"id\",\"customer\",\"date\",\"total\"]}"));
                Assert.That(billKeys, Is.EqualTo("bills: id, client" + Environment.NewLine));
                Assert.That(plainKeys, Does.StartWith("plain: 2 keys, unnamed"));
                Assert.That(noKeys, Does.StartWith("No collection 'nothing'"));
                Assert.That(named, Does.StartWith("client=3: 0 items").And.Contain("errors 0."));
                Assert.That(byIndex, Does.StartWith("1=3: 0 items").And.Contain("errors 0."));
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

    [Test]
    public void Mock_data_is_the_same_for_the_same_seed()
    {
        var first = new Mycelis.Cache.Cli.MockData(7);
        var second = new Mycelis.Cache.Cli.MockData(7);
        var other = new Mycelis.Cache.Cli.MockData(8);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Customer(12), Is.EqualTo(first.Customer(12)));
            Assert.That(second.Invoice(12, 100).Number, Is.EqualTo(first.Invoice(12, 100).Number));
            Assert.That(second.Invoice(12, 100).Lines, Is.EqualTo(first.Invoice(12, 100).Lines));
            Assert.That(other.Customer(12), Is.Not.EqualTo(first.Customer(12)));
            Assert.That(Enumerable.Range(1, 500).Select(i => first.Invoice(i, 100).CustomerId), Is.All.InRange(1L, 100L));
        }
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
