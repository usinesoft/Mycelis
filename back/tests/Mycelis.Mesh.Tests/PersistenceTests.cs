using System.Globalization;
using System.Net;
using System.Text;

namespace Mycelis.Mesh.Tests;

internal static class TempDirectory
{
    public static string Create() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mycelis-tests", Guid.NewGuid().ToString("N"))).FullName;

    public static void Delete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public class TransactionalFileTests
{
    private string directory = null!;
    private string path = null!;

    [SetUp]
    public void SetUp()
    {
        directory = TempDirectory.Create();
        path = Path.Combine(directory, "file.json");
    }

    [TearDown]
    public void TearDown() => TempDirectory.Delete(directory);

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Test]
    public void Write_replaces_the_content_and_leaves_nothing_else()
    {
        TransactionalFile.Write(path, Bytes("old"));
        TransactionalFile.Write(path, Bytes("new"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TransactionalFile.Read(path), Is.EqualTo(Bytes("new")));
            Assert.That(Directory.GetFiles(directory).Select(Path.GetFileName), Is.EqualTo(new[] { "file.json" }));
            Assert.That(TransactionalFile.Read(Path.Combine(directory, "missing.json")), Is.Null);
        }
    }

    [Test]
    public void Read_repairs_every_interrupted_write()
    {
        // Crash while writing the temporary file: the old content is in place.
        File.WriteAllBytes(path, Bytes("old"));
        File.WriteAllBytes(path + ".tmp", Bytes("partial"));
        var duringTemporary = TransactionalFile.Read(path);

        // Crash after the old file became the backup, before the new one took its name.
        File.Move(path, path + ".bak");
        File.WriteAllBytes(path + ".tmp", Bytes("new"));
        var betweenRenames = TransactionalFile.Read(path);

        // Crash after the new file took its name, before the backup was deleted.
        File.WriteAllBytes(path + ".bak", Bytes("old"));
        File.WriteAllBytes(path, Bytes("new"));
        var beforeCleanup = TransactionalFile.Read(path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(duringTemporary, Is.EqualTo(Bytes("old")));
            Assert.That(betweenRenames, Is.EqualTo(Bytes("old")), "the new content was not complete for sure: back to the old one");
            Assert.That(beforeCleanup, Is.EqualTo(Bytes("new")));
            Assert.That(Directory.GetFiles(directory).Select(Path.GetFileName), Is.EqualTo(new[] { "file.json" }));
        }

        TransactionalFile.Delete(path);
        Assert.That(Directory.GetFiles(directory), Is.Empty);
    }
}

public class JsonFileMeshStorageTests
{
    private static readonly NodeAddress A = new(IPAddress.Loopback, 6100);
    private static readonly NodeAddress B = new(IPAddress.Parse("::1"), 6101);
    private string directory = null!;

    [SetUp]
    public void SetUp() => directory = TempDirectory.Create();

    [TearDown]
    public void TearDown() => TempDirectory.Delete(directory);

    private static DataItem Item(string key, string value, params long[] indexes) => new(key, indexes, Encoding.UTF8.GetBytes(value));

