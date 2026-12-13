using System.Net;
using System.Net.Sockets;
using System.Text;
using Mycelis.Mesh;
using Mycelis.Shell;

namespace Mycelis.Config.Tests;

/// <summary>The configuration store on a real three-node mesh (loopback sockets), through a <see cref="MeshClient"/>.</summary>
[CancelAfter(30_000)]
public class MeshConfigTests
{
    private MeshNode[] nodes = null!;
    private MeshClient mesh = null!;
    private ConfigClient config = null!;

    private static readonly MeshOptions Options = new()
    {
        ConnectRetryInterval = TimeSpan.FromMilliseconds(50),
        ConnectTimeout = TimeSpan.FromSeconds(2),
        HeartbeatInterval = TimeSpan.FromMilliseconds(100),
        MissedHeartbeatsBeforeDisabled = 3,
        ForwardTimeout = TimeSpan.FromSeconds(1),
    };

    [SetUp]
    public async Task StartAsync()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var inventory = new StaticNodeInventory(FreePorts(3).Select(p => new NodeAddress(IPAddress.Loopback, p)).ToList());
        nodes = [.. inventory.Nodes.Select(a => new MeshNode(a, inventory, Options, product: new ConfigProduct()))];
        foreach (var node in nodes)
        {
            node.Start();
        }

        while (!(nodes[0].Role == NodeRole.Controller && nodes.Skip(1).All(n => n.Role == NodeRole.Slave && n.Controller == nodes[0].Self)))
        {
            await Task.Delay(20, cancellationToken);
        }

