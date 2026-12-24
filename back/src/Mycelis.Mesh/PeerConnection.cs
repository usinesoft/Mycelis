using System.Net.Sockets;

namespace Mycelis.Mesh;

/// <summary>Per-peer counters; they survive reconnections.</summary>
internal sealed class PeerCounters
{
    private long messagesSent;
    private long messagesReceived;
    private long bytesSent;
    private long bytesReceived;
    private long heartbeatsSent;
    private long heartbeatsReceived;
    private readonly long[] framesSent = new long[byte.MaxValue + 1];

    public long MessagesSent => Interlocked.Read(ref messagesSent);

    public long MessagesReceived => Interlocked.Read(ref messagesReceived);

    public long BytesSent => Interlocked.Read(ref bytesSent);

    public long BytesReceived => Interlocked.Read(ref bytesReceived);

    public long HeartbeatsSent => Interlocked.Read(ref heartbeatsSent);

    public long HeartbeatsReceived => Interlocked.Read(ref heartbeatsReceived);

    /// <summary>Frames of <paramref name="kind"/> written to this peer, every kind included (tests check frame counts).</summary>
    public long FramesSent(MessageKind kind) => Interlocked.Read(ref framesSent[(byte)kind]);

    public void OnFrameSent(MessageKind kind) => Interlocked.Increment(ref framesSent[(byte)kind]);

    public void OnHeartbeatSent() => Interlocked.Increment(ref heartbeatsSent);

    public void OnHeartbeatReceived() => Interlocked.Increment(ref heartbeatsReceived);

    public void OnSent(int bytes)
    {
        Interlocked.Increment(ref messagesSent);
        Interlocked.Add(ref bytesSent, bytes);
    }

    public void OnReceived(int bytes)
    {
        Interlocked.Increment(ref messagesReceived);
        Interlocked.Add(ref bytesReceived, bytes);
    }
}

/// <summary>One bidirectional TCP connection to a peer, whichever side opened it.</summary>
/// <param name="stream">The connection's stream: the socket's, or TLS over it (<see cref="MeshTls"/>).</param>
/// <param name="live">Whether this node is active now: its frames then carry <see cref="MessageFraming.LiveFlag"/>.</param>
internal sealed class PeerConnection(NodeAddress remote, TcpClient client, Stream stream, ConnectionDirection direction, PeerCounters counters, Func<bool> live)
{
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly CancellationTokenSource closed = new();
    private int isClosed;

    public NodeAddress Remote { get; } = remote;

    public ConnectionDirection Direction { get; } = direction;

    public PeerCounters Counters { get; } = counters;

    public Stream Stream => stream;

    public Task ReceiveTask { get; set; } = Task.CompletedTask;

    /// <summary>Cancelled when the connection is closed.</summary>
    public CancellationToken Token => closed.Token;

    public Task SendAsync(MessageKind kind, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) =>
        SendAsync(kind, ReadOnlyMemory<byte>.Empty, body, cancellationToken);

    /// <summary>
    /// Sends a frame whose body is <paramref name="prefix"/> then <paramref name="body"/> (one body shared by several
    /// peers, each with its own request id). Both are read before it completes: the caller may reuse them then.
    /// </summary>
    public async Task SendAsync(MessageKind kind, ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed.Token);
        await writeLock.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            await MessageFraming.WriteAsync(stream, kind, live(), prefix, body, linked.Token).ConfigureAwait(false);
            Counters.OnFrameSent(kind);
        }
        catch
        {
            // A partially written frame corrupts the stream: the connection cannot be reused.
            Close();
            throw;
        }
        finally
        {
            writeLock.Release();
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref isClosed, 1) == 1)
        {
            return;
        }

        closed.Cancel();
        stream.Dispose();
        client.Dispose();
    }
}
