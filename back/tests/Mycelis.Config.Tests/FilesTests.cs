using System.Text;
using Mycelis.Config.Cli;
using Mycelis.Mesh;
using Mycelis.Shell;

namespace Mycelis.Config.Tests;

/// <summary>File names of collections (<see cref="ConfigFiles.FileName"/>).</summary>
public class FileNameTests
{
    [TestCase("app", "app.json")]
    [TestCase("my app-1_x", "my app-1_x.json")]
    [TestCase("shop/orders", "shop%2Forders.json")]
    [TestCase("a:b*c?d\"e<f>g|h\\i", "a%3Ab%2Ac%3Fd%22e%3Cf%3Eg%7Ch%5Ci.json")]
    [TestCase("50%", "50%25.json")]
    [TestCase(" lead", "%20lead.json")]
    [TestCase("trail.", "trail%2E.json")]
    [TestCase(".hidden", "%2Ehidden.json")]
    [TestCase("CON", "%43ON.json")]
    [TestCase("nul.txt", "%6Eul.txt.json")]
    [TestCase("console", "console.json")]
    [TestCase("tab\there", "tab%09here.json")]
    [TestCase("café 🎉", "café 🎉.json")]
    public void A_name_maps_to_a_safe_file_name_and_back(string collection, string file)
    {
        Assert.That(ConfigFiles.FileName(collection), Is.EqualTo(file));
        Assert.That(ConfigFiles.CollectionName(file), Is.EqualTo(collection));
    }

    [TestCase("hand made%.json", "hand made%")]
    [TestCase("x%2.json", "x%2")]
    [TestCase("Upper.JSON", "Upper")]
    [TestCase("readme.md", null)]
    [TestCase(".json", null)]
    [TestCase("app.json.tmp", null)]
    public void Any_json_file_name_names_a_collection(string file, string? collection) =>
        Assert.That(ConfigFiles.CollectionName(file), Is.EqualTo(collection));
}

/// <summary>Every collection to and from a directory, on a real three-node mesh.</summary>
[CancelAfter(30_000)]
public class FilesTests
{
    private ConfigTestMesh cluster = null!;
    private MeshClient mesh = null!;
    private ConfigClient config = null!;
    private string directory = null!;

