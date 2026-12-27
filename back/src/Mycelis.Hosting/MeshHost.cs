using System.Text.Json.Serialization.Metadata;
using Mycelis.Mesh;

namespace Mycelis.Hosting;

/// <summary>What a product plugs into <see cref="MeshHost"/>.</summary>
public sealed class MeshHostOptions
{
    /// <summary>The product's hooks, plugged into the node.</summary>
    public MeshProduct? Product { get; init; }

    /// <summary>
    /// Creates the store of a collection from its name and settings (<see cref="MeshMetadata.SettingsOf"/>, as the
    /// product prepared them); default <see cref="MemoryCollectionStore"/>.
    /// </summary>
    public Func<string, string?, CollectionStore>? StoreFactory { get; init; }

    /// <summary>
    /// Creates the node's storage in its data directory (<c>Mesh:DataDirectory</c>, one folder per node); default
    /// <see cref="JsonFileMeshStorage"/>. Not called without a data directory: the node then keeps everything in memory.
    /// </summary>
    public Func<string, MeshStorage>? StorageFactory { get; init; }

    /// <summary>
    /// The product's name, given to the dashboard in <c>/api/mesh</c> (<c>product</c>), which adds its own tab for the
    /// products it knows (<c>config</c>). Null for the plain mesh.
    /// </summary>
    public string? ProductName { get; init; }

    /// <summary>
    /// Maps the product's own HTTP endpoints, after the monitoring API (by convention under <c>/api/&lt;product&gt;</c>).
    /// They may ask for the <see cref="MeshNode"/> and for an <see cref="IMeshClient"/> connected to this node (then its
    /// peers), which routes requests to the controller and the masters as any client, with TLS when the mesh uses it.
    /// </summary>
    public Action<IEndpointRouteBuilder>? MapApi { get; init; }

    /// <summary>Source-generated JSON metadata for the types the product's endpoints read and write (Native AOT).</summary>
    public IJsonTypeInfoResolver? JsonTypeInfoResolver { get; init; }
}

/// <summary>What a product can read before it plugs into <see cref="MeshHost"/>: its own settings, among others.</summary>
/// <param name="Configuration">The host's configuration: <c>appsettings.json</c>, then environment variables, then the command line.</param>
/// <param name="Self">The node's own address, resolved.</param>
/// <param name="DataDirectory">
/// The node's own data directory (<c>Mesh:DataDirectory</c>, one folder per node), where its storage keeps metadata and
/// collections; a product may keep its own files in a sub-folder. Null when the node keeps everything in memory.
/// </param>
public sealed record MeshHostContext(IConfiguration Configuration, NodeAddress Self, string? DataDirectory);

/// <summary>
/// A mesh node as a web host: the node runs as a background service (TCP server and peer connections), the web part
/// serves the monitoring API and the dashboard (static files at <c>/</c>). Configuration: <c>appsettings.json</c>,
/// then the command line (<c>--Mesh:Port=6101</c>). Products run the same host with their hooks.
/// </summary>
public static class MeshHost
{
    public static Task RunAsync(string[] args, MeshHostOptions? hostOptions = null) => RunAsync(args, _ => hostOptions ?? new MeshHostOptions());

    /// <summary>
    /// As <see cref="RunAsync(string[], MeshHostOptions?)"/>, with the product's hooks made from the host's configuration
    /// (e.g. its own section, <c>--Cache:Keys=4</c>), once it is read and before the node is built.
    /// </summary>
    public static async Task RunAsync(string[] args, Func<MeshHostContext, MeshHostOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(configure);

        // Before any socket: on Linux, socket continuations run on the polling thread (no thread-pool hop per receive).
        // DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=0 turns it off.
        SocketTuning.EnableInlineCompletions();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        });


        // Host names in the configuration are converted to IP addresses once, at startup.
        var meshOptions = builder.Configuration.GetSection(MeshOptions.SectionName).Get<MeshOptions>() ?? new MeshOptions();
        var self = await NodeAddressResolver.ResolveAsync(meshOptions.Host, meshOptions.Port).ConfigureAwait(false);
        var inventory = await StaticNodeInventory.ResolveAsync(meshOptions.Nodes).ConfigureAwait(false);
        var dataDirectory = meshOptions.NodeDataDirectory(self, AppContext.BaseDirectory);
        var hostOptions = configure(new MeshHostContext(builder.Configuration, self, dataDirectory));

        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, MonitoringJsonContext.Default);
            if (hostOptions.JsonTypeInfoResolver is { } productTypes)
            {
                o.SerializerOptions.TypeInfoResolverChain.Insert(1, productTypes);
            }
        });

        builder.Services.AddSingleton(meshOptions);
        builder.Services.AddSingleton<INodeInventory>(inventory);
        builder.Services.AddSingleton(sp => new MeshNode(
            self,
            sp.GetRequiredService<INodeInventory>(),
            meshOptions,
            sp.GetRequiredService<ILogger<MeshNode>>(),
            storeFactory: hostOptions.StoreFactory,
            storage: dataDirectory is null ? null : (hostOptions.StorageFactory ?? (d => new JsonFileMeshStorage(d)))(dataDirectory),
            product: hostOptions.Product));
        builder.Services.AddSingleton<ActiveMeshView>();
        builder.Services.AddSingleton<IMeshClient>(sp => NodeClient(sp.GetRequiredService<MeshNode>(), sp.GetRequiredService<ILogger<MeshClient>>()));
        builder.Services.AddHostedService<MeshService>();
        builder.Services.AddSingleton<GcMonitor>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<GcMonitor>());

        var app = builder.Build();

        // index.html names the current hashed bundles: browsers must check it on every load, or after a rebuild they keep
        // running the old dashboard against the new API. The hashed bundles themselves can be cached.
        var staticFiles = new StaticFileOptions
        {
            OnPrepareResponse = context =>
            {
                if (context.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    context.Context.Response.Headers.CacheControl = "no-cache";
                }
            },
        };

        app.UseDefaultFiles();
        app.UseStaticFiles(staticFiles);
        app.MapMonitoringApi(hostOptions.ProductName);
        hostOptions.MapApi?.Invoke(app);
        app.MapFallbackToFile("index.html", staticFiles);

        await app.RunAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A client of this node first, then of its peers, for the product's endpoints: it reaches the controller and the
    /// masters as any client (the node answers what it can and routes the rest), with TLS when the mesh uses it.
    /// </summary>
    internal static MeshClient NodeClient(MeshNode node, ILogger<MeshClient>? logger = null) =>
        new([node.Self, .. node.Topology.Peers], new MeshClientOptions { UseTls = node.UsesTls }, logger);
}
