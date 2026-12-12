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
builder.Services.AddSingleton(sp => new MeshNode(
    self,
    sp.GetRequiredService<INodeInventory>(),
    meshOptions,
    sp.GetRequiredService<ILogger<MeshNode>>()));
builder.Services.AddSingleton<ActiveMeshView>();
builder.Services.AddHostedService<MeshService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapMonitoringApi();
app.MapFallbackToFile("index.html");

await app.RunAsync();
