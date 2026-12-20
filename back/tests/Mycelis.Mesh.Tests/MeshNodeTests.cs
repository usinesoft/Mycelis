using System.Collections.Concurrent;

namespace Mycelis.Mesh.Tests;

[CancelAfter(15_000)]
public class MeshNodeTests
{
    [Test]
    public async Task Nodes_form_a_full_mesh(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);

        mesh.StartAll();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh.Nodes.Select(n => n.Rank), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(mesh[0].ConnectedPeers, Is.EquivalentTo(new[] { mesh[1].Self, mesh[2].Self }));
            Assert.That(mesh[1].ConnectedPeers, Is.EquivalentTo(new[] { mesh[0].Self, mesh[2].Self }));
            Assert.That(mesh[2].ConnectedPeers, Is.EquivalentTo(new[] { mesh[0].Self, mesh[1].Self }));
        }
    }

    [Test]
    public async Task Lower_rank_opens_the_connection(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);

        mesh.StartAll();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);

        var status = mesh[1].GetStatus();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status[0].Direction, Is.EqualTo(ConnectionDirection.Incoming));
            Assert.That(status[1].IsSelf, Is.True);
            Assert.That(status[2].Direction, Is.EqualTo(ConnectionDirection.Outgoing));
        }
    }

    [Test]
    public async Task Large_messages_keep_their_payload_after_the_next_frames(CancellationToken cancellationToken)
    {
        // Frames from 64 KiB are read into pooled buffers: a payload handed to MessageReceived must be the receiver's
        // own copy, not a buffer the next frame reuses.
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);
        var first = Enumerable.Repeat((byte)1, 200_000).ToArray();
        var second = Enumerable.Repeat((byte)2, 200_000).ToArray();

        await mesh[0].SendAsync(mesh[1].Self, first, cancellationToken);
        var one = await mesh.ReceiveAsync(mesh[1], cancellationToken);
        await mesh[0].SendAsync(mesh[1].Self, second, cancellationToken);
        var two = await mesh.ReceiveAsync(mesh[1], cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(one.Payload.ToArray(), Is.EqualTo(first));
            Assert.That(two.Payload.ToArray(), Is.EqualTo(second));
        }
    }

    [Test]
    public async Task Message_is_delivered_in_both_directions_of_a_connection(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);

        var upSent = await mesh[0].SendAsync(mesh[1].Self, "up"u8.ToArray(), cancellationToken);
        var up = await mesh.ReceiveAsync(mesh[1], cancellationToken);
        var downSent = await mesh[1].SendAsync(mesh[0].Self, "down"u8.ToArray(), cancellationToken);
        var down = await mesh.ReceiveAsync(mesh[0], cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((upSent, downSent), Is.EqualTo((true, true)));
            Assert.That(up.From, Is.EqualTo(mesh[0].Self));
            Assert.That(up.Payload.ToArray(), Is.EqualTo("up"u8.ToArray()));
            Assert.That(down.From, Is.EqualTo(mesh[1].Self));
            Assert.That(down.Payload.ToArray(), Is.EqualTo("down"u8.ToArray()));
        }
    }

    [Test]
    public async Task Broadcast_reaches_every_other_node(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(4);
        mesh.StartAll();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);

        var delivered = await mesh[2].BroadcastAsync("hello"u8.ToArray(), cancellationToken);

        Assert.That(delivered, Is.EqualTo(3));
        int[] receivers = [0, 1, 3];
        foreach (var rank in receivers)
        {
            var message = await mesh.ReceiveAsync(mesh[rank], cancellationToken);
            Assert.That(message.From, Is.EqualTo(mesh[2].Self));
        }
    }

    [Test]
    public async Task Messages_from_one_sender_arrive_in_order(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);

        for (var i = 0; i < 100; i++)
        {
            await mesh[1].SendAsync(mesh[0].Self, BitConverter.GetBytes(i), cancellationToken);
        }

        List<int> received = [];
        for (var i = 0; i < 100; i++)
        {
            received.Add(BitConverter.ToInt32((await mesh.ReceiveAsync(mesh[0], cancellationToken)).Payload.Span));
        }

        Assert.That(received, Is.EqualTo(Enumerable.Range(0, 100)));
    }

    [Test]
    public async Task Joined_and_left_events_are_raised(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        var joined = new ConcurrentBag<NodeAddress>();
        var left = new TaskCompletionSource<NodeAddress>(TaskCreationOptions.RunContinuationsAsynchronously);
        mesh[0].NodeJoined += (_, e) => joined.Add(e.Node);
        mesh[0].NodeLeft += (_, e) => left.TrySetResult(e.Node);

        mesh.StartAll();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);
        await mesh[2].StopAsync();
        var gone = await left.Task.WaitAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(joined, Is.EquivalentTo(new[] { mesh[1].Self, mesh[2].Self }));
            Assert.That(gone, Is.EqualTo(mesh[2].Self));
            Assert.That(mesh[0].ConnectedPeers, Is.EqualTo(new[] { mesh[1].Self }));
        }
    }

    [Test]
    public async Task Node_started_late_is_connected_by_retry(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);

        mesh[0].Start();
        await Task.Delay(200, cancellationToken);
        mesh[1].Start();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);

        Assert.That(mesh[0].ConnectedPeers, Is.EqualTo(new[] { mesh[1].Self }));
    }

    [Test]
    public async Task Send_to_unconnected_node_returns_false(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh[0].Start();

        var sent = await mesh[0].SendAsync(mesh[1].Self, "lost"u8.ToArray(), cancellationToken);

        Assert.That(sent, Is.False);
    }

    [Test]
    public async Task Status_counts_messages_per_peer(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitUntilFullyConnectedAsync(cancellationToken);

        await mesh[0].SendAsync(mesh[1].Self, new byte[10], cancellationToken);
        await mesh[0].SendAsync(mesh[1].Self, new byte[20], cancellationToken);
        await mesh.ReceiveAsync(mesh[1], cancellationToken);
        await mesh.ReceiveAsync(mesh[1], cancellationToken);

        var sender = mesh[0].GetStatus()[1];
        var receiver = mesh[1].GetStatus()[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That((sender.MessagesSent, sender.BytesSent), Is.EqualTo((2L, 30L)));
            Assert.That((receiver.MessagesReceived, receiver.BytesReceived), Is.EqualTo((2L, 30L)));
        }
    }
}
