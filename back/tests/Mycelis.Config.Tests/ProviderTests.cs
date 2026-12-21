using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using Mycelis.Extensions.Configuration;
using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

/// <summary><see cref="MycelisConfigurationProvider"/> on a real three-node configuration store.</summary>
[CancelAfter(30_000)]
public class ProviderTests
{
    private const string Common = """
        { "Environment": "dev", "Database": { "Host": "db1", "Port": 5432 }, "Level": "low", "Unused": 0 }
        """;

    private const string App = """
        {
          "Greeting": "Hello {{ common.Environment }}",
          "Database": "{{ common.Database }}",
          "Level": "high",
          "Features": [ "orders", "invoices" ]
        }
        """;

    private ConfigTestMesh cluster = null!;
    private MeshClient mesh = null!;
    private ConfigClient config = null!;
    private string directory = null!;

    [SetUp]
    public async Task StartAsync()
    {
        cluster = await ConfigTestMesh.StartAsync(TestContext.CurrentContext.CancellationToken);
        mesh = new MeshClient([cluster.Nodes[1].Self], new MeshClientOptions { RequestTimeout = TimeSpan.FromSeconds(3) });
        config = new ConfigClient(mesh);
        directory = Directory.CreateTempSubdirectory("mycelis-provider-").FullName;
    }

    /// <summary>
    /// Sets a value and waits until every node holds it: app's master reads common from its own copy, which may not
    /// have the change yet when the set returns (one replica confirmed it).
    /// </summary>
    private async Task SetEverywhereAsync(string collection, string key, string value, CancellationToken cancellationToken)
    {
        var result = await config.SetAsync(collection, key, value, cancellationToken);
        Assert.That(result.Status, Is.EqualTo(DataChangeStatus.Done));
        while (cluster.Nodes.Any(n => n.GetDataVersion(collection) < result.Version))
        {
            await Task.Delay(10, cancellationToken);
        }
    }

    [TearDown]
    public async Task StopAsync()
    {
        await mesh.DisposeAsync();
        await cluster.DisposeAsync();
        Directory.Delete(directory, recursive: true);
    }

