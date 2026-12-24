using System.Runtime.CompilerServices;

namespace Mycelis.Mesh;

/// <summary>A node can not be used now: it is down, or went down while the caller waited for a connection.</summary>
internal sealed class NodeUnavailableException(NodeAddress node, string reason, Exception? innerException = null)
    : Exception($"{node}: {reason}", innerException)
{
    public NodeAddress Node { get; } = node;
}

/// <summary>
/// The client connections to one node, shared by all callers: each <see cref="MeshConnection"/> carries any number of
/// requests at once. A request takes the connection with the fewest requests in flight; a new one is opened while every
/// open connection is busy and fewer than <see cref="MeshClientOptions.PoolSize"/> exist.
/// <list type="bullet">
/// <item>A connection failure marks the node <b>down</b>: requests to it fail at once, idle connections are closed,
/// and busy ones once their requests are answered. Callers then use another node.</item>
/// <item>A timeout or a cancellation abandons one request only; the connection is kept.</item>
/// <item>A down node comes back through <see cref="TryRecoverAsync"/>, called by the client's watchdog, or by a
/// request when no other node can be used.</item>
/// </list>
/// </summary>
internal sealed class NodeConnectionPool : IDisposable
{
    private readonly MeshClientOptions options;
    private readonly SemaphoreSlim recovery = new(1, 1);
    private readonly Lock sync = new();
    private Generation current = new();
    private volatile bool down;
    private volatile bool disposed;
    private long lastFailedRecovery;
    private int inFlight;

    /// <summary>
    /// The connections opened since the node was last marked up. Marking it down replaces it, and retires its connections.
    /// </summary>
    private sealed class Generation
    {
        /// <summary>Open connections (under <see cref="sync"/>).</summary>
        public List<MeshConnection> Connections { get; } = [];

        /// <summary>Connections being opened (under <see cref="sync"/>).</summary>
        public List<Task<MeshConnection>> Opening { get; } = [];
    }

    public NodeConnectionPool(NodeAddress node, MeshClientOptions options)
    {
        Node = node;
        this.options = options;
    }

    public NodeAddress Node { get; }

    /// <summary>A connection to the node failed, and it has not been reached since.</summary>
    public bool IsDown => down;

    /// <summary>
    /// Whether the node reported itself active in the last topology it sent this client; null if it never did. An
    /// inactive node still answers, but sees no controller and has a stale view of the mesh.
    /// </summary>
    public bool? IsActive { get; set; }

    /// <summary>Requests sent through <see cref="ExchangeAsync"/> and not answered yet (cheap to read).</summary>
    public int InFlight => Volatile.Read(ref inFlight);

    /// <summary>Why the node was last marked down, or could not be reached again.</summary>
    public string? LastError { get; private set; }

    /// <summary>Connections open and usable.</summary>
    public int ConnectionCount
    {
        get
        {
            lock (sync)
            {
                return current.Connections.Count(c => !c.IsBroken);
            }
        }
    }

    /// <summary>Requests in flight on the open connections.</summary>
    public int PendingCount
    {
        get
        {
            lock (sync)
            {
                return current.Connections.Sum(c => c.Pending);
            }
        }
    }

