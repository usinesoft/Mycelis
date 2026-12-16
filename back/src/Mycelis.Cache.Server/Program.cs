using Mycelis.Cache;
using Mycelis.Hosting;
using Mycelis.Mesh;

await MeshHost.RunAsync(args, context =>
{
    var options = context.Configuration.GetSection(CacheOptions.SectionName).Get<CacheOptions>() ?? new CacheOptions();
    // Values in memory-mapped files under the node's folder (in memory without one); the node's storage keeps the
    // metadata and each collection's lineage.
    var product = new CacheProduct(
        options.Keys, context.DataDirectory is { } data ? Path.Combine(data, "cache") : null, options.FlushToDisk);
    return new MeshHostOptions
    {
        Product = product,
        StoreFactory = product.CreateStore,
        StorageFactory = directory => new LogFileMeshStorage(directory, options.FlushToDisk),
    };
});
