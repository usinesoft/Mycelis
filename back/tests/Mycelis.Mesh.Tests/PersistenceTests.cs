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
    public void The_agreement_state_is_read_back_as_saved()
    {
        using var storage = new JsonFileMeshStorage(directory);
        var metadata = MeshMetadata.TryCreate(4, [("orders", A, null)])!;
        var promisedOnly = new MetadataConsensus(new MetadataBallot(3, B), null, null);
        var accepted = new MetadataConsensus(new MetadataBallot(5, A), new MetadataBallot(4, B), metadata);
        var nothing = storage.LoadConsensus();

        storage.SaveConsensus(promisedOnly);
        var first = storage.LoadConsensus();
        storage.SaveConsensus(accepted);
        using var log = new LogFileMeshStorage(directory);
        var second = log.LoadConsensus();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nothing, Is.Null);
            Assert.That(first, Is.EqualTo(promisedOnly));
            Assert.That((second!.Promised, second.AcceptedBallot), Is.EqualTo((accepted.Promised, accepted.AcceptedBallot)));
            Assert.That(second.Accepted!.Serialize(), Is.EqualTo(metadata.Serialize()), "the log storage keeps it with the metadata");
        }
    }

    [Test]
    public void Metadata_and_collections_are_read_back_as_saved()
    {
        var storage = new JsonFileMeshStorage(directory);
        var metadata = MeshMetadata.TryCreate(7, [("Orders", A, "{\"keys\":2}"), ("orders", B, null)])!;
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
            Assert.That((loadedMetadata.SettingsOf("Orders"), loadedMetadata.SettingsOf("orders")), Is.EqualTo(("{\"keys\":2}", (string?)null)));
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

/// <summary>Saved state over real loopback sockets: restarts and failed saves, with each storage.</summary>
[CancelAfter(20_000)]
[TestFixture(false)]
[TestFixture(true)]
public class MeshPersistenceTests(bool log)
{
    private static DataItem Item(string key, string value) => new(key, [], Encoding.UTF8.GetBytes(value));

    private MeshStorage Open(string directory) => log ? new LogFileMeshStorage(directory) : new JsonFileMeshStorage(directory);

    private string Extension => log ? ".log" : ".json";

    private Task<TestMesh> StartAsync(int count, CancellationToken cancellationToken, params string[] collections) =>
        StartAsync(count, null, cancellationToken, collections);

    private async Task<TestMesh> StartAsync(int count, TimeSpan? markerRetention, CancellationToken cancellationToken, params string[] collections)
    {
        var mesh = TestMesh.Create(count, TempDirectory.Create(), storageFactory: Open, markerRetention: markerRetention);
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

    [Test, CancelAfter(60_000)] // 3 x 6 MB copied page by page: a CI Windows runner was still copying after 30 s
    public async Task A_node_back_without_its_data_becomes_master_only_once_it_holds_it_and_nothing_is_lost(CancellationToken cancellationToken)
    {
        // Seen in a 3-node cache test: a node that came back knowing the collections but holding none of their data got
        // a collection's master at once; while it was taking over, its replicas asked it to sync, loaded its empty copy,
        // and the take-over then found nobody ahead: the collection was empty on every node.
        string[] collections = ["a", "b", "c"];
        await using var mesh = await StartAsync(3, cancellationToken, collections);
        foreach (var collection in collections)
        {
            // Large enough (6 MB, ~100 pages) for the returning node to be still copying it when the masters move.
            for (var batch = 0; batch < 10; batch++)
            {
                var items = Enumerable.Range(batch * 1500, 1500).Select(i => Item($"k{i}", new string('x', 400))).ToList();
                Assert.That((await mesh[0].PutManyAsync(collection, items, cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
            }

            await WaitForDataAsync(mesh, collection, 10, cancellationToken);
        }

        // Rank 2 stops, its collection moves to another node, and it comes back with its metadata but no data.
        var returning = mesh[2].Self;
        Assert.That(mesh[0].Metadata.CollectionsOf(returning), Has.Count.EqualTo(1));
        await mesh.StopAsync(2);
        await TestMesh.WaitUntilAsync(() => mesh[0].Metadata.CollectionsOf(returning).Count == 0, cancellationToken);
        Directory.Delete(Path.Combine(mesh.StorageRoot!, returning.Port.ToString(CultureInfo.InvariantCulture), "collections"), recursive: true);
        mesh.StartAgain(2);

        MeshNode[] live = [mesh[0], mesh[1]];
        var lowest = int.MaxValue;
        try
        {
            await TestMesh.WaitUntilAsync(() =>
            {
                lowest = Math.Min(lowest, collections.SelectMany(c => live.Select(n => n.GetItems(c)?.Count ?? 0)).Min());
                // Every node with the controller's metadata: a node still on the one before the move routes to the
                // old master, which answers NotMaster.
                return mesh[0].Metadata.CollectionsOf(returning).Count == 1
                    && mesh.Nodes.All(n => n.Metadata.Version == mesh[0].Metadata.Version)
                    && collections.All(c => mesh.Nodes.All(n => n.GetDataVersion(c) == mesh[0].GetDataVersion(c) && n.GetItems(c)?.Count == 15_000));
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // What the mesh was stuck in.
            await TestContext.Out.WriteLineAsync($"lowest {lowest}; roles {string.Join(", ", mesh.Nodes.Select(n => $"{n.Self} {n.Role}"))}");
            foreach (var line in collections.SelectMany(c => mesh.Nodes.Select(n => n.DescribeData(c))))
            {
                await TestContext.Out.WriteLineAsync(line);
            }

            throw;
        }

        var moved = mesh[0].Metadata.CollectionsOf(returning).Single();
        var put = await mesh[2].PutAsync(moved, Item("new", "after the move"), cancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowest, Is.EqualTo(15_000), "the nodes that held the data never lost any");
            Assert.That((put.Status, put.Master), Is.EqualTo((DataChangeStatus.Done, returning)));
        }
    }

    [Test]
    public async Task A_replica_started_without_its_files_gets_the_data_back_at_once(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(3, cancellationToken, "orders");
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var rank = Enumerable.Range(1, 2).Last(i => mesh[i] != master);
        await master.PutManyAsync("orders", [Item("a", "1"), Item("b", "1")], cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);

        await mesh.StopAsync(rank);
        Directory.Delete(Path.GetDirectoryName(CollectionsDirectory(mesh, mesh[rank]))!, recursive: true);
        mesh.StartAgain(rank);

        // No change follows: it adopts the metadata (in one step, from nothing) and must still ask for the data.
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);
        Assert.That(mesh[rank].GetItem("orders", "b"), Is.EqualTo(Item("b", "1")));
    }

    [Test]
    public async Task A_transient_collection_is_never_saved_and_a_restarted_node_gets_it_back_from_its_peers(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(3, cancellationToken, "@sessions");
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("@sessions"));
        var rank = Enumerable.Range(0, 3).Last(i => mesh[i] != master);
        Assert.That((await master.PutManyAsync("@sessions", [Item("a", "1"), Item("b", "2")], cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        await WaitForDataAsync(mesh, "@sessions", 1, cancellationToken);

        // Saved: only the reservation of versions, no entry.
        await mesh.StopAsync(rank);
        var directory = Path.GetDirectoryName(CollectionsDirectory(mesh, mesh[rank]))!;
        using (var saved = Open(directory))
        {
            var reservation = saved.LoadCollections().Single(c => c.Name == "@sessions");
            Assert.That((reservation.Version, reservation.Entries.Count, reservation.Lineage.Count),
                Is.EqualTo((1 + TransientCollections.VersionReservation, 0, 0)));
        }

        mesh.StartAgain(rank);
        await TestMesh.WaitUntilAsync(() => mesh[rank].GetItems("@sessions")?.Count == 2, cancellationToken);
        Assert.That(mesh[rank].GetItem("@sessions", "b"), Is.EqualTo(Item("b", "2")));
        Assert.That(mesh[rank].GetDataVersion("@sessions"), Is.EqualTo(1));
    }

    [Test, CancelAfter(30_000)]
    public async Task After_the_whole_mesh_restarts_a_transient_collection_is_empty_and_never_reuses_a_version(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(3, cancellationToken, "@sessions", "orders");
        foreach (var collection in new[] { "@sessions", "orders" })
        {
            Assert.That((await mesh[0].PutManyAsync(collection, [Item("a", "1"), Item("b", "2")], cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
            await WaitForDataAsync(mesh, collection, 1, cancellationToken);
        }

        var master = Enumerable.Range(0, 3).Single(i => mesh[i].Self == mesh[0].Metadata.MasterOf("@sessions"));
        for (var i = 0; i < 3; i++)
        {
            await mesh.StopAsync(i);
        }

        // The master lost its reservation too: it learns the others' from their content.
        File.Delete(Directory.GetFiles(CollectionsDirectory(mesh, mesh[master])).Single(f => Path.GetFileName(f).StartsWith("%40sessions", StringComparison.Ordinal)));
        for (var i = 0; i < 3; i++)
        {
            mesh.StartAgain(i);
        }

        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("@sessions") > 1), cancellationToken);
        var restarted = mesh[0].GetDataVersion("@sessions");
        await WaitForDataAsync(mesh, "@sessions", restarted!.Value, cancellationToken);
        var put = await mesh[0].PutAsync("@sessions", Item("c", "3"), cancellationToken);
        await WaitForDataAsync(mesh, "@sessions", put.Version, cancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restarted, Is.EqualTo(1 + TransientCollections.VersionReservation), "it starts at the reservation");
            Assert.That((put.Status, put.Version), Is.EqualTo((DataChangeStatus.Done, restarted + 1)));
            Assert.That(mesh.Nodes.Select(n => n.GetItems("@sessions")!.Select(i => i.Key)), Has.All.EqualTo(new[] { "c" }));
            Assert.That(mesh.Nodes.Select(n => n.GetItems("orders")?.Count), Has.All.EqualTo(2), "a plain collection keeps its data");
        }
    }

    [Test]
    public async Task Old_delete_markers_are_dropped_for_good_and_a_node_back_later_gets_a_full_copy(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(3, TimeSpan.FromMilliseconds(800), cancellationToken, "orders");
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var away = Enumerable.Range(1, 2).Last(i => mesh[i] != master);
        var other = Enumerable.Range(0, 3).Single(i => i != away && mesh[i] != master);
        await master.PutManyAsync("orders", [Item("a", "1"), Item("b", "1"), Item("c", "1")], cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);

        // One node misses the delete; the others drop its marker once it is older than the retention.
        await mesh.StopAsync(away);
        Assert.That((await master.DeleteAsync("orders", "a", cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        Assert.That((await master.PutAsync("orders", Item("d", "1"), cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        Assert.That(master.GetStoredEntry("orders", "a")!.IsDeleted, Is.True, "a marker at first");
        var others = new[] { master, mesh[other] };
        await TestMesh.WaitUntilAsync(
            () => others.All(n => n.GetDataVersion("orders") == 3 && n.GetStoredEntry("orders", "a") is null && n.GetStore("orders")!.BaseVersion >= 2),
            cancellationToken);

        // Behind the purge: a full copy (b, c, d), not the changes since v1 (a's marker, d).
        mesh.StartAgain(away);
        await WaitForDataAsync(mesh, "orders", 3, cancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[away].EntriesSynced, Is.EqualTo(3));
            Assert.That(mesh[away].GetStoredEntry("orders", "a"), Is.Null);
            Assert.That(mesh[away].GetItem("orders", "d"), Is.EqualTo(Item("d", "1")));
            Assert.That(mesh[away].GetStore("orders")!.BaseVersion, Is.GreaterThanOrEqualTo(2));
        }

        // Away for less than the retention: only the changes.
        mesh[away].Deactivate();
        await TestMesh.WaitForStateAsync(master, mesh[away].Self, NodeState.Disabled, cancellationToken);
        await master.PutAsync("orders", Item("e", "1"), cancellationToken);
        var synced = mesh[away].EntriesSynced;
        mesh[away].Activate();
        await WaitForDataAsync(mesh, "orders", 4, cancellationToken);
        Assert.That(mesh[away].EntriesSynced - synced, Is.EqualTo(1));

        // The purge was saved: a restarted node does not bring the marker back.
        await mesh.RestartAsync(other);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[other].GetStoredEntry("orders", "a"), Is.Null);
            Assert.That(mesh[other].GetStore("orders")!.BaseVersion, Is.GreaterThanOrEqualTo(2));
            Assert.That(mesh[other].GetItem("orders", "b"), Is.EqualTo(Item("b", "1")));
        }
    }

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

        StoredCollection saved;
        using (var storage = Open(Path.GetDirectoryName(CollectionsDirectory(mesh, mesh[rank]))!))
        {
            saved = storage.LoadCollections().Single(c => c.Name == "orders");
        }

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
        // "orders" is added to a live mesh: new and empty, with no file until its first change (the first collection of
        // a new mesh is taken over by its master, which saves its lineage at once).
        await using var mesh = await StartAsync(3, cancellationToken, "first", "orders");
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        // A directory where the master's file goes makes its save fail.
        var blocker = Path.Combine(CollectionsDirectory(mesh, master), JsonFileMeshStorage.FileNameOf("orders") + Extension);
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

public class LogFileMeshStorageTests
{
    private string directory = null!;

    [SetUp]
    public void SetUp() => directory = TempDirectory.Create();

    [TearDown]
    public void TearDown() => TempDirectory.Delete(directory);

    private static DataItem Item(string key, string value) => new(key, [1, 2], Encoding.UTF8.GetBytes(value));

    private static readonly LineageSegment[] Lineage = [new(new NodeAddress(IPAddress.Loopback, 6100), 1)];

    [Test]
    public void Changes_are_appended_and_reloaded_into_one_copy()
    {
        using (var storage = new LogFileMeshStorage(directory))
        {
            storage.SaveCollection(new StoredCollection("orders", 1, 1, Lineage, [new DataEntry("a", 1, Item("a", "1")), new DataEntry("b", 1, Item("b", "1"))]));
            storage.SaveChanges(new StoredCollection("orders", 2, 1, Lineage, [new DataEntry("a", 2, Item("a", "2")), new DataEntry("b", 2, null)]), () => throw new AssertionException("no whole copy"));
            storage.SaveChanges(new StoredCollection("orders", 3, 1, Lineage, [new DataEntry("c", 3, Item("c", "3")), new DataEntry("a", 1, Item("a", "old"))]), () => throw new AssertionException("no whole copy"));
            storage.SaveChanges(new StoredCollection("users", 1, 0, Lineage, [new DataEntry("u", 1, Item("u", "1"))]), () => throw new AssertionException("no whole copy"));
        }

        var path = new LogFileMeshStorage(directory).PathOf("orders");
        var before = new FileInfo(path).Length;
        IReadOnlyList<StoredCollection> loaded;
        using (var storage = new LogFileMeshStorage(directory))
        {
            loaded = storage.LoadCollections();
        }

        var orders = loaded.Single(c => c.Name == "orders");
        using (Assert.EnterMultipleScope())
        {
            Assert.That((orders.Version, orders.BaseVersion, orders.Lineage), Is.EqualTo((3L, 1L, Lineage)));
            Assert.That(orders.Entries, Is.EquivalentTo(new[] { new DataEntry("a", 2, Item("a", "2")), new DataEntry("b", 2, null), new DataEntry("c", 3, Item("c", "3")) }), "an older entry does not win");
            Assert.That(loaded.Single(c => c.Name == "users").Entries.Single().Key, Is.EqualTo("u"), "a first save may be a change");
            Assert.That(new FileInfo(path).Length, Is.LessThan(before), "compacted at load");
        }
    }

    [Test]
    public void A_record_cut_short_at_the_end_is_dropped_and_other_damage_reported()
    {
        string path;
        using (var storage = new LogFileMeshStorage(directory))
        {
            storage.SaveCollection(new StoredCollection("orders", 1, 1, Lineage, [new DataEntry("a", 1, Item("a", "1"))]));
            storage.SaveChanges(new StoredCollection("orders", 2, 1, Lineage, [new DataEntry("b", 2, Item("b", "2"))]), () => []);
            path = storage.PathOf("orders");
        }

        var whole = File.ReadAllBytes(path);
        File.WriteAllBytes(path, whole[..^3]);
        StoredCollection torn;
        using (var storage = new LogFileMeshStorage(directory))
        {
            torn = storage.LoadCollections().Single();
        }

        var damaged = (byte[])whole.Clone();
        damaged[^5] ^= 0xFF;
        damaged[12] ^= 0xFF;
        File.WriteAllBytes(path, damaged);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((torn.Version, torn.Entries.Select(e => e.Key)), Is.EqualTo((1L, new[] { "a" })), "the last change never completed");
            Assert.That(() => new LogFileMeshStorage(directory).LoadCollections(), Throws.InstanceOf<InvalidDataException>());
        }
    }

    [Test]
    public void A_whole_copy_replaces_the_log_and_a_removal_deletes_it()
    {
        using var storage = new LogFileMeshStorage(directory);
        storage.SaveChanges(new StoredCollection("orders", 1, 0, Lineage, [new DataEntry("a", 1, Item("a", "1"))]), () => []);
        storage.SaveCollection(new StoredCollection("orders", 5, 5, Lineage, [.. Enumerable.Range(0, 70_000).Select(i => new DataEntry($"k{i}", 5, Item($"k{i}", "v")))]));
        storage.SaveChanges(new StoredCollection("orders", 6, 5, Lineage, [new DataEntry("k0", 6, null)]), () => []);
        storage.SaveChanges(new StoredCollection("gone", 1, 0, Lineage, []), () => []);
        storage.DeleteCollection("gone");

        var loaded = storage.LoadCollections();
        var orders = loaded.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((orders.Name, orders.Version, orders.BaseVersion), Is.EqualTo(("orders", 6L, 5L)));
            Assert.That(orders.Entries, Has.Count.EqualTo(70_000), "over several records");
            Assert.That(orders.Entries.Single(e => e.Key == "k0").IsDeleted, Is.True);
            Assert.That(orders.Entries.Any(e => e.Key == "a"), Is.False);
        }
    }
}
