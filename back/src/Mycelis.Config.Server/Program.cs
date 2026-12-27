using Mycelis.Config;
using Mycelis.Config.Server;
using Mycelis.Hosting;

await MeshHost.RunAsync(args, new MeshHostOptions
{
    Product = new ConfigProduct(),
    ProductName = ConfigApi.ProductName,
    MapApi = app => app.MapConfigApi(),
    JsonTypeInfoResolver = ConfigApiJsonContext.Default,
});