    [Test]
    public void Metadata_and_collections_are_read_back_as_saved()
    {
        var storage = new JsonFileMeshStorage(directory);
        var metadata = MeshMetadata.TryCreate(7, [("Orders", A), ("orders", B)])!;
        StoredCollection upper = new("Orders", 5, 3, [new LineageSegment(A, 1), new LineageSegment(B, 4)],
            [new DataEntry("a", 3, Item("a", "1", 4, -2)), new DataEntry("gone", 5, null)]);
        StoredCollection lower = new("orders", 0, 0, [], []);
        var nothing = (storage.LoadMetadata(), storage.LoadCollections());

        storage.SaveMetadata(metadata);
        storage.SaveCollection(upper);
        storage.SaveCollection(lower);
        var reopened = new JsonFileMeshStorage(directory);
        var loadedMetadata = reopened.LoadMetadata()!;
        var loaded = reopened.LoadCollections().ToDictionary(c => c.Name);
        var text = File.ReadAllText(storage.PathOf("Orders"));
        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nothing.Item1, Is.Null);
            Assert.That(nothing.Item2, Is.Empty);
            Assert.That((loadedMetadata.Version, loadedMetadata.Collections, loadedMetadata.MasterOf("Orders"), loadedMetadata.MasterOf("orders")),
                Is.EqualTo((7L, (IReadOnlyList<string>)["Orders", "orders"], A, B)));
            Assert.That(loaded.Keys, Is.EquivalentTo(new[] { "Orders", "orders" }), "names that differ only by case get distinct files");
            Assert.That((loaded["Orders"].Version, loaded["Orders"].BaseVersion), Is.EqualTo((5L, 3L)));
            Assert.That(loaded["Orders"].Lineage, Is.EqualTo(upper.Lineage));
            Assert.That(loaded["Orders"].Entries, Is.EqualTo(upper.Entries), "items and delete markers");
            Assert.That(loaded["orders"].Entries, Is.Empty);
            Assert.That(text, Does.Contain("  \"baseVersion\": 3,"), "camel case, indented");
            Assert.That(compact, Does.Contain("{\"key\":\"gone\",\"version\":5}"), "a marker has no item");
        }

        reopened.DeleteCollection("Orders");
        Assert.That(reopened.LoadCollections().Select(c => c.Name), Is.EqualTo(new[] { "orders" }));
    }

    [Test]
    public void File_names_are_safe_distinct_and_short()
    {
        string[] names = ["orders", "Orders", "con", "a/b:c*?", "été", new string('x', 256)];
        var files = names.Select(JsonFileMeshStorage.FileNameOf).ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(files, Is.Unique);
            Assert.That(files[0], Does.StartWith("orders."));
            Assert.That(files[1], Does.StartWith("%4Frders."));
            Assert.That(files, Has.All.Length.LessThan(80));
            Assert.That(files.SelectMany(f => f).Except("abcdefghijklmnopqrstuvwxyz0123456789-_.%ABCDEF"), Is.Empty);
        }
    }

    [Test]
    public void Unreadable_files_are_reported()
    {
        var storage = new JsonFileMeshStorage(directory);
        storage.SaveCollection(new StoredCollection("orders", 2, 0, [], []));
        var collectionFile = storage.PathOf("orders");
        File.WriteAllText(collectionFile, """{ "format": 1, "name": "orders", "version": 2, "baseVersion": 3, "lineage": [], "entries": [] }""");
        File.WriteAllText(Path.Combine(directory, "metadata.json"), "{ not json");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => storage.LoadMetadata(), Throws.InstanceOf<InvalidDataException>());
            Assert.That(() => storage.LoadCollections(), Throws.InstanceOf<InvalidDataException>(), "base after the version");
        }
    }
}

/// <summary>Saved state over real loopback sockets: restarts and failed saves.</summary>
[CancelAfter(20_000)]
public class MeshPersistenceTests
{
    private static DataItem Item(string key, string value) => new(key, [], Encoding.UTF8.GetBytes(value));