    [Test]
    public async Task Reads_resolved_collections_later_ones_winning(CancellationToken cancellationToken)
    {
        await ImportAsync(cancellationToken);

        using var provider = Load(StoreOptions("common", "app"));
        var configuration = new ConfigurationBuilder().Add(new Source(provider)).Build();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Origin, Is.EqualTo(MycelisConfigurationOrigin.Store));
            Assert.That(configuration["Greeting"], Is.EqualTo("Hello dev"));
            Assert.That(configuration["Database:Port"], Is.EqualTo("5432"), "a whole reference keeps the structure");
            Assert.That(configuration["database:HOST"], Is.EqualTo("db1"), "keys ignore case");
            Assert.That(configuration["Level"], Is.EqualTo("high"), "the later collection wins");
            Assert.That(configuration["Environment"], Is.EqualTo("dev"), "keys of earlier collections stay");
            Assert.That(configuration["Features:1"], Is.EqualTo("invoices"));
        }
    }

    [Test]
    public async Task Fires_the_reload_token_when_a_referenced_value_changes(CancellationToken cancellationToken)
    {
        await ImportAsync(cancellationToken);
        var options = StoreOptions("app");
        options.ReloadInterval = TimeSpan.FromMilliseconds(100);
        var configuration = new ConfigurationBuilder().Add(new MycelisConfigurationSource(options)).Build();
        var fired = 0;
        using var registration = ChangeToken.OnChange(configuration.GetReloadToken, () => Interlocked.Increment(ref fired));

        await config.SetAsync("common", "Environment", "\"production\"", cancellationToken);

        // The provider installs the new values, then fires the token (on its timer thread): the value can be seen
        // a moment before the token fires, so wait for both. A token that never fires ends in the test's timeout.
        while (configuration["Greeting"] != "Hello production" || Volatile.Read(ref fired) == 0)
        {
            await Task.Delay(20, cancellationToken);
        }

        Assert.That(Volatile.Read(ref fired), Is.GreaterThanOrEqualTo(1));
        ((IDisposable)configuration).Dispose();
    }

    [Test]
    public async Task Reloads_only_on_a_change_that_reaches_the_values(CancellationToken cancellationToken)
    {
        await ImportAsync(cancellationToken);
        await config.ImportAsync("other", """{ "x": 1 }""", cancellationToken: cancellationToken);
        using var provider = Load(StoreOptions("app"));

        var nothingNew = await provider.CheckAsync(cancellationToken);
        await SetEverywhereAsync("other", "x", "2", cancellationToken);
        var otherChanged = await provider.CheckAsync(cancellationToken);
        await SetEverywhereAsync("common", "Unused", "1", cancellationToken);
        var unusedChanged = await provider.CheckAsync(cancellationToken);
        await SetEverywhereAsync("common", "Database", """{ "Host": "db2", "Port": 5432 }""", cancellationToken);
        var usedChanged = await provider.CheckAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nothingNew, Is.False);
            Assert.That(otherChanged, Is.False, "a collection app does not reference");
            Assert.That(unusedChanged, Is.False, "common changed, but no value of app");
            Assert.That(usedChanged, Is.True);
            Assert.That(provider.TryGet("Database:Host", out var host) ? host : null, Is.EqualTo("db2"));
        }
    }

    [Test]
    public async Task Versions_cover_the_collections_references_reach(CancellationToken cancellationToken)
    {
        await ImportAsync(cancellationToken);
        await config.ImportAsync("other", """{ "x": 1 }""", cancellationToken: cancellationToken);
        await config.ImportAsync("top", """{ "app": "{{ app.Greeting }}", "missing": "{{ nowhere.k }}" }""", cancellationToken: cancellationToken);

        var versions = await config.VersionsAsync("top", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(versions.Status, Is.EqualTo(ProductStatus.Done));
            Assert.That(versions.Versions.Keys, Is.EquivalentTo(new[] { "top", "app", "common" }), "transitive; a missing collection is left out");
        }
    }

    [Test]
    public void An_unreachable_store_fails_the_load_unless_optional()
    {
        List<Exception> errors = [];
        var options = UnreachableOptions("app");
        options.OnLoadError = errors.Add;

        Assert.That(() => Load(options), Throws.TypeOf<MycelisConfigurationException>().With.Message.Contains("Could not read the configuration"));

        options.Optional = true;
        using var provider = Load(options);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Origin, Is.EqualTo(MycelisConfigurationOrigin.None));
            Assert.That(provider.GetChildKeys([], null), Is.Empty);
            Assert.That(errors, Has.Count.EqualTo(2));
        }
    }

    [Test]
    public async Task Falls_back_on_the_cache_of_the_same_collections(CancellationToken cancellationToken)
    {
        await ImportAsync(cancellationToken);
        var cache = Path.Combine(directory, "sub", "cache.json");
        var stored = StoreOptions("common", "app");
        stored.CacheFile = cache;
        Load(stored).Dispose();

        var cached = UnreachableOptions("common", "app");
        cached.CacheFile = cache;
        using var fromCache = Load(cached);

        var others = UnreachableOptions("app");
        others.CacheFile = cache;
        others.Optional = true;
        using var notUsed = Load(others);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(cache), Is.True);
            Assert.That(fromCache.Origin, Is.EqualTo(MycelisConfigurationOrigin.Cache));
            Assert.That(fromCache.TryGet("Greeting", out var greeting) ? greeting : null, Is.EqualTo("Hello dev"));
            Assert.That(notUsed.Origin, Is.EqualTo(MycelisConfigurationOrigin.None), "a cache of other collections is not used");
        }
    }

    [Test]
    public async Task An_optional_source_catches_up_once_the_collection_exists(CancellationToken cancellationToken)
    {
        var options = StoreOptions("late");
        options.Optional = true;
        using var provider = Load(options);
        var before = provider.Origin;

        await config.ImportAsync("late", """{ "Value": 42 }""", cancellationToken: cancellationToken);
        var changed = await provider.CheckAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.EqualTo(MycelisConfigurationOrigin.None));
            Assert.That(changed, Is.True);
            Assert.That(provider.Origin, Is.EqualTo(MycelisConfigurationOrigin.Store));
            Assert.That(provider.TryGet("value", out var value) ? value : null, Is.EqualTo("42"));
        }
    }

    [Test]
    public async Task A_document_that_does_not_resolve_fails_the_load(CancellationToken cancellationToken)
    {
        await config.ImportAsync("app", App, cancellationToken: cancellationToken);

        Assert.That(() => Load(StoreOptions("app")),
            Throws.TypeOf<MycelisConfigurationException>().With.Message.Contains("'app' can not be resolved").And.Message.Contains("no collection 'common'"));
    }

    [Test]
    public void Options_bind_from_a_configuration_section()
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mycelis:Endpoints"] = "a:1, b:2",
            ["Mycelis:Collections:0"] = "common",
            ["Mycelis:Collections:1"] = "app",
            ["Mycelis:Optional"] = "true",
            ["Mycelis:ReloadInterval"] = "00:00:30",
            ["Mycelis:CacheFile"] = "cache.json",
            ["Mycelis:Datacenter"] = "dc2",
            ["Mycelis:Rack"] = "r1",
        }).Build().GetSection("Mycelis");

        var options = new MycelisConfigurationOptions().Bind(section);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(options.Endpoints, Is.EqualTo(new[] { "a:1", "b:2" }));
            Assert.That(options.Collections, Is.EqualTo(new[] { "common", "app" }));
            Assert.That(options.Optional, Is.True);
            Assert.That(options.ReloadInterval, Is.EqualTo(TimeSpan.FromSeconds(30)));
            Assert.That(options.LoadTimeout, Is.EqualTo(TimeSpan.FromSeconds(10)), "default kept");
            Assert.That(options.CacheFile, Is.EqualTo("cache.json"));
            Assert.That((options.Datacenter, options.Rack), Is.EqualTo(("dc2", "r1")));
        }
    }

    private async Task ImportAsync(CancellationToken cancellationToken)
    {
        Assert.That((await config.ImportAsync("common", Common, cancellationToken: cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        Assert.That((await config.ImportAsync("app", App, cancellationToken: cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
    }

    private MycelisConfigurationOptions StoreOptions(params string[] collections) => Options(cluster.Endpoints, collections);

    private static MycelisConfigurationOptions UnreachableOptions(params string[] collections) =>
        Options([$"127.0.0.1:{ConfigTestMesh.FreePorts(1)[0]}"], collections);

    private static MycelisConfigurationOptions Options(IEnumerable<string> endpoints, string[] collections)
    {
        var options = new MycelisConfigurationOptions { LoadTimeout = TimeSpan.FromSeconds(5) };
        foreach (var endpoint in endpoints)
        {
            options.Endpoints.Add(endpoint);
        }

        foreach (var collection in collections)
        {
            options.Collections.Add(collection);
        }

        return options;
    }

    private static MycelisConfigurationProvider Load(MycelisConfigurationOptions options)
    {
        var provider = new MycelisConfigurationProvider(options);
        try
        {
            provider.Load();
            return provider;
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    /// <summary>A source over a provider already loaded (the root loads it again).</summary>
    private sealed class Source(MycelisConfigurationProvider provider) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
    }
}
