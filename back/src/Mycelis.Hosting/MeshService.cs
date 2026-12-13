using Mycelis.Mesh;

namespace Mycelis.Hosting;

/// <summary>Runs the mesh node (TCP server and client pool) for the lifetime of the host.</summary>
internal sealed class MeshService(MeshNode mesh) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => mesh.RunAsync(stoppingToken);
}
