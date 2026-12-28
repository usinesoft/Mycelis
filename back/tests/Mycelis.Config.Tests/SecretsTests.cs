using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Mycelis.Extensions.Configuration;
using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

/// <summary>Secret collections (<see cref="MeshSecrets"/>) in the configuration store: references, folders, the provider's cache.</summary>
[CancelAfter(30_000)]
public class SecretsTests
{
    private const string Password = "test-password";
    private string folder = null!;
    private ConfigTestMesh cluster = null!;
    private MeshClient client = null!;
    private ConfigClient config = null!;

    [SetUp]
    public async Task StartAsync()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        folder = Directory.CreateTempSubdirectory("mycelis-config-secrets-").FullName;
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            using var certificate = new CertificateRequest("CN=mycelis-config", key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            await File.WriteAllBytesAsync(Path.Combine(folder, "mesh.pfx"), certificate.Export(X509ContentType.Pfx, Password), cancellationToken);
        }

        cluster = await ConfigTestMesh.StartAsync(cancellationToken, new MeshTlsOptions { Certificate = Path.Combine(folder, "mesh.pfx"), Password = Password });
        client = new MeshClient([cluster.Nodes[1].Self], new MeshClientOptions { UseTls = true, ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3) });
        config = new ConfigClient(client);
        await config.ImportAsync("#db", """{ "user": "shop", "password": "s3cret" }""", cancellationToken: cancellationToken);
        await config.ImportAsync("app", """{ "Name": "shop", "Db": "Server=db;User={{ #db.user }};Password={{ #db.password }}" }""", cancellationToken: cancellationToken);
    }

    [TearDown]
    public async Task StopAsync()
    {
        await client.DisposeAsync();
        await cluster.DisposeAsync();
        Directory.Delete(folder, recursive: true);
    }

    [Test]
    public async Task A_reference_to_a_secret_resolves_on_the_server_and_the_nodes_keep_it_encrypted(CancellationToken cancellationToken)
    {
        var resolved = await config.ResolveAsync("app", "Db", cancellationToken);
        var exported = await config.ExportAsync("#db", cancellationToken);
        await Task.WhenAll(cluster.Nodes.Select(async n =>
        {
            while (n.GetDataVersion("#db") != 1)
            {
                await Task.Delay(20, cancellationToken);
            }
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved.Json?.Trim(), Is.EqualTo("\"Server=db;User=shop;Password=s3cret\""));
            Assert.That(resolved.Versions.Keys, Is.EquivalentTo(new[] { "app", "#db" }));
            Assert.That(exported.Json, Does.Contain("s3cret"), "a reader with the right gets it in clear");
            Assert.That(cluster.Nodes.Select(n => Encoding.UTF8.GetString(n.GetStore("#db")!.Get("password")!.Item!.Value)), Has.None.Contains("s3cret"));
        }
    }

    [Test]
    public async Task Folders_leave_secret_collections_out(CancellationToken cancellationToken)
    {
        var directory = Path.Combine(folder, "files");
        var exported = await ConfigFiles.ExportAllAsync(config, directory, cancellationToken: cancellationToken);
        var kept = await ConfigFiles.ImportAllAsync(config, directory, delete: true, cancellationToken: cancellationToken);
        var files = Directory.GetFiles(directory).Select(Path.GetFileName).ToList();
        await File.WriteAllTextAsync(Path.Combine(directory, ConfigFiles.FileName("#db")), """{ "password": "other" }""", cancellationToken);
        var refused = Assert.ThrowsAsync<FormatException>(() => ConfigFiles.ImportAllAsync(config, directory, cancellationToken: cancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exported.Select(e => e.Collection), Is.EqualTo(new[] { "app" }));
            Assert.That(files, Is.EqualTo(new[] { "app.json" }));
            Assert.That(kept.Select(e => e.Collection), Is.EqualTo(new[] { "app" }), "--delete leaves the secrets alone");
            Assert.That((await client.GetMetadataAsync(cancellationToken)).Contains("#db"), Is.True);
            Assert.That((await refused)!.Message, Does.Contain("secret"));
        }
    }

    [Test]
    public void The_provider_reads_secrets_but_writes_them_to_its_cache_file_only_when_allowed()
    {
        var cache = Path.Combine(folder, "cache.json");
        MycelisConfigurationOptions Options(bool cacheSecrets)
        {
            var options = new MycelisConfigurationOptions { LoadTimeout = TimeSpan.FromSeconds(5), UseTls = true, CacheFile = cache, CacheSecrets = cacheSecrets };
            options.Endpoints.Add(cluster.Nodes[2].Self.ToString());
            options.Collections.Add("app");
            return options;
        }

        File.WriteAllText(cache, "{}");
        using var provider = new MycelisConfigurationProvider(Options(false));
        provider.Load();
        var withoutFile = !File.Exists(cache);
        using var allowed = new MycelisConfigurationProvider(Options(true));
        allowed.Load();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.TryGet("Db", out var db) ? db : null, Is.EqualTo("Server=db;User=shop;Password=s3cret"));
            Assert.That(withoutFile, Is.True, "not written, and an older file is removed");
            Assert.That(File.ReadAllText(cache), Does.Contain("s3cret"));
        }
    }
}
