using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

/// <summary>Transient collections (<see cref="TransientCollections"/>) in the configuration store: references, folders.</summary>
[CancelAfter(30_000)]
public class TransientTests
{
    private string folder = null!;
    private ConfigTestMesh cluster = null!;
    private MeshClient client = null!;
    private ConfigClient config = null!;

    [SetUp]
    public async Task StartAsync()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        folder = Directory.CreateTempSubdirectory("mycelis-config-transient-").FullName;
        cluster = await ConfigTestMesh.StartAsync(cancellationToken);
        client = new MeshClient([cluster.Nodes[1].Self], new MeshClientOptions { ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3) });
        config = new ConfigClient(client);
        await config.ImportAsync("@runtime", """{ "Mode": "maintenance" }""", cancellationToken: cancellationToken);
        await config.ImportAsync("app", """{ "Name": "shop", "Mode": "{{ @runtime.Mode }}" }""", cancellationToken: cancellationToken);
    }

    [TearDown]
    public async Task StopAsync()
    {
        await client.DisposeAsync();
        await cluster.DisposeAsync();
        Directory.Delete(folder, recursive: true);
    }

    [Test]
    public async Task A_reference_to_a_transient_collection_resolves_and_folders_leave_it_out(CancellationToken cancellationToken)
    {
        var resolved = await config.ResolveAsync("app", "Mode", cancellationToken);
        var exported = await ConfigFiles.ExportAllAsync(config, folder, cancellationToken: cancellationToken);
        var kept = await ConfigFiles.ImportAllAsync(config, folder, delete: true, cancellationToken: cancellationToken);
        var files = Directory.GetFiles(folder).Select(Path.GetFileName).ToList();
        await File.WriteAllTextAsync(Path.Combine(folder, ConfigFiles.FileName("@runtime")), """{ "Mode": "normal" }""", cancellationToken);
        var refused = Assert.ThrowsAsync<FormatException>(() => ConfigFiles.ImportAllAsync(config, folder, cancellationToken: cancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved.Json?.Trim(), Is.EqualTo("\"maintenance\""));
            Assert.That(resolved.Versions.Keys, Is.EquivalentTo(new[] { "app", "@runtime" }));
            Assert.That(exported.Select(e => e.Collection), Is.EqualTo(new[] { "app" }));
            Assert.That(files, Is.EqualTo(new[] { "app.json" }));
            Assert.That(kept.Select(e => e.Collection), Is.EqualTo(new[] { "app" }), "--delete leaves transient collections alone");
            Assert.That((await client.GetMetadataAsync(cancellationToken)).Contains("@runtime"), Is.True);
            Assert.That((await refused)!.Message, Does.Contain("transient"));
        }
    }
}