    [SetUp]
    public async Task StartAsync()
    {
        cluster = await ConfigTestMesh.StartAsync(TestContext.CurrentContext.CancellationToken);
        mesh = new MeshClient([cluster.Nodes[0].Self], new MeshClientOptions { ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3) });
        config = new ConfigClient(mesh);
        directory = Path.Combine(Path.GetTempPath(), "mycelis-files-" + Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public async Task StopAsync()
    {
        await mesh.DisposeAsync();
        await cluster.DisposeAsync();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private string PathOf(string file) => Path.Combine(directory, file);

    private static Dictionary<string, ConfigFileAction> Actions(IEnumerable<ConfigFileEntry> entries) =>
        entries.ToDictionary(e => e.Collection, e => e.Action);

    [Test]
    public async Task Export_writes_one_file_per_collection_and_leaves_the_rest_of_the_directory_alone(CancellationToken cancellationToken)
    {
        await config.ImportAsync("app", """{ "db": "{{ infra/db.host }}" }""".Replace("infra/db", "['infra/db']", StringComparison.Ordinal), cancellationToken: cancellationToken);
        await config.ImportAsync("infra/db", """{ "host": "db1" }""", cancellationToken: cancellationToken);
        Directory.CreateDirectory(Path.Combine(directory, ".git"));
        await File.WriteAllTextAsync(PathOf("README.md"), "mine", cancellationToken);
        await File.WriteAllTextAsync(PathOf("old.json"), "{}", cancellationToken);

        var dry = await ConfigFiles.ExportAllAsync(config, directory, dryRun: true, cancellationToken: cancellationToken);
        Assert.That(File.Exists(PathOf("app.json")), Is.False, "a dry run writes nothing");

        var first = await ConfigFiles.ExportAllAsync(config, directory, cancellationToken: cancellationToken);
        var appText = await File.ReadAllTextAsync(PathOf("app.json"), cancellationToken);

        // a checkout with \r\n line endings holds the same documents: not rewritten
        await File.WriteAllTextAsync(PathOf("app.json"), appText.Replace("\n", "\r\n", StringComparison.Ordinal), cancellationToken);
        await config.SetAsync("infra/db", "port", "5432", cancellationToken);
        var second = await ConfigFiles.ExportAllAsync(config, directory, delete: true, cancellationToken: cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Actions(dry), Is.EqualTo(new Dictionary<string, ConfigFileAction>
            {
                ["app"] = ConfigFileAction.Written, ["infra/db"] = ConfigFileAction.Written, ["old"] = ConfigFileAction.Extra,
            }));
            Assert.That(Actions(first)["old"], Is.EqualTo(ConfigFileAction.Extra));
            Assert.That(appText, Does.Not.Contain("\r"));
            Assert.That(appText, Does.Contain("\"db\": \"{{ ['infra/db'].host }}\""));
            Assert.That(Actions(second), Is.EqualTo(new Dictionary<string, ConfigFileAction>
            {
                ["app"] = ConfigFileAction.Unchanged, ["infra/db"] = ConfigFileAction.Written, ["old"] = ConfigFileAction.Deleted,
            }));
            Assert.That(await File.ReadAllTextAsync(PathOf("infra%2Fdb.json"), cancellationToken), Does.Contain("5432"));
            Assert.That(await File.ReadAllTextAsync(PathOf("app.json"), cancellationToken), Does.Contain("\r\n"), "the unchanged file is left as it was");
            Assert.That(File.Exists(PathOf("old.json")), Is.False);
            Assert.That(File.Exists(PathOf("README.md")) && Directory.Exists(Path.Combine(directory, ".git")), Is.True);
            Assert.That(Directory.GetFiles(directory, "*.tmp"), Is.Empty);
        }
    }

    [Test]
    public async Task Export_refuses_names_that_differ_only_by_case(CancellationToken cancellationToken)
    {
        await config.ImportAsync("App", "{}", cancellationToken: cancellationToken);
        await config.ImportAsync("app", "{}", cancellationToken: cancellationToken);

        Assert.That(
            () => ConfigFiles.ExportAllAsync(config, directory, cancellationToken: cancellationToken),
            Throws.InvalidOperationException.With.Message.Contains("'App', 'app'"));
        Assert.That(Directory.Exists(directory), Is.False, "nothing written");
    }

    [Test]
    public async Task Import_replaces_the_collections_of_the_files_and_keeps_or_removes_the_others(CancellationToken cancellationToken)
    {
        await config.ImportAsync("app", """{ "name": "old" }""", cancellationToken: cancellationToken);
        await config.ImportAsync("same", """{ "a": 1 }""", cancellationToken: cancellationToken);
        await config.ImportAsync("gone", "{}", cancellationToken: cancellationToken);
        Directory.CreateDirectory(Path.Combine(directory, "sub"));
        await File.WriteAllTextAsync(PathOf("app.json"), "\uFEFF{\r\n  \"name\": \"new\"\r\n}\r\n", cancellationToken);
        await File.WriteAllTextAsync(PathOf("same.json"), """{ "a": 1 }""", cancellationToken);
        await File.WriteAllTextAsync(PathOf("shop%2Fnew.json"), """{ "x": true }""", cancellationToken);
        await File.WriteAllTextAsync(PathOf("notes.txt"), "not json", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, "sub", "deep.json"), "not even json", cancellationToken);

        var dry = await ConfigFiles.ImportAllAsync(config, directory, delete: true, dryRun: true, cancellationToken: cancellationToken);
        var unchangedByDryRun = (await mesh.GetMetadataAsync(cancellationToken)).Collections;
        var kept = await ConfigFiles.ImportAllAsync(config, directory, cancellationToken: cancellationToken);
        var removed = await ConfigFiles.ImportAllAsync(config, directory, delete: true, cancellationToken: cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Actions(dry), Is.EqualTo(new Dictionary<string, ConfigFileAction>
            {
                ["app"] = ConfigFileAction.Written, ["same"] = ConfigFileAction.Unchanged, ["shop/new"] = ConfigFileAction.Written, ["gone"] = ConfigFileAction.Deleted,
            }));
            Assert.That(unchangedByDryRun, Is.EqualTo(new[] { "app", "same", "gone" }));
            Assert.That(Actions(kept), Is.EqualTo(new Dictionary<string, ConfigFileAction>
            {
                ["app"] = ConfigFileAction.Written, ["same"] = ConfigFileAction.Unchanged, ["shop/new"] = ConfigFileAction.Written, ["gone"] = ConfigFileAction.Extra,
            }));
            Assert.That(Actions(removed)["gone"], Is.EqualTo(ConfigFileAction.Deleted));
            Assert.That(Actions(removed)["app"], Is.EqualTo(ConfigFileAction.Unchanged));
            Assert.That((await mesh.GetMetadataAsync(cancellationToken)).Collections, Is.EquivalentTo(new[] { "app", "same", "shop/new" }));
            Assert.That((await config.ExportAsync("app", cancellationToken)).Json, Does.Contain("\"new\""));
        }
    }

    [Test]
    public async Task One_invalid_file_and_nothing_is_imported(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(PathOf("good.json"), """{ "a": 1 }""", cancellationToken);
        await File.WriteAllTextAsync(PathOf("package.json"), "[1, 2]", cancellationToken);
        await File.WriteAllTextAsync(PathOf("broken.json"), "{ \"a\": ", cancellationToken);
        await File.WriteAllTextAsync(PathOf("x.json"), "{}", cancellationToken);
        await File.WriteAllTextAsync(PathOf("%78.json"), "{}", cancellationToken);

        var error = await Assert.ThrowsAsync<FormatException>(() => ConfigFiles.ImportAllAsync(config, directory, cancellationToken: cancellationToken));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Message, Does.Contain("package.json: A configuration document is a JSON object"));
            Assert.That(error.Message, Does.Contain("broken.json: Not valid JSON"));
            Assert.That(error.Message, Does.Contain("%78.json, x.json: all name the collection 'x'"));
            Assert.That((await mesh.GetMetadataAsync(cancellationToken)).Collections, Is.Empty);
        }

        Assert.That(
            () => ConfigFiles.ImportAllAsync(config, Path.Combine(directory, "missing"), cancellationToken: cancellationToken),
            Throws.InstanceOf<DirectoryNotFoundException>());
    }

    [Test]
    public async Task The_console_commands_export_and_import_a_directory(CancellationToken cancellationToken)
    {
        await config.ImportAsync("app", """{ "a": 1 }""", cancellationToken: cancellationToken);
        var output = new StringWriter();
        var shell = new CommandShell(mesh, new StringReader($"""
            export-all "{directory}"
            export-all "{directory}" --dry-run
            import-all --dry-run "{directory}"
            import-all "{directory}" --delete
            export-all
            """), output, interactive: false);
        ConfigCommands.Register(shell);
        await shell.RunAsync(cancellationToken);
        var text = output.ToString().ReplaceLineEndings("\n");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("  written    app.json (version 1)\n1 written."));
            Assert.That(text, Does.Contain("  unchanged  app.json (version 1)\nDry run, nothing changed: 1 unchanged."));
            Assert.That(text, Does.Contain("  unchanged  'app' (version 1)\nDry run, nothing changed: 1 unchanged."));
            Assert.That(text, Does.Contain("  unchanged  'app' (version 1)\n1 unchanged."));
            Assert.That(text, Does.Contain("Usage: export-all <directory> [--delete] [--dry-run]"));
            Assert.That(Encoding.UTF8.GetString(await File.ReadAllBytesAsync(PathOf("app.json"), cancellationToken)), Does.StartWith("{"), "no BOM");
        }
    }
}
