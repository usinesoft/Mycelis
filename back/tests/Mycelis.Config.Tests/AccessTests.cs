using Mycelis.Extensions.Configuration;
using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

/// <summary>A configuration store with an access list (<see cref="MeshAccess"/>): its files and its provider.</summary>
[CancelAfter(30_000)]
public class AccessTests
{
    private ConfigTestMesh cluster = null!;
    private MeshClient admin = null!;
    private ConfigClient config = null!;
    private string readToken = null!;
    private string directory = null!;

    [SetUp]
    public async Task StartAsync()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        cluster = await ConfigTestMesh.StartAsync(cancellationToken);
        string adminToken;
        await using (var open = Client(null))
        {
            await new ConfigClient(open).ImportAsync("app", """{ "Name": "shop", "Port": 80 }""", cancellationToken: cancellationToken);
            adminToken = await MeshAccess.AddAsync(open, "admin", AccessRole.Admin, cancellationToken);
        }

        admin = Client(adminToken);
        config = new ConfigClient(admin);
        readToken = await MeshAccess.AddAsync(admin, "service", AccessRole.Read, cancellationToken);

        // Every node enforces the list (each reads its own copy).
        while (cluster.Nodes.Any(n => n.GetDataVersion(MeshAccess.Collection) != cluster.Nodes[0].GetDataVersion(MeshAccess.Collection)))
        {
            await Task.Delay(20, cancellationToken);
        }

        directory = Path.Combine(Path.GetTempPath(), "mycelis-access-files-" + Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public async Task StopAsync()
    {
        await admin.DisposeAsync();
        await cluster.DisposeAsync();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private MeshClient Client(string? token) =>
        new([cluster.Nodes[1].Self], new MeshClientOptions { ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3), Token = token });

    [Test]
    public async Task Folders_leave_the_access_list_out(CancellationToken cancellationToken)
    {
        var exported = await ConfigFiles.ExportAllAsync(config, directory, cancellationToken: cancellationToken);
        var removedNothing = await ConfigFiles.ImportAllAsync(config, directory, delete: true, cancellationToken: cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, "$access.json"), "{}", cancellationToken);
        var reserved = Assert.ThrowsAsync<FormatException>(() => ConfigFiles.ImportAllAsync(config, directory, cancellationToken: cancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exported.Select(e => e.Collection), Is.EqualTo(new[] { "app" }));
            Assert.That(removedNothing.Select(e => (e.Collection, e.Action)), Is.EqualTo(new[] { ("app", ConfigFileAction.Unchanged) }));
            Assert.That((await admin.GetMetadataAsync(cancellationToken)).Contains(MeshAccess.Collection), Is.True);
            Assert.That((await reserved)!.Message, Does.Contain("reserved"));
        }
    }

    [Test]
    public void The_provider_reads_with_a_token_and_is_refused_without()
    {
        MycelisConfigurationOptions Options(string? token)
        {
            var options = new MycelisConfigurationOptions { LoadTimeout = TimeSpan.FromSeconds(5), Token = token };
            options.Endpoints.Add(cluster.Nodes[2].Self.ToString());
            options.Collections.Add("app");
            return options;
        }

        using var withToken = new MycelisConfigurationProvider(Options(readToken));
        withToken.Load();
        using var without = new MycelisConfigurationProvider(Options(null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withToken.TryGet("Port", out var port) ? port : null, Is.EqualTo("80"));
            Assert.That(() => without.Load(), Throws.TypeOf<MycelisConfigurationException>().With.InnerException.Message.Contains("token")
                .Or.Message.Contains("token"));
        }
    }
}