    private static async Task<TestMesh> StartAsync(int count, CancellationToken cancellationToken, params string[] collections)
    {
        var mesh = TestMesh.Create(count, TempDirectory.Create());
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        foreach (var collection in collections)
        {
            Assert.That((await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add(collection), cancellationToken)).Status, Is.EqualTo(CollectionChangeStatus.Done));
        }

        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => collections.All(c => n.GetDataVersion(c) == 0)), cancellationToken);
        return mesh;
    }

    private static Task WaitForDataAsync(TestMesh mesh, string collection, long version, CancellationToken cancellationToken) =>
        TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion(collection) == version), cancellationToken);

    private static string CollectionsDirectory(TestMesh mesh, MeshNode node) =>
        Path.Combine(mesh.StorageRoot!, node.Self.Port.ToString(CultureInfo.InvariantCulture), "collections");

    [Test]
    public async Task A_restarted_replica_reloads_its_data_and_catches_up_only_what_it_missed(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(3, cancellationToken, "orders", "users");
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var rank = Enumerable.Range(1, 2).Last(i => mesh[i] != master); // Not the controller: it must change the metadata meanwhile.
        await master.PutManyAsync("orders", [Item("a", "1"), Item("b", "1")], cancellationToken);
        await master.DeleteAsync("orders", "b", cancellationToken);
        await WaitForDataAsync(mesh, "orders", 2, cancellationToken);

        await mesh.StopAsync(rank);
        var remaining = mesh.Nodes.Where((_, i) => i != rank).ToList();
        await TestMesh.WaitUntilAsync(() => remaining.All(n => n.GetState(mesh[rank].Self) == NodeState.Disabled), cancellationToken);
        Assert.That((await master.PutAsync("orders", Item("c", "1"), cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        Assert.That((await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Remove("users"), cancellationToken)).Status, Is.EqualTo(CollectionChangeStatus.Done));
        var metadataVersion = mesh[0].Metadata.Version;

        var saved = new JsonFileMeshStorage(Path.GetDirectoryName(CollectionsDirectory(mesh, mesh[rank]))!).LoadCollections().Single(c => c.Name == "orders");
        mesh.StartAgain(rank);
        var restarted = mesh[rank];
        var reloaded = (restarted.GetDataVersion("orders"), restarted.GetItem("orders", "a"));
        await WaitForDataAsync(mesh, "orders", 3, cancellationToken);
        await TestMesh.WaitUntilAsync(() => restarted.Metadata.Version == metadataVersion && Directory.GetFiles(CollectionsDirectory(mesh, restarted)).Length == 1, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Entries, Is.EquivalentTo(new[] { new DataEntry("a", 1, Item("a", "1")), new DataEntry("b", 2, null) }), "delete marker included");
            Assert.That(reloaded, Is.EqualTo(((long?)2, Item("a", "1"))), "reloaded from disk at start");
            Assert.That(restarted.EntriesSynced, Is.EqualTo(1), "only 'c'");
            Assert.That(restarted.GetItem("orders", "c"), Is.EqualTo(Item("c", "1")));
            Assert.That(restarted.GetDataVersion("users"), Is.Null, "the collection removed meanwhile is gone, file included");
        }
    }

    [Test]
    public async Task The_whole_mesh_restarts_with_its_metadata_and_data(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(3, cancellationToken, "orders", "users");
        await mesh[1].PutManyAsync("orders", [Item("a", "1"), Item("b", "2")], cancellationToken);
        await mesh[2].DeleteAsync("orders", "a", cancellationToken);
        await mesh[1].FeedAsync("users", [Item("ann", "x"), Item("bob", "y")], cancellationToken);
        await WaitForDataAsync(mesh, "orders", 2, cancellationToken);
        await WaitForDataAsync(mesh, "users", 1, cancellationToken);
        var metadata = mesh[0].Metadata;

        for (var rank = 0; rank < 3; rank++)
        {
            await mesh.StopAsync(rank);
        }

        for (var rank = 0; rank < 3; rank++)
        {
            mesh.StartAgain(rank);
        }

        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        var after = await mesh[2].PutAsync("orders", Item("c", "3"), cancellationToken);
        var read = await mesh[1].GetAllAsync("users", cancellationToken);
        await WaitForDataAsync(mesh, "orders", 3, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh.Nodes.Select(n => (n.Metadata.Version, n.Metadata.MasterOf("orders"), n.Metadata.MasterOf("users"))),
                Is.All.EqualTo((metadata.Version, metadata.MasterOf("orders"), metadata.MasterOf("users"))));
            Assert.That((after.Status, after.Version), Is.EqualTo((DataChangeStatus.Done, 3L)), "the versions go on from the saved ones");
            Assert.That(mesh.Nodes.Select(n => (n.GetItem("orders", "a"), n.GetItem("orders", "b"))), Is.All.EqualTo(((DataItem?)null, Item("b", "2"))));
            Assert.That((read.Status, read.Version, read.Entries.Select(e => e.Key)), Is.EqualTo((DataChangeStatus.Done, 1L, new[] { "ann", "bob" })));
            Assert.That(mesh.Nodes.Select(n => n.EntriesSynced), Is.All.Zero, "everything came from the disk");
        }
    }

    [Test]
    public async Task A_change_the_master_can_not_save_is_not_made(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(3, cancellationToken, "orders");
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        // A directory where the master's file goes makes its save fail.
        var blocker = Path.Combine(CollectionsDirectory(mesh, master), JsonFileMeshStorage.FileNameOf("orders") + ".json");
        Directory.CreateDirectory(blocker);

        var failed = await mesh.Nodes.First(n => n != master).PutAsync("orders", Item("a", "1"), cancellationToken);
        var versions = mesh.Nodes.Select(n => n.GetDataVersion("orders")).ToList();
        Directory.Delete(blocker);
        var done = await master.PutAsync("orders", Item("a", "1"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((failed.Status, failed.Version), Is.EqualTo((DataChangeStatus.StorageFailed, 0L)));
            Assert.That(versions, Is.All.EqualTo(0));
            Assert.That((done.Status, done.Version), Is.EqualTo((DataChangeStatus.Done, 1L)));
        }
    }
}
