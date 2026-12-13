using Mycelis.Mesh;

namespace Mycelis.Hosting;

/// <summary>What a product plugs into <see cref="MeshHost"/>.</summary>
public sealed class MeshHostOptions
{
    /// <summary>The product's hooks, plugged into the node.</summary>
    public MeshProduct? Product { get; init; }

    /// <summary>Creates the store of a collection; default <see cref="MemoryCollectionStore"/>.</summary>
    public Func<string, CollectionStore>? StoreFactory { get; init; }
}

/// <summary>
/// A mesh node as a web host: the node runs as a background service (TCP server and peer connections), the web part
/// serves the monitoring API and the dashboard (static files at <c>/</c>). Configuration: <c>appsettings.json</c>,
/// then the command line (<c>--Mesh:Port=6101</c>). Products run the same host with their hooks.
/// </summary>
public static class MeshHost
{
    public static async Task RunAsync(string[] args, MeshHostOptions? hostOptions = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        });

        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, MonitoringJsonContext.Default));

        // Host names in the configuration are converted to IP addresses once, at startup.
        var meshOptions = builder.Configuration.GetSection(MeshOptions.SectionName).Get<MeshOptions>() ?? new MeshOptions();
        var self = await NodeAddressResolver.ResolveAsync(meshOptions.Host, meshOptions.Port).ConfigureAwait(false);
        var inventory = await StaticNodeInventory.ResolveAsync(meshOptions.Nodes).ConfigureAwait(false);

        builder.Services.AddSingleton(meshOptions);
        builder.Services.AddSingleton<INodeInventory>(inventory);
        var dataDirectory = meshOptions.NodeDataDirectory(self, AppContext.BaseDirectory);
        builder.Services.AddSingleton(sp => new MeshNode(
            self,
            sp.GetRequiredService<INodeInventory>(),
            meshOptions,
            sp.GetRequiredService<ILogger<MeshNode>>(),
            storeFactory: hostOptions?.StoreFactory,
            storage: dataDirectory is null ? null : new JsonFileMeshStorage(dataDirectory),
            product: hostOptions?.Product));
        builder.Services.AddSingleton<ActiveMeshView>();
        builder.Services.AddHostedService<MeshService>();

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
        app.MapMonitoringApi();
        app.MapFallbackToFile("index.html", staticFiles);

        await app.RunAsync().ConfigureAwait(false);
    }
}
