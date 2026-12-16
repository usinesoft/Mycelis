using System.Globalization;
using Mycelis.Cache;
using Mycelis.Hosting;

// --Cache:Keys=N: keys per item in every collection (default 3).
var keys = args.Select(a => a.Split('=', 2)).FirstOrDefault(a => a.Length == 2 && a[0].TrimStart('-') == "Cache:Keys") is { } option
    ? int.Parse(option[1], CultureInfo.InvariantCulture)
    : 3;
var product = new CacheProduct(keys);
await MeshHost.RunAsync(args, new MeshHostOptions { Product = product, StoreFactory = product.CreateStore });
