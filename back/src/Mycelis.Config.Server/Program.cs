using Mycelis.Config;
using Mycelis.Hosting;

await MeshHost.RunAsync(args, new MeshHostOptions { Product = new ConfigProduct() });
