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
        api.MapGet("/mesh", (MeshNode mesh) => MeshStatusResponse.From(mesh));
        return app;
    }
}

internal sealed record HealthResponse(string Status);

internal sealed record MeshStatusResponse(
    string Self,
    int Rank,
    string Role,
    string? Controller,
    long MetadataVersion,
    int NodeCount,
    int ConnectedPeers,
    int ActivePeers,
    long MessagesSent,
    long MessagesReceived,
    NodeStatusResponse[] Nodes)
{
    public static MeshStatusResponse From(MeshNode mesh)
    {
        NodeStatusResponse[] nodes = [.. mesh.GetStatus().Select(NodeStatusResponse.From)];
        return new MeshStatusResponse(
            mesh.Self.ToString(),
            mesh.Rank,
            RoleName(mesh.Role),
            mesh.Controller?.ToString(),
            mesh.Metadata.Version,
            nodes.Length,
            nodes.Count(n => n.IsConnected),
            nodes.Count(n => !n.IsSelf && n.State == "active"),
            nodes.Sum(n => n.MessagesSent),
            nodes.Sum(n => n.MessagesReceived),
            nodes);
    }

    public static string RoleName(NodeRole role) => role switch
    {
        NodeRole.Controller => "controller",
        NodeRole.ControllerCandidate => "candidate",
        NodeRole.HomeAlone => "home-alone",
        _ => "slave",
    };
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
        status.Role is { } role ? MeshStatusResponse.RoleName(role) : null,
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
