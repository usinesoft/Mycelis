using System.Net.Sockets;
using System.Text;

namespace Mycelis.Mesh.Tests;

/// <summary>Several requests in flight on one client connection, answered in any order.</summary>
[CancelAfter(20_000)]
public class PipeliningTests
{
    /// <summary>"wait" answers once <see cref="Gate"/> opens; "echo" answers its body at once.</summary>
    private sealed class GatedProduct : MeshProduct
    {
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<ProductReply> HandleRequestAsync(MeshNode node, ProductRequest request, CancellationToken cancellationToken)
        {
            switch (request.Operation)
            {
                case "wait":
                    await Gate.Task.WaitAsync(cancellationToken);
                    return ProductReply.Done(Encoding.UTF8.GetBytes("waited"));
                case "echo":
                    return ProductReply.Done(request.Body);
                default:
                    return ProductReply.UnknownOperation;
            }
        }
    }

    private static async Task<(TestMesh Mesh, MeshNode Master)> StartAsync(MeshProduct product, CancellationToken cancellationToken)
    {
        var mesh = TestMesh.Create(3, product: product);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 0), cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        return (mesh, master);
    }

    private static async Task<string> RequestAsync(NodeConnectionPool pool, string operation, string body, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var request = DataMessages.SerializeProductRequest(new ProductRequest("orders", operation, Encoding.UTF8.GetBytes(body)));
        var response = await pool.ExchangeAsync(MessageKind.ProductRequest, request, MessageKind.ProductResponse, timeout, cancellationToken);
        return DataMessages.TryParseProductResult(response, out var result) && result.Status == ProductStatus.Done
            ? Encoding.UTF8.GetString(result.Body)
            : throw new InvalidDataException($"unexpected answer {result?.Status}");
    }

    [Test]
    public async Task A_quick_answer_overtakes_a_slow_one_on_the_same_connection(CancellationToken cancellationToken)
    {
        var product = new GatedProduct();
        var (mesh, master) = await StartAsync(product, cancellationToken);
        await using var _ = mesh;
        using var pool = new NodeConnectionPool(master.Self, new MeshClientOptions { PoolSize = 1 });

        var slow = RequestAsync(pool, "wait", "", TimeSpan.FromSeconds(10), cancellationToken);
        var quick = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => RequestAsync(pool, "echo", $"q{i}", TimeSpan.FromSeconds(10), cancellationToken)));
        var overtaken = !slow.IsCompleted;
        product.Gate.SetResult();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(overtaken, Is.True, "the slow request was still running");
            Assert.That(quick, Is.EqualTo(Enumerable.Range(0, 20).Select(i => $"q{i}")), "each answer reaches its own caller");
            Assert.That(await slow, Is.EqualTo("waited"));
            Assert.That(pool.ConnectionCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Answers_reach_their_callers_on_the_thread_pool_when_inline_completions_are_off(CancellationToken cancellationToken)
    {
        var product = new GatedProduct();
        var (mesh, master) = await StartAsync(product, cancellationToken);
        await using var _ = mesh;
        using var pool = new NodeConnectionPool(master.Self, new MeshClientOptions { PoolSize = 1, InlineCompletions = false });

        var slow = RequestAsync(pool, "wait", "", TimeSpan.FromSeconds(10), cancellationToken);
        var quick = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => RequestAsync(pool, "echo", $"q{i}", TimeSpan.FromSeconds(10), cancellationToken)));
        product.Gate.SetResult();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(quick, Is.EqualTo(Enumerable.Range(0, 20).Select(i => $"q{i}")));
            Assert.That(await slow, Is.EqualTo("waited"));
        }
    }

    [Test]
    public async Task Callers_that_send_again_from_the_read_loop_get_every_answer(CancellationToken cancellationToken)
    {
        // Each caller resumes on the read loop (writer held) and sends its next request from there: those requests
        // must go out at the release, whatever the batch.
        var (mesh, master) = await StartAsync(new GatedProduct(), cancellationToken);
        await using var _ = mesh;
        using var pool = new NodeConnectionPool(master.Self, new MeshClientOptions { PoolSize = 1 });

        var answers = await Task.WhenAll(Enumerable.Range(0, 64).Select(async caller =>
        {
            var received = new List<string>();
            for (var i = 0; i < 50; i++)
            {
                received.Add(await RequestAsync(pool, "echo", $"{caller}.{i}", TimeSpan.FromSeconds(10), cancellationToken));
            }

            return received;
        }));

        Assert.That(answers.Select((a, caller) => a.SequenceEqual(Enumerable.Range(0, 50).Select(i => $"{caller}.{i}"))), Is.All.True);
    }

    [Test]
    public async Task A_cancelled_request_ends_at_once_and_keeps_the_connection(CancellationToken cancellationToken)
    {
        var product = new GatedProduct();
        var (mesh, master) = await StartAsync(product, cancellationToken);
        await using var _ = mesh;
        using var pool = new NodeConnectionPool(master.Self, new MeshClientOptions { PoolSize = 1 });
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var waiting = RequestAsync(pool, "wait", "", TimeSpan.FromSeconds(10), cancel.Token);
        await cancel.CancelAsync();

        Assert.That(() => waiting, Throws.InstanceOf<OperationCanceledException>());
        product.Gate.SetResult();
        Assert.That(await RequestAsync(pool, "echo", "after", TimeSpan.FromSeconds(5), cancellationToken), Is.EqualTo("after"));
    }

    [Test]
    public async Task A_timeout_abandons_one_request_and_keeps_the_connection(CancellationToken cancellationToken)
    {
        var product = new GatedProduct();
        var (mesh, master) = await StartAsync(product, cancellationToken);
        await using var _ = mesh;
        using var pool = new NodeConnectionPool(master.Self, new MeshClientOptions { PoolSize = 1 });
        var connection = await pool.GetAsync(cancellationToken);

        Assert.That(() => RequestAsync(pool, "wait", "", TimeSpan.FromMilliseconds(200), cancellationToken), Throws.InstanceOf<TimeoutException>());
        product.Gate.SetResult(); // The late answer comes back and is dropped.
        var next = await RequestAsync(pool, "echo", "after", TimeSpan.FromSeconds(5), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(next, Is.EqualTo("after"));
            Assert.That(pool.IsDown, Is.False);
            Assert.That(await pool.GetAsync(cancellationToken), Is.SameAs(connection));
        }
    }

    [Test]
    public async Task A_client_that_sends_one_request_at_a_time_without_ids_is_still_served(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        using var client = new TcpClient();
        await client.ConnectAsync(mesh[0].Self.ToEndPoint(), cancellationToken);
        var stream = client.GetStream();

        await MessageFraming.WriteAsync(stream, Handshake.CreateSequentialClient(), cancellationToken);
        await MessageFraming.WriteAsync(stream, MessageKind.TopologyRequest, ReadOnlyMemory<byte>.Empty, cancellationToken);
        var frame = await MessageFraming.ReadAsync(stream, 1024 * 1024, cancellationToken);

        Assert.That(frame, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((MessageKind)frame![0], Is.EqualTo(MessageKind.TopologyResponse));
            Assert.That(MeshTopologySnapshot.TryParse(frame.AsSpan(1).ToArray(), out var topology) ? topology.Source : null, Is.EqualTo(mesh[0].Self));
        }
    }
}

public class RequestGateTests
{
    [Test]
    public async Task The_reader_waits_at_the_limit_until_a_request_ends()
    {
        var gate = new RequestGate(2);
        var first = gate.EnterAsync(CancellationToken.None);
        var second = gate.EnterAsync(CancellationToken.None);
        var third = gate.EnterAsync(CancellationToken.None).AsTask();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((first.IsCompletedSuccessfully, second.IsCompletedSuccessfully), Is.EqualTo((true, true)));
            Assert.That(third.IsCompleted, Is.False, "over the limit");
        }

        gate.Exit();
        await third.WaitAsync(TimeSpan.FromSeconds(5));
        gate.Exit();
        gate.Exit();
        Assert.That(gate.EnterAsync(CancellationToken.None).IsCompletedSuccessfully, Is.True, "places came back");
    }
}
