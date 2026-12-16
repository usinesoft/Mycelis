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
            Assert.That(await cache.EnsureCollectionAsync("orders", cancellationToken), Is.True);
            await cache.PutManyAsync("orders", [.. Enumerable.Range(1, 100).Select(i => new CacheItem([i, i % 10], Encoding.UTF8.GetBytes($"order {i}")))], cancellationToken);
            await cache.PutAsync("orders", [5, 42], Encoding.UTF8.GetBytes("moved"), cancellationToken);
            await cache.DeleteAsync("orders", 15, cancellationToken);

            var values = await cache.GetManyAsync("orders", [5, 15, 99, 1000], cancellationToken);
            var byCustomer = await cache.QueryAsync("orders", 1, 5, 5, cancellationToken: cancellationToken);
            var limited = await cache.QueryAsync("orders", 0, 1, 100, limit: 3, cancellationToken: cancellationToken);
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
