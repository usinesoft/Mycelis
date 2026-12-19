using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;

namespace Mycelis.Mesh;

/// <summary>
/// One client connection to one node, shared by any number of callers: each request carries an id, the node answers
/// with the same id, in any order, and a reader loop hands each answer to its caller. Requests are written as they come
/// (<see cref="FrameWriter"/>: several at once under load, at once alone). Used through a <see cref="NodeConnectionPool"/>.
/// </summary>
internal sealed class MeshConnection : IDisposable
{
    private readonly TcpClient client;
    private readonly NetworkStream stream;
    private readonly FrameWriter writer;
    private readonly MeshClientOptions options;
    private readonly ConcurrentDictionary<uint, Waiter> waiters = new();
    private uint lastId;
    private int pending;
    private readonly Timer sweeper;
    private volatile bool retired;
    private volatile Exception? failure;

    /// <summary>How often the requests in flight are checked for their timeout: a timeout fires up to this much late.</summary>
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>A request in flight: completed by its answer, by the sweep at its deadline, or by its caller's cancellation.</summary>
    private sealed class Waiter(MessageKind expected, TimeSpan timeout)
        : TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public MessageKind Expected => expected;

        public TimeSpan Timeout => timeout;

        public long Deadline { get; } = Environment.TickCount64 + (long)Math.Min(timeout.TotalMilliseconds, long.MaxValue / 2);
    }

    private MeshConnection(NodeAddress node, TcpClient client, object generation, MeshClientOptions options)
    {
        Node = node;
        this.client = client;
        this.options = options;
        stream = client.GetStream();
        writer = new FrameWriter(stream, Fail);
        Generation = generation;
        sweeper = new Timer(static state => ((MeshConnection)state!).Sweep(), this, SweepInterval, SweepInterval);
    }

    public NodeAddress Node { get; }

    /// <summary>The pool generation it was opened in: a connection from before the node was marked down is not reused.</summary>
    public object Generation { get; }

    /// <summary>Requests sent and not answered yet.</summary>
    public int Pending => Volatile.Read(ref pending);

    /// <summary>The connection failed or was closed: it takes no more requests.</summary>
    public bool IsBroken => failure is not null;

    /// <summary>Connects to <paramref name="node"/> and sends the client handshake, within <see cref="MeshClientOptions.ConnectTimeout"/>.</summary>
    public static async Task<MeshConnection> OpenAsync(NodeAddress node, object generation, MeshClientOptions options, CancellationToken cancellationToken)
    {
        var client = new TcpClient(node.Address.AddressFamily) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);
            await client.ConnectAsync(node.ToEndPoint(), timeout.Token).ConfigureAwait(false);
            await MessageFraming.WriteAsync(client.GetStream(), Handshake.CreateClient(), timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        var connection = new MeshConnection(node, client, generation, options);
        _ = connection.ReadLoopAsync();
        return connection;
    }

    /// <summary>
    /// Sends one request and returns the body of its answer, which must be of the <paramref name="expected"/> kind.
    /// A timeout or a cancellation abandons this request only: a late answer is dropped, and the connection stays usable.
    /// No timer per request: one sweep per connection (<see cref="SweepInterval"/>) fails the requests past their deadline.
    /// </summary>
    /// <exception cref="TimeoutException">No answer within <paramref name="timeout"/>.</exception>
    /// <exception cref="IOException">The connection failed (every request in flight on it fails).</exception>
    public async Task<byte[]> ExchangeAsync(
        MessageKind request, ReadOnlyMemory<byte> body, MessageKind expected, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref lastId);
        var waiter = new Waiter(expected, timeout);
        waiters[id] = waiter;
        Interlocked.Increment(ref pending);
        try
        {
            // Checked after registering: a failure from now on reaches this waiter.
            if (failure is { } failed)
            {
                throw new IOException($"The connection to {Node} failed: {failed.Message}", failed);
            }

            await writer.SendAsync(request, id, body).ConfigureAwait(false);
            if (!cancellationToken.CanBeCanceled)
            {
                return await waiter.Task.ConfigureAwait(false);
            }

            using (cancellationToken.UnsafeRegister(static (state, token) => ((Waiter)state!).TrySetCanceled(token), waiter))
            {
                return await waiter.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            waiters.TryRemove(id, out _);
            if (Interlocked.Decrement(ref pending) == 0 && retired)
            {
                Dispose();
            }
        }
    }

    /// <summary>Takes no more requests: closed now if idle, else once its last request is answered.</summary>
    public void Retire()
    {
        retired = true;
        if (Pending == 0)
        {
            Dispose();
        }
    }

    private void Sweep()
    {
        if (Pending == 0)
        {
            return;
        }

        var now = Environment.TickCount64;
        foreach (var (_, waiter) in waiters)
        {
            if (waiter.Deadline <= now)
            {
                waiter.TrySetException(new TimeoutException($"{Node} did not answer within {waiter.Timeout.TotalSeconds:0.###} s."));
            }
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            var input = new FrameReader(stream);
            while (true)
            {
                var frame = await input.ReadAsync(options.MaxMessageSize + FrameWriter.IdSize).ConfigureAwait(false)
                    ?? throw new IOException($"{Node} closed the connection.");
                if (frame.Length < 1 + FrameWriter.IdSize)
                {
                    throw new InvalidDataException($"{Node} sent a frame without a request id.");
                }

                var id = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(1));
                if (waiters.TryGetValue(id, out var waiter))
                {
                    if ((MessageKind)frame[0] == waiter.Expected)
                    {
                        waiter.TrySetResult(frame[(1 + FrameWriter.IdSize)..]);
                    }
                    else
                    {
                        waiter.TrySetException(new InvalidDataException($"{Node} answered {(MessageKind)frame[0]} instead of {waiter.Expected}."));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Fail(Exception ex)
    {
        failure ??= ex;
        sweeper.Dispose();
        client.Dispose();
        foreach (var waiter in waiters.Values)
        {
            waiter.TrySetException(new IOException($"The connection to {Node} failed: {ex.Message}", ex));
        }
    }

    public void Dispose() => Fail(new ObjectDisposedException(nameof(MeshConnection), "The connection was closed."));
}
