using Mycelis.Config;
using Mycelis.Hosting;

// The configuration store's node; it is edited with the configuration application (mycelis-config-app).
await MeshHost.RunAsync(args, new MeshHostOptions
{
    Product = new ConfigProduct(),
    ProductName = "config",
});
