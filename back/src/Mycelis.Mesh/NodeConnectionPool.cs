using System.Collections.Concurrent;

namespace Mycelis.Mesh;

/// <summary>A node can not be used now: it is down, or went down while the caller waited for a connection.</summary>
internal sealed class NodeUnavailableException(NodeAddress node, string reason, Exception? innerException = null)
    : Exception($"{node}: {reason}", innerException)
{
    public NodeAddress Node { get; } = node;
}

/// <summary>
/// The client connections to one node. At most <see cref="MeshClientOptions.PoolSize"/> are in use at once: a caller
/// beyond that waits for one to come back. Connections are opened on demand and kept for the next caller.
/// <list type="bullet">
/// <item>A connection failure marks the node <b>down</b>: its idle connections are closed, callers waiting for one
/// fail at once, and connections still in use are closed when they come back. Callers then use another node.</item>
/// <item>A connection that may hold unread data (timeout, cancellation) is <b>discarded</b>: closed, without marking
/// the node down.</item>
/// <item>A down node comes back through <see cref="TryRecoverAsync"/>, called by the client's watchdog, or by a
/// request when no other node can be used.</item>
/// </list>
/// </summary>
internal sealed class NodeConnectionPool : IDisposable
{
    private readonly MeshClientOptions options;
    private readonly SemaphoreSlim permits;
    private readonly SemaphoreSlim recovery = new(1, 1);
    private readonly Lock sync = new();
    private Generation current = new();
    private volatile bool down;
    private volatile bool disposed;
    private long lastFailedRecovery;

    /// <summary>
    /// The connections opened since the node was last marked up. Marking it down replaces it: waiters on the old one
    /// are released, and its connections are recognized and closed when they come back.
    /// </summary>
    private sealed class Generation
    {
        public CancellationTokenSource Down { get; } = new();

        public ConcurrentQueue<MeshConnection> Idle { get; } = new();
    }

    public NodeConnectionPool(NodeAddress node, MeshClientOptions options)
    {
        Node = node;
        this.options = options;
        permits = new SemaphoreSlim(options.PoolSize, options.PoolSize);
    }

    public NodeAddress Node { get; }

    /// <summary>A connection to the node failed, and it has not been reached since.</summary>
    public bool IsDown => down;

    /// <summary>
    /// Whether the node reported itself active in the last topology it sent this client; null if it never did. An
    /// inactive node still answers, but sees no controller and has a stale view of the mesh.
    /// </summary>
    public bool? IsActive { get; set; }

    /// <summary>Why the node was last marked down, or could not be reached again.</summary>
    public string? LastError { get; private set; }

    /// <summary>Connections waiting for a caller.</summary>
    public int IdleCount => Volatile.Read(ref current).Idle.Count;

    /// <summary>Connections given to callers and not returned yet.</summary>
    public int InUseCount => options.PoolSize - permits.CurrentCount;

    /// <summary>
    /// A connection to the node: an idle one, or a new one if fewer than <see cref="MeshClientOptions.PoolSize"/> are
    /// open, otherwise the first to come back. Give it back with <see cref="Return"/> or <see cref="Discard"/>.
    /// </summary>
    /// <exception cref="NodeUnavailableException">The node is down, or could not be reached.</exception>
    public async Task<MeshConnection> GetAsync(CancellationToken cancellationToken)
    {
        var generation = Volatile.Read(ref current);
        if (down || disposed)
        {
            throw Unavailable();
        }

        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, generation.Down.Token))
        {
            try
            {
                await permits.WaitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw Unavailable(); // Marked down while waiting.
            }
        }

        if (down || disposed || generation != Volatile.Read(ref current))
        {
            permits.Release();
            throw Unavailable();
        }

        if (generation.Idle.TryDequeue(out var idle))
        {
            return idle;
        }

        try
        {
            return await MeshConnection.OpenAsync(Node, generation, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (WireFormat.IsConnectionError(ex) && !cancellationToken.IsCancellationRequested)
        {
            permits.Release();
            MarkDown(generation, ex.Message);
            throw new NodeUnavailableException(Node, ex.Message, ex);
        }
        catch
        {
            permits.Release();
            throw;
        }
    }

    /// <summary>Takes an idle connection without waiting or opening one (the watchdog uses it), or returns null.</summary>
    public MeshConnection? TryGetIdle()
    {
        if (down || disposed || !permits.Wait(0))
        {
            return null;
        }

        if (Volatile.Read(ref current).Idle.TryDequeue(out var idle))
        {
            return idle;
        }

        permits.Release();
        return null;
    }

    /// <summary>Gives back a connection after a complete exchange: kept for the next caller, unless the node was marked down meanwhile.</summary>
    public void Return(MeshConnection connection)
    {
        var generation = Volatile.Read(ref current);
        if (!down && !disposed && connection.Generation == generation)
        {
            generation.Idle.Enqueue(connection);
        }
        else
        {
            connection.Dispose();
        }

        permits.Release();
    }

    /// <summary>Closes a connection that may hold unread data, without marking the node down.</summary>
    public void Discard(MeshConnection connection)
    {
        connection.Dispose();
        permits.Release();
    }

    /// <summary>Closes a connection that failed and marks the node down.</summary>
    public void Fail(MeshConnection connection, string reason)
    {
        connection.Dispose();
        permits.Release();
        MarkDown((Generation)connection.Generation, reason);
    }

    private void MarkDown(Generation generation, string reason)
    {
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
        }

        generation.Down.Cancel();
        while (generation.Idle.TryDequeue(out var idle))
        {
            idle.Dispose();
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

            generation.Idle.Enqueue(probe);
            down = false;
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
        Generation generation;
        lock (sync)
        {
            generation = current;
            current = new Generation();
        }

        generation.Down.Cancel();
        while (generation.Idle.TryDequeue(out var idle))
        {
            idle.Dispose();
        }
    }

    private NodeUnavailableException Unavailable() =>
        new(Node, disposed ? "the client is disposed." : $"down ({LastError ?? "unreachable"}).");
}
