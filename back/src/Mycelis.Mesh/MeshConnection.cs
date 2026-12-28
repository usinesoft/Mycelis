using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace Mycelis.Mesh;

/// <summary>
/// One client connection to one node, shared by any number of callers: each request carries an id, the node answers
/// with the same id, in any order, and a reader loop hands each answer to its caller. Requests are written as they come
/// (<see cref="FrameWriter"/>: several at once under load, at once alone). Used through a <see cref="NodeConnectionPool"/>.
/// </summary>
internal sealed class MeshConnection : IDisposable
{
    private readonly TcpClient client;
    private readonly Stream stream;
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

    /// <summary>
    /// Time the read loop spends resuming callers (<see cref="MeshClientOptions.InlineCompletions"/>) on one batch of
    /// answers; the rest of the batch resume on the thread pool, so a slow caller does not hold the others' answers long.
    /// </summary>
    internal static readonly TimeSpan InlineBatchTime = TimeSpan.FromMicroseconds(50);

    [ThreadStatic]
    private static MeshConnection? resuming;

    /// <summary>
    /// The connection whose answer is resuming the current caller on this thread, when that answer came together with
    /// others: its read loop holds the writer, so the requests their callers send now on it go out in one write. Null
    /// otherwise. The pool reuses it for the caller's next request to that node (<see cref="NodeConnectionPool.GetAsync"/>),
    /// and replica reads stay on its node (<see cref="MeshClient"/>), both while it is not busier than its peers.
    /// </summary>
    internal static MeshConnection? Resuming => resuming;

    /// <summary>
    /// A request in flight: completed by its answer, by the sweep at its deadline, by its caller's cancellation, or by
    /// a failure of the connection. Its continuation runs on the thread that completes it (<see cref="TrySetResult"/>:
    /// the read loop) or, through <see cref="Post"/>, on the thread pool (no allocation: it is its own work item).
    /// </summary>
    private sealed class Waiter(MessageKind expected, TimeSpan timeout) : TaskCompletionSource<byte[]>, IThreadPoolWorkItem
    {
        private byte[]? answer;
        private Exception? error;
        private CancellationToken canceled;

        public MessageKind Expected => expected;

        public TimeSpan Timeout => timeout;

        public long Deadline { get; } = Environment.TickCount64 + (long)Math.Min(timeout.TotalMilliseconds, long.MaxValue / 2);

        /// <summary>Completes it with <paramref name="result"/> on the thread pool.</summary>
        public void Post(byte[] result)
        {
            answer = result;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        /// <summary>Fails it on the thread pool (the caller's code never runs on the sweep, the canceller or a failing thread).</summary>
        public void Post(Exception exception)
        {
            if (!Task.IsCompleted)
            {
                error = exception;
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            }
        }

        /// <summary>Cancels it on the thread pool.</summary>
        public void PostCanceled(CancellationToken token)
        {
            canceled = token;
            Post(new OperationCanceledException(token));
        }

        void IThreadPoolWorkItem.Execute()
        {
            if (error is OperationCanceledException && canceled.IsCancellationRequested)
            {
                TrySetCanceled(canceled);
            }
            else if (error is { } failed)
            {
                TrySetException(failed);
            }
            else
            {
                TrySetResult(answer!);
            }
        }
    }

    private MeshConnection(NodeAddress node, TcpClient client, Stream stream, object generation, MeshClientOptions options)
    {
        Node = node;
        this.client = client;
        this.options = options;
        this.stream = stream;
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
        Stream? stream = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);
            await client.ConnectAsync(node.ToEndPoint(), timeout.Token).ConfigureAwait(false);
            stream = options.UseTls
                ? await MeshTls.ConnectAsClientAsync(client.GetStream(), node, timeout.Token).ConfigureAwait(false)
                : client.GetStream();
            await MessageFraming.WriteAsync(stream, Handshake.CreateClient(options.Token), timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            stream?.Dispose();
            client.Dispose();
            throw;
        }

        var connection = new MeshConnection(node, client, stream, generation, options);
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
    // Pooled: one per request, awaited once by its caller (the pool).
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<byte[]> ExchangeAsync(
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

            using (cancellationToken.UnsafeRegister(static (state, token) => ((Waiter)state!).PostCanceled(token), waiter))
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
                waiter.Post(new TimeoutException($"{Node} did not answer within {waiter.Timeout.TotalSeconds:0.###} s."));
            }
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            var input = new FrameReader(stream);
            var limit = options.MaxMessageSize + FrameWriter.IdSize;
            while (true)
            {
                var frame = await input.ReadTaggedAsync(limit).ConfigureAwait(false) ?? throw new IOException($"{Node} closed the connection.");
                if (frame.Kind == (byte)MessageKind.Refused)
                {
                    throw new IOException(System.Text.Encoding.UTF8.GetString(frame.Body)); // The node's reason; Fail names the node.
                }
                if (!options.InlineCompletions)
                {
                    Complete(frame, inline: false);
                    continue;
                }

                // The answers that came together resume their callers here, one after the other, with the writer held:
                // the requests they send meanwhile go out in one write, at the release.
                writer.Hold();
                var started = Stopwatch.GetTimestamp();
                try
                {
                    // The next frame is read before the current one resumes its caller: whether it came alone is known.
                    var more = input.TryReadTaggedBuffered(limit, out var next);
                    var together = more;
                    while (true)
                    {
                        Complete(frame, inline: Stopwatch.GetElapsedTime(started) < InlineBatchTime, together);
                        if (!more)
                        {
                            break;
                        }

                        frame = next;
                        more = input.TryReadTaggedBuffered(limit, out next);
                    }
                }
                finally
                {
                    await writer.ReleaseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Complete((byte Kind, uint Id, byte[] Body) frame, bool inline, bool together = false)
    {
        if (!waiters.TryGetValue(frame.Id, out var waiter))
        {
            return; // Timed out or cancelled: a late answer is dropped.
        }

        if ((MessageKind)frame.Kind == MessageKind.Forbidden)
        {
            // Body: flags (bit 0: the node does not know the access list yet), then the reason in UTF-8.
            var body = frame.Body;
            var notKnownYet = body.Length > 0 && (body[0] & 1) != 0;
            var reason = body.Length > 0 ? System.Text.Encoding.UTF8.GetString(body, 1, body.Length - 1) : "";
            waiter.Post(new MeshAccessDeniedException($"{Node} refused: {reason}", notKnownYet));
        }
        else if ((MessageKind)frame.Kind != waiter.Expected)
        {
            waiter.Post(new InvalidDataException($"{Node} answered {(MessageKind)frame.Kind} instead of {waiter.Expected}."));
        }
        else if (inline)
        {
            var previous = resuming;
            resuming = together ? this : null;
            try
            {
                waiter.TrySetResult(frame.Body);
            }
            finally
            {
                resuming = previous;
            }
        }
        else
        {
            waiter.Post(frame.Body);
        }
    }

    private void Fail(Exception ex)
    {
        failure ??= ex;
        sweeper.Dispose();
        stream.Dispose();
        client.Dispose();
        foreach (var waiter in waiters.Values)
        {
            waiter.Post(new IOException($"The connection to {Node} failed: {ex.Message}", ex));
        }
    }

    public void Dispose() => Fail(new ObjectDisposedException(nameof(MeshConnection), "The connection was closed."));
}
