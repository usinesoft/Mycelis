using Mycelis;
using Mycelis.Mesh;

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, MonitoringJsonContext.Default));

// Host names in the configuration are converted to IP addresses once, at startup.
var meshOptions = builder.Configuration.GetSection(MeshOptions.SectionName).Get<MeshOptions>() ?? new MeshOptions();
var self = await NodeAddressResolver.ResolveAsync(meshOptions.Host, meshOptions.Port);
var inventory = await StaticNodeInventory.ResolveAsync(meshOptions.Nodes);

builder.Services.AddSingleton(meshOptions);
builder.Services.AddSingleton<INodeInventory>(inventory);
var dataDirectory = meshOptions.NodeDataDirectory(self, AppContext.BaseDirectory);
builder.Services.AddSingleton(sp => new MeshNode(
    self,
    sp.GetRequiredService<INodeInventory>(),
    meshOptions,
    sp.GetRequiredService<ILogger<MeshNode>>(),
    storage: dataDirectory is null ? null : new JsonFileMeshStorage(dataDirectory)));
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

await app.RunAsync();