    /// <summary>
    /// Sends one request to the node and returns the body of its answer (see <see cref="MeshConnection.ExchangeAsync"/>).
    /// </summary>
    /// <exception cref="NodeUnavailableException">The node is down, could not be reached, or the connection failed
    /// (the node is then marked down).</exception>
    /// <exception cref="TimeoutException">No answer within <paramref name="timeout"/>; the node is not marked down.</exception>
    /// <remarks>Await it once (its state machine is pooled).</remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<byte[]> ExchangeAsync(
        MessageKind request, ReadOnlyMemory<byte> body, MessageKind expected, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref inFlight);
        try
        {
            var connection = await GetAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await connection.ExchangeAsync(request, body, expected, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (WireFormat.IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
            {
                MarkDown((Generation)connection.Generation, ex.Message);
                throw new NodeUnavailableException(Node, ex.Message, ex);
            }
        }
        finally
        {
            Interlocked.Decrement(ref inFlight);
        }
    }

    /// <summary>
    /// The connection for the next request: the one whose answer resumed the caller together with others
    /// (<see cref="MeshConnection.Resuming"/>) unless it is busier than the average plus one, else an idle one, else
    /// a new one while fewer than <see cref="MeshClientOptions.PoolSize"/> exist, else the least busy.
    /// </summary>
    /// <exception cref="NodeUnavailableException">The node is down, or could not be reached.</exception>
    public ValueTask<MeshConnection> GetAsync(CancellationToken cancellationToken)
    {
        // Not async when a connection is there (every request but the first ones): no task to allocate.
        Task<MeshConnection> opening;
        lock (sync)
        {
            if (down || disposed)
            {
                return ValueTask.FromException<MeshConnection>(Unavailable());
            }

            var generation = current;
            generation.Connections.RemoveAll(static c => c.IsBroken);
            MeshConnection? best = null;
            var resumed = MeshConnection.Resuming;
            var mine = false;
            var total = 0;
            foreach (var connection in generation.Connections)
            {
                total += connection.Pending;
                mine |= connection == resumed;
                if (best is null || connection.Pending < best.Pending)
                {
                    best = connection;
                }
            }

            // The connection whose answer resumed this caller with others: the request joins their write, unless it is
            // busier than the average connection plus one (callers would gather on the busiest connections).
            var count = generation.Connections.Count;
            if (mine && resumed!.Pending <= (total + count - 1) / count + 1)
            {
                return ValueTask.FromResult(resumed);
            }

            var full = generation.Connections.Count + generation.Opening.Count >= options.PoolSize;
            if (best is not null && (best.Pending == 0 || full))
            {
                return ValueTask.FromResult(best);
            }

            if (!full)
            {
                opening = Open(generation);
            }
            else
            {
                opening = generation.Opening[0]; // All being opened: wait for the first.
            }
        }

        return WaitOpenAsync(opening, cancellationToken);
    }

    private async ValueTask<MeshConnection> WaitOpenAsync(Task<MeshConnection> opening, CancellationToken cancellationToken)
    {
        try
        {
            return await opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (WireFormat.IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
        {
            throw ex as NodeUnavailableException ?? new NodeUnavailableException(Node, ex.Message, ex);
        }
    }

    /// <summary>Whether a connection is open (the watchdog checks a node only through one).</summary>
    public bool HasConnection
    {
        get
        {
            lock (sync)
            {
                return !down && current.Connections.Count > 0;
            }
        }
    }

    /// <summary>
    /// Opens a connection for the generation (under <see cref="sync"/>), shared by the callers that wait for it; a
    /// failure marks the node down. Listed in <see cref="Generation.Opening"/> before it starts, since it may finish
    /// at once (a loopback connect can) and must then leave the list.
    /// </summary>
    private Task<MeshConnection> Open(Generation generation)
    {
        var opened = new TaskCompletionSource<MeshConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        generation.Opening.Add(opened.Task);
        _ = OpenCoreAsync();
        return opened.Task;

        async Task OpenCoreAsync()
        {
            try
            {
                var connection = await MeshConnection.OpenAsync(Node, generation, options, CancellationToken.None).ConfigureAwait(false);
                bool kept;
                lock (sync)
                {
                    generation.Opening.Remove(opened.Task);
                    kept = !disposed && generation == current;
                    if (kept)
                    {
                        generation.Connections.Add(connection);
                    }
                }

                if (kept)
                {
                    opened.SetResult(connection);
                }
                else
                {
                    connection.Dispose();
                    opened.SetException(Unavailable());
                }
            }
            catch (Exception ex)
            {
                lock (sync)
                {
                    generation.Opening.Remove(opened.Task);
                }

                if (WireFormat.IsConnectionError(ex))
                {
                    MarkDown(generation, ex.Message);
                    opened.SetException(new NodeUnavailableException(Node, ex.Message, ex));
                }
                else
                {
                    opened.SetException(ex);
                }
            }
        }
    }

    /// <summary>Closes a connection and marks the node down (tests use it to simulate a failure).</summary>
    internal void Fail(MeshConnection connection, string reason)
    {
        connection.Dispose();
        MarkDown((Generation)connection.Generation, reason);
    }

    private void MarkDown(Generation generation, string reason)
    {
        MeshConnection[] connections;
        lock (sync)
        {
            if (generation != current || down)
            {
                return; // Already handled: a connection of an older generation.
            }

            down = true;
            LastError = reason;
            IsActive = null;
            current = new Generation();
            connections = [.. generation.Connections];
        }

        foreach (var connection in connections)
        {
            connection.Retire();
        }
    }

    /// <summary>
    /// Tries to reach a down node again: opens a connection, kept for the next caller. A failed attempt is not repeated
    /// within <see cref="MeshClientOptions.HealthCheckInterval"/> unless <paramref name="force"/> is set, so that many
    /// callers do not each wait for the connect timeout.
    /// </summary>
    /// <returns>Whether the node is up.</returns>
    public async Task<bool> TryRecoverAsync(bool force, CancellationToken cancellationToken)
    {
        if (!down)
        {
            return true;
        }

        await recovery.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!down || disposed)
            {
                return !down;
            }

            var since = TimeSpan.FromTicks(Environment.TickCount64 * TimeSpan.TicksPerMillisecond - Interlocked.Read(ref lastFailedRecovery));
            if (!force && since < options.HealthCheckInterval)
            {
                return false;
            }

            var generation = Volatile.Read(ref current);
            MeshConnection probe;
            try
            {
                probe = await MeshConnection.OpenAsync(Node, generation, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (WireFormat.IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
            {
                LastError = ex.Message;
                Interlocked.Exchange(ref lastFailedRecovery, Environment.TickCount64 * TimeSpan.TicksPerMillisecond);
                return false;
            }

            lock (sync)
            {
                generation.Connections.Add(probe);
                down = false;
            }

            return true;
        }
        finally
        {
            recovery.Release();
        }
    }

    public void Dispose()
    {
        disposed = true;
        MeshConnection[] connections;
        lock (sync)
        {
            connections = [.. current.Connections];
            current = new Generation();
        }

        foreach (var connection in connections)
        {
            connection.Dispose();
        }
    }

    private NodeUnavailableException Unavailable() =>
        new(Node, disposed ? "the client is disposed." : $"down ({LastError ?? "unreachable"}).");
}
