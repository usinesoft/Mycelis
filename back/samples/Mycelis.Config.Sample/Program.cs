// A console application configured from the Mycelis configuration store.
//
// 1. Start a configuration store:  ./scripts/run-mesh.ps1 -Config
// 2. Import the documents:          mycelis-config localhost:6100
//                                    > import common documents/common.json
//                                    > import sample documents/sample.json
// 3. Run this sample, then change a value (> set common Environment staging): the sample prints the new values.
//
// Any collections can be read instead: --Mycelis:Collections:0=common --Mycelis:Collections:1=appsettings

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

// Local sources first: they say where the store is and what to read.
var local = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true)
    .AddEnvironmentVariables("SAMPLE_")
    .AddCommandLine(args)
    .Build();

// Then the store, over the local sources (a later source wins). Disposing the root stops the reload timer.
var configuration = new ConfigurationBuilder()
    .AddConfiguration(local)
    .AddMycelis(local.GetSection("Mycelis"), options => options.OnLoadError = error => Console.Error.WriteLine($"[mycelis] {error.Message}"))
    .Build();

Print(configuration);
using var changes = ChangeToken.OnChange(configuration.GetReloadToken, () =>
{
    Console.WriteLine("-- configuration changed --");
    Print(configuration);
});

Console.WriteLine("Watching for changes; Ctrl+C to stop.");
var stop = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.TrySetResult();
};
await stop.Task;
(configuration as IDisposable)?.Dispose();

static void Print(IConfigurationRoot configuration)
{
    // Only the keys the store gives (the configuration also holds the local sources).
    var store = configuration.Providers.OfType<Mycelis.Extensions.Configuration.MycelisConfigurationProvider>().Single();
    Console.WriteLine($"Values (from {store.Origin}):");
    foreach (var (key, value) in configuration.AsEnumerable()
        .Where(p => p.Value is not null && store.TryGet(p.Key, out _))
        .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
    {
        Console.WriteLine($"  {key} = {value}");
    }

    // Typed binding works as with any provider (source-generated binder: AOT-safe).
    if (configuration.GetSection("Database").Get<DatabaseSettings>() is { Host: not null } database)
    {
        Console.WriteLine($"  -> database {database.Host}:{database.Port}");
    }
}

internal sealed class DatabaseSettings
{
    public string? Host { get; set; }

    public int Port { get; set; }
}
