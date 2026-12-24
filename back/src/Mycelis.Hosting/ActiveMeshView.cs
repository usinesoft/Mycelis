using Mycelis.Mesh;

namespace Mycelis.Hosting;

/// <summary>
/// Gives an inactive node's dashboard a current view of the mesh. An inactive node hears from no peer, so its own view
/// of the others is stale. This reads the topology from an active peer instead, as a <see cref="MeshClient"/> over the
/// peers' mesh ports, which switches away from inactive peers by itself.
/// </summary>
internal sealed class ActiveMeshView(MeshNode mesh, ILogger<MeshClient> clientLogger) : IAsyncDisposable
{
    // Short timeouts: the dashboard polls every 2 s. One request at a time, and the polling replaces the watchdog.
    // TLS as the node: a mesh that uses it refuses clients without.
    private MeshClientOptions ClientOptions => new()
    {
        ConnectTimeout = TimeSpan.FromMilliseconds(500),
        RequestTimeout = TimeSpan.FromSeconds(1),
        PoolSize = 1,
        HealthCheckInterval = TimeSpan.Zero,
        UseTls = mesh.UsesTls,
    };

    private readonly SemaphoreSlim gate = new(1, 1);
    private MeshClient? client;
    private IReadOnlyList<NodeAddress> peers = [];

    /// <summary>The topology as seen by an active peer, or null if this node is active or no peer is.</summary>
    public async Task<MeshTopologySnapshot?> ReadAsync(CancellationToken cancellationToken)
    {
        if (mesh.IsActive)
        {
            return null;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            NodeAddress[] current = [.. mesh.Topology.Peers];
            if (client is null || !peers.SequenceEqual(current))
            {
                if (client is not null)
                {
                    await client.DisposeAsync();
                }

                peers = current;
                client = current.Length == 0 ? null : new MeshClient(current, ClientOptions, clientLogger);
            }

            if (client is null)
            {
                return null;
            }

            var topology = await client.GetTopologyAsync(cancellationToken);
            return topology.SourceIsActive ? topology : null;
        }
        catch (MeshClientException)
        {
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (client is not null)
        {
            await client.DisposeAsync();
        }
    }
}
