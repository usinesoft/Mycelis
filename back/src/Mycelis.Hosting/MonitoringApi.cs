using System.Text.Json;
using System.Text.Json.Serialization;
using Mycelis.Mesh;

namespace Mycelis.Hosting;

/// <summary>Read-only monitoring endpoints; the web API exposes nothing else.</summary>
internal static class MonitoringApi
{
    /// <param name="product">The product the node runs (<see cref="MeshHostOptions.ProductName"/>), for the dashboard.</param>
    public static IEndpointRouteBuilder MapMonitoringApi(this IEndpointRouteBuilder app, string? product = null)
    {
        var api = app.MapGroup("/api");
        api.MapGet("/health", () => new HealthResponse("ok"));
        api.MapGet("/runtime", (GcMonitor gc) => GcMonitor.Describe(gc.Read()));
        api.MapGet("/mesh", async (MeshNode mesh, ActiveMeshView activeView, CancellationToken cancellationToken) =>
        {
            // Both reads go to the peers; the dashboard polls every 2 s, so they get 1 s at most.
            var view = activeView.ReadAsync(cancellationToken);
            var content = mesh.ReadAllContentAsync(TimeSpan.FromSeconds(1), cancellationToken);
            return MeshStatusResponse.From(mesh, await view, await content) with { Product = product };
        });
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
    CollectionResponse[] Collections,
    int NodeCount,
    int ConnectedPeers,
    int ActivePeers,
    int ConnectedClients,
    long MessagesSent,
    long MessagesReceived,
    string? ViewSource,
    NodeStatusResponse[] Nodes)
{
    /// <summary>The product the node runs (<see cref="MeshHostOptions.ProductName"/>), null for the plain mesh.</summary>
    public string? Product { get; init; }

    /// <param name="view">
    /// When this node is inactive, the topology seen by an active peer: node states, roles and the controller come
    /// from it (<see cref="ViewSource"/>), since this node's own view is stale. Counters are always this node's.
    /// </param>
    /// <param name="content">Each node's own metadata and data status, read from it (null when it did not answer).</param>
    public static MeshStatusResponse From(
        MeshNode mesh, MeshTopologySnapshot? view = null, IReadOnlyDictionary<NodeAddress, NodeContent?>? content = null)
    {
        NodeStatusResponse[] nodes = [.. mesh.GetStatus().Select(status =>
        {
            NodeContent? read = null;
            content?.TryGetValue(status.Address, out read);
            return NodeStatusResponse.From(status, read);
        })];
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
            CollectionResponse.From(mesh.Metadata, mesh.DataStatus),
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
    CollectionResponse[]? Collections,
    string? Role,
    string? Datacenter,
    string? Rack,
    bool OutboundOnly,
    long? MillisecondsSinceLastHeartbeat,
    long MessagesSent,
    long MessagesReceived,
    long BytesSent,
    long BytesReceived,
    long HeartbeatsSent,
    long HeartbeatsReceived)
{
    /// <param name="content">
    /// The node's metadata and data status as read from it. Without it, the version is the one of its last heartbeat
    /// and the collections are unknown (null).
    /// </param>
    public static NodeStatusResponse From(NodeStatus status, NodeContent? content = null) => new(
        status.Address.ToString(),
        status.Rank,
        status.IsSelf,
        status.IsConnected,
        status.Direction.ToString().ToLowerInvariant(),
        status.State.ToString().ToLowerInvariant(),
        content?.Metadata.Version ?? status.MetadataVersion,
        content is null ? null : CollectionResponse.From(content.Metadata, content.Data),
        status.Role?.ToDisplayName(),
        status.Location?.Datacenter,
        status.Location?.Rack,
        status.IsOutboundOnly,
        (long?)status.SinceLastHeartbeat?.TotalMilliseconds,
        status.MessagesSent,
        status.MessagesReceived,
        status.BytesSent,
        status.BytesReceived,
        status.HeartbeatsSent,
        status.HeartbeatsReceived);
}

/// <summary>
/// A collection as one node has it: its master and settings (from the node's metadata), and the version and item count
/// of the node's copy of its data (null when the node has no store for it yet).
/// </summary>
internal sealed record CollectionResponse(string Name, string? Master, long? DataVersion, int? ItemCount, string? Settings)
{
    public static CollectionResponse[] From(MeshMetadata metadata, IReadOnlyList<CollectionDataStatus> data)
    {
        var byName = data.ToDictionary(d => d.Name, StringComparer.Ordinal);
        return [.. metadata.Collections.Select(name =>
        {
            var status = byName.GetValueOrDefault(name);
            return new CollectionResponse(name, metadata.MasterOf(name)?.ToString(), status?.Version, status?.Count, metadata.SettingsOf(name));
        })];
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(MeshStatusResponse))]
[JsonSerializable(typeof(RuntimeResponse))]
internal sealed partial class MonitoringJsonContext : JsonSerializerContext;