        mesh = new MeshClient([nodes[2].Self], new MeshClientOptions { ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3) });
        config = new ConfigClient(mesh);
    }

    [TearDown]
    public async Task StopAsync()
    {
        await mesh.DisposeAsync();
        foreach (var node in nodes)
        {
            await node.DisposeAsync();
        }
    }

    private static int[] FreePorts(int count)
    {
        TcpListener[] listeners = [.. Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0))];
        foreach (var listener in listeners)
        {
            listener.Start();
        }

        var ports = listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port).ToArray();
        foreach (var listener in listeners)
        {
            listener.Stop();
        }

        return ports;
    }

    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    private const string App = """
        {
          "name": "shop",
          "db": { "host": "{{ infra.db.host }}", "port": "{{ infra.db.port }}" },
          "url": "postgres://{{ app.db.host }}:{{ infra.db.port }}/shop"
        }
        """;

    private const string Infra = """{ "db": { "host": "db1", "port": 5432 } }""";

    [Test]
    public async Task Import_creates_the_collection_and_export_gives_the_document_back(CancellationToken cancellationToken)
    {
        var imported = await config.ImportAsync("app", App, cancellationToken: cancellationToken);
        var exported = await config.ExportAsync("app", cancellationToken);
        var again = await config.ImportAsync("app", App.Replace("\n", "\n\n", StringComparison.Ordinal), cancellationToken: cancellationToken);
        var reordered = await config.ImportAsync("app", """{ "url": "u", "name": "shop" }""", cancellationToken: cancellationToken);
        var afterReorder = await config.ExportAsync("app", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((imported.Status, imported.Version), Is.EqualTo((DataChangeStatus.Done, 1L)));
            Assert.That((exported.Status, exported.Version), Is.EqualTo((DataChangeStatus.Done, 1L)));
            Assert.That(exported.Json!.ReplaceLineEndings("\n"), Is.EqualTo(Lf("""
                {
                  "name": "shop",
                  "db": {
                    "host": "{{ infra.db.host }}",
                    "port": "{{ infra.db.port }}"
                  },
                  "url": "postgres://{{ app.db.host }}:{{ infra.db.port }}/shop"
                }

                """)), "raw: references are kept as written");
            Assert.That((again.Status, again.Version), Is.EqualTo((DataChangeStatus.Unchanged, 1L)), "same document, other layout");
            Assert.That((reordered.Status, reordered.Version), Is.EqualTo((DataChangeStatus.Done, 2L)));
            Assert.That(afterReorder.Json, Does.StartWith("{" + Environment.NewLine + "  \"url\": \"u\","), "the order of the document is kept");
        }
    }

    [Test]
    public async Task Resolve_runs_on_the_master_with_the_versions_it_read(CancellationToken cancellationToken)
    {
        Assert.That((await config.ImportAsync("infra", Infra, cancellationToken: cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        Assert.That((await config.ImportAsync("app", App, cancellationToken: cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        await config.SetAsync("infra", "db", """{ "host": "db2", "port": 6543 }""", cancellationToken);
        // Resolution reads the other collections from the master's copy of them: wait until it has the new one.
        var appMaster = nodes.Single(n => n.Self == nodes[0].Metadata.MasterOf("app"));
        while (appMaster.GetDataVersion("infra") != 2)
        {
            await Task.Delay(20, cancellationToken);
        }

        var whole = await config.ResolveAsync("app", cancellationToken: cancellationToken);
        var url = await config.ResolveAsync("app", "url", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whole.Status, Is.EqualTo(ProductStatus.Done), whole.Error);
            Assert.That(whole.Json!.ReplaceLineEndings("\n"), Is.EqualTo(Lf("""
                {
                  "name": "shop",
                  "db": {
                    "host": "db2",
                    "port": 6543
                  },
                  "url": "postgres://db2:6543/shop"
                }

                """)));
            Assert.That(whole.Versions, Is.EquivalentTo(new Dictionary<string, long> { ["app"] = 1, ["infra"] = 2 }));
            Assert.That(url.Json?.Trim(), Is.EqualTo("\"postgres://db2:6543/shop\""));
        }
    }

    [Test]
    public async Task Invalid_values_and_broken_references_are_refused_or_reported(CancellationToken cancellationToken)
    {
        await config.ImportAsync("app", """{ "a": 1, "b": "{{ nowhere.x }}" }""", cancellationToken: cancellationToken);

        // Through the plain mesh client, bypassing the client-side checks: the master refuses.
        var notJson = await mesh.PutAsync("app", new DataItem("c", [], "{oops"u8.ToArray()), cancellationToken);
        var badReference = await mesh.PutAsync("app", new DataItem("c", [], "\"{{ x\""u8.ToArray()), cancellationToken);
        var broken = await config.ResolveAsync("app", cancellationToken: cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((notJson.Status, notJson.Message), Is.EqualTo((DataChangeStatus.Rejected, "'c': Not valid JSON: 'o' is an invalid start of a property name. Expected a '\"'. LineNumber: 0 | BytePositionInLine: 1.")));
            Assert.That((badReference.Status, badReference.Message), Is.EqualTo((DataChangeStatus.Rejected, "'c': '{{' without '}}' in \"{{ x\".")));
            Assert.That((broken.Status, broken.Error), Is.EqualTo((ProductStatus.Failed, "app.b: no collection 'nowhere'")));
            Assert.That(() => config.SetAsync("app", "d", "[1,", cancellationToken), Throws.InstanceOf<FormatException>(), "checked before sending");
            Assert.That(() => config.ImportAsync("app", "[]", cancellationToken: cancellationToken), Throws.InstanceOf<FormatException>());
        }
    }

    [Test]
    public async Task Set_keeps_the_position_of_a_key_and_adds_new_keys_last(CancellationToken cancellationToken)
    {
        await config.ImportAsync("app", """{ "a": 1, "b": 2 }""", cancellationToken: cancellationToken);
        await config.SetAsync("app", "c", "it's text", cancellationToken);
        await config.SetAsync("app", "a", "10", cancellationToken);

        var exported = await config.ExportAsync("app", cancellationToken);

        Assert.That(exported.Json!.ReplaceLineEndings("\n"), Is.EqualTo(Lf("""
            {
              "a": 10,
              "b": 2,
              "c": "it's text"
            }

            """)));
    }

    [Test]
    public async Task The_console_commands_import_export_and_resolve(CancellationToken cancellationToken)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mycelis-config-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var infraFile = Path.Combine(directory, "infra.json");
            var exportFile = Path.Combine(directory, "out.json");
            await File.WriteAllTextAsync(infraFile, Infra, cancellationToken);
            var output = new StringWriter();
            var shell = new CommandShell(mesh, new StringReader($$$"""
                import infra "{{{infraFile}}}"
                add app
                set app port '"{{ infra.db.port }}"'
                set app greeting hello world
                export app "{{{exportFile}}}"
                resolve app
                import infra "{{{Path.Combine(directory, "missing.json")}}}"
                """), output, interactive: false);
            ConfigCommands.Register(shell);

            await shell.RunAsync(cancellationToken);
            var lines = output.ToString().ReplaceLineEndings("\n");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(lines, Does.Contain($"'infra' imported from {infraFile} (version 1"));
                Assert.That(lines, Does.Contain("'app': 'port' set (version 1).").And.Contain("'app': 'greeting' set (version 2)."));
                Assert.That(lines, Does.Contain($"'app' version 2 written to {exportFile}."));
                Assert.That(await File.ReadAllTextAsync(exportFile, cancellationToken), Does.Contain("\"port\": \"{{ infra.db.port }}\""));
                Assert.That(lines, Does.Contain("\n  \"port\": 5432,\n  \"greeting\": \"hello world\"\n}\nversions: app v2, infra v1\n"));
                Assert.That(lines, Does.Contain("error: Could not find file"));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
