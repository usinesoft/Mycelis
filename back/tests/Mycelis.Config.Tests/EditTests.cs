using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

/// <summary>Editing documents through <see cref="ConfigClient"/>: read with versions, conditional saves and values.</summary>
[CancelAfter(30_000)]
public class EditTests
{
    private ConfigTestMesh cluster = null!;
    private MeshClient mesh = null!;
    private ConfigClient config = null!;

    [SetUp]
    public async Task StartAsync()
    {
        cluster = await ConfigTestMesh.StartAsync(TestContext.CurrentContext.CancellationToken);
        mesh = new MeshClient([cluster.Nodes[1].Self], new MeshClientOptions { ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3) });
        config = new ConfigClient(mesh);
        var imported = await config.ImportAsync("app", """{ "name": "shop", "port": 80, "db": { "host": "db1" } }""");
        Assert.That(imported.Status, Is.EqualTo(DataChangeStatus.Done));
    }

    [TearDown]
    public async Task StopAsync()
    {
        await mesh.DisposeAsync();
        await cluster.DisposeAsync();
    }

    private static Dictionary<string, long> Versions(ConfigDocumentRead read) => read.Values.ToDictionary(v => v.Key, v => v.Version);

    [Test]
    public async Task Read_gives_each_value_with_its_version_in_document_order(CancellationToken cancellationToken)
    {
        var set = await config.SetAsync("app", "port", "8080", cancellationToken);
        var read = await config.ReadAsync("app", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(read.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(read.Version, Is.EqualTo(set.Version));
            Assert.That(read.Values.Select(v => (v.Key, v.Version)), Is.EqualTo(new[] { ("name", 1L), ("port", set.Version), ("db", 1L) }));
            Assert.That(read.Values[2].Json.ReplaceLineEndings("\n"), Is.EqualTo("{\n  \"host\": \"db1\"\n}"));
            Assert.That(read.Json, Does.Contain("\"port\": 8080"));
        }
    }

    [Test]
    public async Task A_saved_document_replaces_the_values_it_was_read_with(CancellationToken cancellationToken)
    {
        var read = await config.ReadAsync("app", cancellationToken);
        var saved = await config.SaveAsync("app", """{ "port": 81, "name": "shop", "extra": [1, 2] }""", Versions(read), cancellationToken);
        var after = await config.ReadAsync("app", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((saved.Status, saved.Version), Is.EqualTo((DataChangeStatus.Done, read.Version + 1)));
            Assert.That(after.Values.Select(v => v.Key), Is.EqualTo(new[] { "port", "name", "extra" }), "the saved order, db removed");
            Assert.That(after.Values.Select(v => v.Version).Distinct(), Is.EqualTo(new[] { saved.Version }), "one change");
        }
    }

    [Test]
    public async Task A_save_over_a_value_changed_meanwhile_is_a_conflict_and_changes_nothing(CancellationToken cancellationToken)
    {
        var read = await config.ReadAsync("app", cancellationToken);
        var other = await config.SetAsync("app", "port", "90", cancellationToken);

        var saved = await config.SaveAsync("app", """{ "name": "mine", "port": 80, "db": {} }""", Versions(read), cancellationToken);
        var removed = await config.SaveAsync("app", """{ "name": "mine" }""", Versions(read), cancellationToken);
        var after = await config.ReadAsync("app", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Status, Is.EqualTo(DataChangeStatus.Conflict));
            Assert.That(saved.Conflict, Is.EqualTo(new DataConflict("port", other.Version)));
            Assert.That(removed.Status, Is.EqualTo(DataChangeStatus.Conflict), "deleting a value changed meanwhile");
            Assert.That(after.Version, Is.EqualTo(other.Version));
            Assert.That(after.Json, Does.Contain("\"name\": \"shop\""));
        }
    }

    [Test]
    public async Task Keys_added_by_someone_else_meanwhile_are_kept_and_one_added_twice_is_a_conflict(CancellationToken cancellationToken)
    {
        var read = await config.ReadAsync("app", cancellationToken);
        await config.SetAsync("app", "theirs", "1", cancellationToken);

        var both = await config.SaveAsync("app", """{ "name": "shop", "port": 80, "db": {}, "theirs": 2 }""", Versions(read), cancellationToken);
        var mine = await config.SaveAsync("app", """{ "name": "shop", "port": 80, "db": {}, "mine": 3 }""", Versions(read), cancellationToken);
        var after = await config.ReadAsync("app", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(both.Status, Is.EqualTo(DataChangeStatus.Conflict), "a key that must not exist yet");
            Assert.That(both.Conflict?.Key, Is.EqualTo("theirs"));
            Assert.That(mine.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(after.Values.Select(v => v.Key), Is.EquivalentTo(new[] { "name", "port", "db", "mine", "theirs" }));
        }
    }

    [Test]
    public async Task Values_are_set_and_deleted_on_condition(CancellationToken cancellationToken)
    {
        var read = await config.ReadAsync("app", cancellationToken);
        var port = read.Values.Single(v => v.Key == "port").Version;

        var set = await config.SetAsync("app", "port", "81", port, cancellationToken);
        var stale = await config.SetAsync("app", "port", "82", port, cancellationToken);
        var added = await config.SetAsync("app", "new", "text", DataOperation.Absent, cancellationToken);
        var addedTwice = await config.SetAsync("app", "new", "text", DataOperation.Absent, cancellationToken);
        var staleDelete = await config.DeleteAsync("app", "port", port, cancellationToken);
        var deleted = await config.DeleteAsync("app", "port", set.Version, cancellationToken);
        var export = await config.ExportAsync("app", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(set.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(stale.Status, Is.EqualTo(DataChangeStatus.Conflict));
            Assert.That(stale.Conflict, Is.EqualTo(new DataConflict("port", set.Version)));
            Assert.That(added.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(addedTwice.Status, Is.EqualTo(DataChangeStatus.Conflict));
            Assert.That(staleDelete.Status, Is.EqualTo(DataChangeStatus.Conflict));
            Assert.That(deleted.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(export.Json, Does.Not.Contain("port"));
            Assert.That(export.Json, Does.Contain("\"new\": \"text\""));
        }
    }

    [Test]
    public async Task An_invalid_value_is_rejected_and_an_invalid_document_throws(CancellationToken cancellationToken)
    {
        var read = await config.ReadAsync("app", cancellationToken);

        Assert.That(
            () => config.SaveAsync("app", """{ "a": 1, "a": 2 }""", Versions(read), cancellationToken),
            Throws.InstanceOf<FormatException>());
        Assert.That(
            () => config.SaveAsync("app", "[1]", Versions(read), cancellationToken),
            Throws.InstanceOf<FormatException>());
        Assert.That(() => config.SetAsync("app", "x", "{ \"a\": ", null, cancellationToken), Throws.InstanceOf<FormatException>());

        var empty = await config.SaveAsync("app", "{}", new Dictionary<string, long>(), cancellationToken);
        Assert.That(empty.Status, Is.EqualTo(DataChangeStatus.Unchanged));
    }
}
