using System.Text.Json;
using System.Text.Json.Serialization;
using Mycelis.Mesh;

namespace Mycelis;

/// <summary>Read-only monitoring endpoints; the web API exposes nothing else.</summary>
internal static class MonitoringApi
{
    public static IEndpointRouteBuilder MapMonitoringApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");
        api.MapGet("/health", () => new HealthResponse("ok"));
        api.MapGet("/mesh", async (MeshNode mesh, ActiveMeshView activeView, CancellationToken cancellationToken) =>
            MeshStatusResponse.From(mesh, await activeView.ReadAsync(cancellationToken)));
        return app;
    }
}

internal sealed record HealthResponse(string Status);

internal sealed record MeshStatusResponse(
    string Self,
    int Rank,
    bool Active,
    string Role,
    string? Controller,
    long MetadataVersion,
    int NodeCount,
    int ConnectedPeers,
    int ActivePeers,
    int ConnectedClients,
    long MessagesSent,
    long MessagesReceived,
    string? ViewSource,
    NodeStatusResponse[] Nodes)
{
    /// <param name="view">
    /// When this node is inactive, the topology seen by an active peer: node states, roles and the controller come
    /// from it (<see cref="ViewSource"/>), since this node's own view is stale. Counters are always this node's.
    /// </param>
    public static MeshStatusResponse From(MeshNode mesh, MeshTopologySnapshot? view = null)
    {
        NodeStatusResponse[] nodes = [.. mesh.GetStatus().Select(NodeStatusResponse.From)];
        if (view is not null)
        {
            var seen = view.Nodes.ToDictionary(n => n.Address.ToString());
            nodes = [.. nodes.Select(n => seen.TryGetValue(n.Address, out var v)
                ? n with { State = v.State.ToString().ToLowerInvariant(), Role = v.Role?.ToDisplayName() }
                : n)];
        }

        return new MeshStatusResponse(
            mesh.Self.ToString(),
            mesh.Rank,
            mesh.IsActive,
            mesh.Role.ToDisplayName(),
            view is null ? mesh.Controller?.ToString() : view.Controller?.ToString(),
            mesh.Metadata.Version,
            nodes.Length,
            nodes.Count(n => n.IsConnected),
            nodes.Count(n => !n.IsSelf && n.State == "active"),
            mesh.ClientCount,
            nodes.Sum(n => n.MessagesSent),
            nodes.Sum(n => n.MessagesReceived),
            view?.Source.ToString(),
            nodes);
    }
}

internal sealed record NodeStatusResponse(
    string Address,
    int Rank,
    bool IsSelf,
    bool IsConnected,
    string Direction,
    string State,
    long? MetadataVersion,
    string? Role,
    long? MillisecondsSinceLastHeartbeat,
    long MessagesSent,
    long MessagesReceived,
    long BytesSent,
    long BytesReceived,
    long HeartbeatsSent,
    long HeartbeatsReceived)
{
    public static NodeStatusResponse From(NodeStatus status) => new(
        status.Address.ToString(),
        status.Rank,
        status.IsSelf,
        status.IsConnected,
        status.Direction.ToString().ToLowerInvariant(),
        status.State.ToString().ToLowerInvariant(),
        status.MetadataVersion,
        status.Role?.ToDisplayName(),
        (long?)status.SinceLastHeartbeat?.TotalMilliseconds,
        status.MessagesSent,
        status.MessagesReceived,
        status.BytesSent,
        status.BytesReceived,
        status.HeartbeatsSent,
        status.HeartbeatsReceived);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(MeshStatusResponse))]
internal sealed partial class MonitoringJsonContext : JsonSerializerContext;
