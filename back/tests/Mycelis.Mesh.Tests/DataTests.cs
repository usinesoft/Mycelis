using System.Diagnostics;
using System.Text;

namespace Mycelis.Mesh.Tests;

public class MemoryCollectionStoreTests
{
    private static DataItem Item(string? key, string value, params long[] indexes) => new(key, indexes, Encoding.UTF8.GetBytes(value));

    private static DataOperation Put(string? key, string value, params long[] indexes) => DataOperation.Put(Item(key, value, indexes));

    [Test]
    public void Changes_raise_the_version_by_one_and_entries_record_it()
    {
        var store = new MemoryCollectionStore();
        store.Apply([Put("a", "1")], 1);
        store.Apply([Put("b", "2", 7, 8)], 2);
        store.Apply([Put("a", "3")], 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Version, Is.EqualTo(3));
            Assert.That(store.Count, Is.EqualTo(2));
            Assert.That(store.Get("a"), Is.EqualTo(new DataEntry("a", 3, Item("a", "3"))));
            Assert.That(store.Get("b")!.Item!.Indexes, Is.EqualTo(new long[] { 7, 8 }));
            Assert.That(store.Get("c"), Is.Null);
        }
    }

    [Test]
    public void A_full_copy_built_aside_replaces_the_content_only_when_committed()
    {
        var store = new MemoryCollectionStore();
        store.Apply([DataOperation.Put(Item("a", "1"))], 1);
        using (var dropped = store.BeginLoad(5, 3))
        {
            dropped.AddEntry(new DataEntry("b", 4, Item("b", "2")));
        }

        Assert.That((store.Version, store.Items.Select(e => e.Key)), Is.EqualTo((1L, new[] { "a" })));
        using (var load = store.BeginLoad(5, 3))
        {
            load.AddEntry(new DataEntry("b", 4, Item("b", "2")));
            load.AddEntry(new DataEntry("c", 5, null));
            load.AddEntry(new DataEntry("d", 2, null));
            Assert.That(() => load.AddEntry(new DataEntry("b", 5, Item("b", "3"))), Throws.ArgumentException, "a key twice");
            load.Commit();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That((store.Version, store.BaseVersion, store.Count), Is.EqualTo((5L, 3L, 1)));
            Assert.That(store.Entries, Is.EquivalentTo(new[] { new DataEntry("b", 4, Item("b", "2")), new DataEntry("c", 5, null) }), "the marker at or below the base left out");
        }
    }

    [Test]
    public void A_change_must_make_the_next_version()
    {
        var store = new MemoryCollectionStore();
        store.Apply([Put("a", "1")], 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => store.Apply([Put("a", "2")], 1), Throws.ArgumentException, "same version");
            Assert.That(() => store.Apply([Put("a", "2")], 3), Throws.ArgumentException, "gap");
            Assert.That(store.Version, Is.EqualTo(1));
        }
    }

    [Test]
    public void A_change_is_all_or_nothing()
    {
        var store = new MemoryCollectionStore();
        store.Apply([Put("a", "1"), Put("b", "2"), Put("a", "3")], 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((store.Version, store.Count), Is.EqualTo((1L, 2)));
            Assert.That(store.Get("a")!.Item, Is.EqualTo(Item("a", "3")), "operations apply in order");
            Assert.That(store.CanPut(Item(null, "x")), Is.False, "the test store needs a key");
            Assert.That(() => store.Apply([Put("c", "1"), Put(null, "x")], 2), Throws.ArgumentException);
            Assert.That(() => store.Apply([], 2), Throws.ArgumentException);
            Assert.That((store.Version, store.Get("c")), Is.EqualTo((1L, (DataEntry?)null)), "nothing stored");
        }
    }

    [Test]
    public void A_delete_leaves_a_marker_with_its_version()
    {
        var store = new MemoryCollectionStore();
        store.Apply([Put("a", "1"), Put("b", "2")], 1);
        store.Apply([DataOperation.Delete("a")], 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((store.Version, store.Count), Is.EqualTo((2L, 1)));
            Assert.That(store.Get("a"), Is.Null);
            Assert.That(store.GetEntry("a"), Is.EqualTo(new DataEntry("a", 2, null)));
            Assert.That(store.Items.Select(e => e.Key), Is.EqualTo(new[] { "b" }));
            Assert.That(store.Entries, Has.Count.EqualTo(2));
            Assert.That(store.ChangesSince(1), Is.EqualTo(new[] { new DataEntry("a", 2, null) }));
        }
    }

    [Test]
    public void Catch_up_applies_only_newer_entries_markers_included()
    {
        var master = new MemoryCollectionStore();
        var replica = new MemoryCollectionStore();
        master.Apply([Put("a", "1"), Put("b", "1")], 1);
        replica.Apply([Put("a", "1"), Put("b", "1")], 1);
        master.Apply([Put("a", "2")], 2);
        master.Apply([DataOperation.Delete("b"), Put("c", "3")], 3);

        var changes = master.ChangesSince(replica.Version);
        replica.CatchUp(changes, master.Version);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Select(e => e.Key), Is.EquivalentTo(new[] { "a", "b", "c" }));
            Assert.That(replica.Version, Is.EqualTo(3));
            Assert.That(replica.Entries, Is.EquivalentTo(master.Entries));
            Assert.That(replica.Count, Is.EqualTo(2));
            Assert.That(() => replica.CatchUp([], 2), Throws.InstanceOf<ArgumentOutOfRangeException>(), "a catch-up never goes back");
        }
    }

    [Test]
    public void Load_replaces_the_content_and_version()
    {
        var store = new MemoryCollectionStore();
        store.Apply([Put("old", "1")], 1);

        store.Load([new DataEntry("a", 3, Item("a", "1")), new DataEntry("b", 9, null)], 9, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((store.Version, store.BaseVersion, store.Count), Is.EqualTo((9L, 3L, 1)));
            Assert.That(store.Entries.Select(e => e.Key), Is.EquivalentTo(new[] { "a", "b" }));
            Assert.That(store.GetEntry("old"), Is.Null);
        }
    }

    [Test]
    public void A_feed_replaces_everything_with_one_version_and_drops_the_markers()
    {
        var store = new MemoryCollectionStore();
        store.Apply([Put("a", "1"), Put("b", "1")], 1);
        store.Apply([DataOperation.Delete("b")], 2);

        using (var feed = store.BeginFeed(3))
        {
            feed.Add(Item("a", "2"));
            feed.Add(Item("c", "3"));
            Assert.That((store.Version, store.Get("a")!.Item), Is.EqualTo((2L, Item("a", "1"))), "the current content stays until the switch");
            feed.Commit();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That((store.Version, store.BaseVersion, store.Count), Is.EqualTo((3L, 3L, 2)));
            Assert.That(store.Entries, Is.EquivalentTo(new[] { new DataEntry("a", 3, Item("a", "2")), new DataEntry("c", 3, Item("c", "3")) }));
            Assert.That(store.GetEntry("b"), Is.Null, "no marker survives a feed");
            Assert.That((store.HasChangesSince(2), store.HasChangesSince(3)), Is.EqualTo((false, true)), "only from the feed on");
        }
    }

    [Test]
    public void A_feed_that_is_not_committed_changes_nothing()
    {
        var store = new MemoryCollectionStore();
        store.Apply([Put("a", "1")], 1);

        using (var feed = store.BeginFeed(2))
        {
            feed.Add(Item("z", "9"));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That((store.Version, store.BaseVersion), Is.EqualTo((1L, 0L)));
            Assert.That(store.Items.Select(e => e.Key), Is.EqualTo(new[] { "a" }));
            Assert.That(() => store.BeginFeed(1), Throws.ArgumentException, "a feed makes a newer version");
            Assert.That(store.BeginFeed(5).Version, Is.EqualTo(5), "a replica may jump to the master's version");
        }
    }

    [Test]
    public void Feed_content_checks()
    {
        var store = new MemoryCollectionStore();
        store.Apply([Put("a", "1", 0), Put("b", "2", 1)], 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.CanFeed([Item("a", "1"), Item("a", "2")]), Is.False, "a key twice");
            Assert.That(store.CanFeed([Item(null, "1")]), Is.False);
            Assert.That(store.CanFeed([]), Is.True, "an empty feed empties the collection");
            Assert.That(store.HasSameContent([Item("b", "2", 1), Item("a", "1", 0)]), Is.True, "order of the list does not matter");
            Assert.That(store.HasSameContent([Item("a", "1", 1), Item("b", "2", 0)]), Is.False, "indexes do");
            Assert.That(store.HasSameContent([Item("a", "1", 0)]), Is.False);
        }
    }
}

public class LineageTests
{
    private static readonly NodeAddress A = NodeAddress.Parse("10.0.0.1:6100");
    private static readonly NodeAddress B = NodeAddress.Parse("10.0.0.2:6100");
    private static readonly NodeAddress C = NodeAddress.Parse("10.0.0.3:6100");

    private static LineageSegment[] L(params (NodeAddress Master, long Start)[] segments) => [.. segments.Select(s => new LineageSegment(s.Master, s.Start))];

    [TestCase(0, true, TestName = "Empty data is a prefix of anything")]
    [TestCase(3, false, TestName = "No lineage with a version is not")]
    public void Empty_lineage(long version, bool expected) =>
        Assert.That(MeshNode.IsPrefix([], version, L((A, 1)), 5), Is.EqualTo(expected));

    [Test]
    public void Same_master_behind_is_a_prefix()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MeshNode.IsPrefix(L((A, 1)), 3, L((A, 1)), 7), Is.True);
            Assert.That(MeshNode.IsPrefix(L((A, 1)), 7, L((A, 1)), 7), Is.True);
            Assert.That(MeshNode.IsPrefix(L((A, 1)), 8, L((A, 1)), 7), Is.False, "ahead");
        }
    }

    [Test]
    public void Data_up_to_a_take_over_is_a_prefix_but_not_past_it()
    {
        // A wrote 1..4, B took over at 5.
        var master = L((A, 1), (B, 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MeshNode.IsPrefix(L((A, 1)), 4, master, 9), Is.True, "got all of A's changes");
            Assert.That(MeshNode.IsPrefix(L((A, 1)), 5, master, 9), Is.False, "A made a change B never got");
            Assert.That(MeshNode.IsPrefix(L((A, 1), (B, 5)), 6, master, 9), Is.True);
            Assert.That(MeshNode.IsPrefix(L((A, 1), (C, 5)), 6, master, 9), Is.False, "another master's version 5");
            Assert.That(MeshNode.IsPrefix(L((A, 1), (B, 5), (C, 9)), 9, master, 9), Is.False, "longer lineage");
        }
    }
}

public class DataMessagesTests
{
    private static readonly DataItem Item = new("clé", [1, -2, long.MaxValue], [0, 1, 2, 255]);
    private static readonly NodeAddress Master = NodeAddress.Parse("10.0.0.1:6100");
    private static readonly LineageSegment[] Lineage = [new(Master, 1), new(NodeAddress.Parse("[::1]:7000"), 12)];

    [Test]
    public void Change_and_forward_round_trip()
    {
        DataOperation[] operations = [DataOperation.Put(Item), DataOperation.Delete("gone"), DataOperation.Put(Item with { Key = "b" })];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DataMessages.TryParseChange(DataMessages.SerializeChange("orders", DataChange.Apply(operations)), out var collection, out var parsed), Is.True);
            Assert.That(collection, Is.EqualTo("orders"));
            Assert.That((parsed!.Kind, parsed.Operations), Is.EqualTo((DataChangeKind.Apply, operations)));
            Assert.That(DataMessages.TryParseForward(DataMessages.SerializeForward(5, "orders", DataChange.Apply([DataOperation.Put(Item with { Key = null })])), out var id, out _, out var keyless), Is.True);
            Assert.That((id, keyless!.Operations.Single().Key), Is.EqualTo((5u, (string?)null)));
            Assert.That(DataMessages.TryParseChange(DataMessages.SerializeChange("orders", DataChange.Feed([Item, Item with { Key = "b" }])), out _, out var feed), Is.True);
            Assert.That((feed!.Kind, feed.Items), Is.EqualTo((DataChangeKind.Feed, new[] { Item, Item with { Key = "b" } })));
            Assert.That(DataMessages.TryParseChange(DataMessages.SerializeChange("orders", DataChange.Feed([])), out _, out var empty), Is.True);
            Assert.That(empty!.Operations, Is.Empty);
        }
    }

    [Test]
    public void Result_and_ack_round_trip()
    {
        var result = new DataChangeResult(DataChangeStatus.NotReplicated, 42, Master);
        var ack = DataMessages.SerializeAck(3, DataChangeStatus.Done, 7);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DataMessages.TryParseResult(DataMessages.SerializeResult(result), out var parsed) ? parsed : null, Is.EqualTo(result));
            Assert.That(DataMessages.TryParseResult(DataMessages.SerializeResult(result with { Master = null }), out var noMaster) ? noMaster : null,
                Is.EqualTo(result with { Master = null }));
            Assert.That(DataMessages.TryParseAckBody(ack.AsSpan(sizeof(uint)), out var status, out var version, out var message, out _), Is.True);
            Assert.That((status, version, message), Is.EqualTo((DataChangeStatus.Done, 7L, (string?)null)));
            var rejected = new DataChangeResult(DataChangeStatus.Rejected, 3, result.Master, "not JSON");
            Assert.That(DataMessages.TryParseResult(DataMessages.SerializeResult(rejected), out var parsedRejected) ? parsedRejected : null, Is.EqualTo(rejected));
            var rejectedAck = DataMessages.SerializeAck(1, DataChangeStatus.Rejected, 3, "not JSON");
            Assert.That(DataMessages.TryParseAckBody(rejectedAck.AsSpan(sizeof(uint)), out _, out _, out var reason, out _) ? reason : null, Is.EqualTo("not JSON"));
            var conflict = new DataChangeResult(DataChangeStatus.Conflict, 9, result.Master, Conflict: new DataConflict("clé", 4));
            Assert.That(DataMessages.TryParseResult(DataMessages.SerializeResult(conflict), out var parsedConflict) ? parsedConflict : null, Is.EqualTo(conflict));
            var conflictAck = DataMessages.SerializeAck(1, DataChangeStatus.Conflict, 9, conflict: new DataConflict("k", 0));
            Assert.That(DataMessages.TryParseAckBody(conflictAck.AsSpan(sizeof(uint)), out _, out _, out _, out var parsedAckConflict) ? parsedAckConflict : null,
                Is.EqualTo(new DataConflict("k", 0)));
        }
    }

    [Test]
    public void Conditional_operations_round_trip_and_a_feed_carries_none()
    {
        DataOperation[] operations = [DataOperation.Put(Item, 5), DataOperation.Put(Item, DataOperation.Absent), DataOperation.Delete("k", 7), DataOperation.Delete("k")];
        var forward = DataMessages.SerializeForward(2, "orders", DataChange.Apply(operations));
        var conditionalFeed = DataMessages.SerializeForward(2, "orders", new DataChange(DataChangeKind.Feed, [DataOperation.Put(Item, 5)]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DataMessages.TryParseForward(forward, out _, out _, out var change) ? change.Operations : null, Is.EqualTo(operations));
            Assert.That(DataMessages.TryParseForward(conditionalFeed, out _, out _, out _), Is.False);
            Assert.That(operations.Select(o => o.Unconditional().ExpectedVersion), Is.All.Null);
            Assert.That(() => DataOperation.Put(Item, -1), Throws.InstanceOf<ArgumentOutOfRangeException>());
        }
    }

    [Test]
    public void Replicate_sync_and_snapshot_round_trip()
    {
        DataEntry[] entries = [new("clé", 3, Item), new("other", 12, null)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DataMessages.TryParseReplicate(
                DataMessages.SerializeReplicate(8, "c", 4, Lineage, DataChange.Apply([DataOperation.Put(Item), DataOperation.Delete("x")])),
                out var rid, out var c, out var v, out var rl, out var change), Is.True);
            Assert.That((rid, c, v), Is.EqualTo((8u, "c", 4L)));
            Assert.That(rl, Is.EqualTo(Lineage));
            Assert.That(change!.Operations, Is.EqualTo(new[] { DataOperation.Put(Item), DataOperation.Delete("x") }));
            Assert.That(DataMessages.SerializeReplicateAck(8, true), Is.EqualTo(new byte[] { 8, 0, 0, 0, 1 }));

            Assert.That(DataMessages.TryParseSyncRequest(
                DataMessages.SerializeSyncRequest(9, "c", 3, Lineage, 7, 20), out var id, out var sc, out var sv, out var sl, out var session, out var offset), Is.True);
            Assert.That((id, sc, sv, session, offset), Is.EqualTo((9u, "c", 3L, 7u, 20)));
            Assert.That(sl, Is.EqualTo(Lineage));

            var snapshot = DataMessages.SerializeSnapshotPage(9, 5, 30, "c", SnapshotKind.Changes, 12, 3, Lineage, entries);
            Assert.That(DataMessages.TryParseSnapshotPage(snapshot.AsSpan(sizeof(uint)), out var page), Is.True);
            Assert.That((page!.Collection, page.Kind, page.Version, page.BaseVersion, page.Session, page.Total), Is.EqualTo(("c", SnapshotKind.Changes, 12L, 3L, 5u, 30)));
            Assert.That(page.Lineage, Is.EqualTo(Lineage));
            Assert.That(page.Entries, Is.EqualTo(entries));

            var empty = DataMessages.SerializeSnapshotPage(9, 5, 30, "c", SnapshotKind.Changes, 12, 3, Lineage, []);
            Assert.That(snapshot.Length - empty.Length, Is.EqualTo(entries.Sum(DataMessages.EntrySize)), "EntrySize is the encoded size");
        }
    }

    [Test]
    public void Query_messages_round_trip()
    {
        DataEntry entry = new("clé", 2, Item);
        var result = new DataQueryResult(DataChangeStatus.Done, 8, Master, [entry, new DataEntry("b", 8, Item with { Key = "b" })]);
        var ack = DataMessages.SerializeQueryAck(4, DataChangeStatus.Done, 8, [entry]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DataMessages.TryParseQuery(DataMessages.SerializeQuery(DataQuery.One, "c", "k"), out var query, out var collection, out var key), Is.True);
            Assert.That((query, collection, key), Is.EqualTo((DataQuery.One, "c", "k")));
            Assert.That(DataMessages.TryParseQueryForward(DataMessages.SerializeQueryForward(2, DataQuery.All, "c", null), out var id, out var all, out _, out var none), Is.True);
            Assert.That((id, all, none), Is.EqualTo((2u, DataQuery.All, (string?)null)));

            Assert.That(DataMessages.TryParseQueryResult(DataMessages.SerializeQueryResult(result), out var parsed), Is.True);
            Assert.That((parsed!.Status, parsed.Version, parsed.Master), Is.EqualTo((result.Status, result.Version, result.Master)));
            Assert.That(parsed.Entries, Is.EqualTo(result.Entries));
            Assert.That(DataMessages.TryParseQueryAckBody(ack.AsSpan(sizeof(uint)), out var status, out var version, out var entries), Is.True);
            Assert.That((status, version, entries!.Single()), Is.EqualTo((DataChangeStatus.Done, 8L, entry)));
        }
    }

    [Test]
    public void Malformed_frames_are_rejected()
    {
        var change = DataMessages.SerializeChange("orders", DataChange.Apply([DataOperation.Put(Item)]));
        byte[] feedWithDelete = [.. DataMessages.SerializeChange("orders", DataChange.Apply([DataOperation.Delete("x")]))];
        feedWithDelete[sizeof(ushort) + "orders".Length] = (byte)DataChangeKind.Feed;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DataMessages.TryParseChange(change.AsSpan(..^1), out _, out _), Is.False, "truncated");
            Assert.That(DataMessages.TryParseChange([.. change, 0], out _, out _), Is.False, "trailing byte");
            Assert.That(DataMessages.TryParseReplicate(DataMessages.SerializeReplicate(1, "c", 0, Lineage, DataChange.Apply([DataOperation.Put(Item)])), out _, out _, out _, out _, out _),
                Is.False, "version 0 is not a change");
            Assert.That(DataMessages.TryParseChange(feedWithDelete, out _, out _), Is.False, "a feed holds puts only");
            Assert.That(DataMessages.TryParseSnapshotPage(DataMessages.SerializeSnapshotPage(1, 0, 0, "c", SnapshotKind.Full, 2, 5, [], []).AsSpan(sizeof(uint)), out _),
                Is.False, "a base after the version");
            Assert.That(DataMessages.TryParseSnapshotPage(DataMessages.SerializeSnapshotPage(1, 0, -1, "c", SnapshotKind.Full, 2, 1, [], []).AsSpan(sizeof(uint)), out _),
                Is.False, "a negative total");
            Assert.That(DataMessages.TryParseQuery([1, 1, 0, (byte)'c', 0], out _, out _, out _), Is.False, "trailing byte after an 'all' query");
            Assert.That(DataMessages.TryParseQuery([0, 1, 0, (byte)'c'], out _, out _, out _), Is.False, "'one' query without a key");
            Assert.That(DataMessages.TryParseResult([9, 0, 0, 0, 0, 0, 0, 0, 0, 0], out _), Is.False, "unknown status");
        }
    }
}

/// <summary>Data changes over real loopback sockets.</summary>
[CancelAfter(20_000)]
public class MeshDataReplicationTests
{
    private static DataItem Item(string key, string value) => new(key, [], Encoding.UTF8.GetBytes(value));

    private static async Task<TestMesh> StartWithCollectionAsync(int count, string collection, CancellationToken cancellationToken)
    {
        var mesh = TestMesh.Create(count);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        Assert.That((await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add(collection), cancellationToken)).Status, Is.EqualTo(CollectionChangeStatus.Done));
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion(collection) == 0), cancellationToken);
        return mesh;
    }

    private static Task WaitForDataAsync(TestMesh mesh, string collection, long version, CancellationToken cancellationToken) =>
        TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion(collection) == version), cancellationToken);

    [Test]
    public async Task Put_sent_to_any_node_is_applied_by_the_master_and_replicated(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh[0].Metadata.MasterOf("orders")!;
        var other = mesh.Nodes.First(n => n.Self != master);

        var first = await other.PutAsync("orders", Item("k1", "one"), cancellationToken);
        var second = await other.PutAsync("orders", Item("k1", "two"), cancellationToken);
        var third = await other.PutAsync("orders", Item("k2", "x"), cancellationToken);
        await WaitForDataAsync(mesh, "orders", 3, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new[] { first, second, third }.Select(r => (r.Status, r.Version, r.Master)),
                Is.EqualTo(new[] { (DataChangeStatus.Done, 1L, master), (DataChangeStatus.Done, 2L, master), (DataChangeStatus.Done, 3L, master) }));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "k1")), Is.All.EqualTo(Item("k1", "two")));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "k2")), Is.All.EqualTo(Item("k2", "x")));
        }
    }

    [Test]
    public async Task Unknown_collection_and_refused_item_change_nothing(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(2, "orders", cancellationToken);

        var unknown = await mesh[1].PutAsync("nope", Item("k", "v"), cancellationToken);
        var keyless = await mesh[1].PutAsync("orders", new DataItem(null, [], [1]), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unknown.Status, Is.EqualTo(DataChangeStatus.UnknownCollection));
            Assert.That(keyless.Status, Is.EqualTo(DataChangeStatus.InvalidItem));
            Assert.That(mesh.Nodes.Select(n => n.GetDataVersion("orders")), Is.All.Zero);
        }
    }

    [Test]
    public async Task A_stopped_replica_catches_up_when_it_returns(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var replica = mesh.Nodes.Last(n => n != master && n != mesh[0]);

        replica.Deactivate();
        await TestMesh.WaitForStateAsync(master, replica.Self, NodeState.Disabled, cancellationToken);
        await master.PutAsync("orders", Item("a", "1"), cancellationToken);
        await master.PutAsync("orders", Item("b", "2"), cancellationToken);
        Assert.That(replica.GetDataVersion("orders"), Is.Zero, "a disabled peer gets no changes");

        replica.Activate();
        await WaitForDataAsync(mesh, "orders", 2, cancellationToken);
        Assert.That(replica.GetItem("orders", "b"), Is.EqualTo(Item("b", "2")));
    }

    [Test]
    public async Task A_new_master_takes_the_data_over_and_the_version_keeps_increasing(CancellationToken cancellationToken)
    {
        // "first" goes to rank 0, "orders" to rank 1: the master that stops is not the controller.
        await using var mesh = await StartWithCollectionAsync(3, "first", cancellationToken);
        await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 0), cancellationToken);
        var master = mesh[1];
        Assert.That(mesh[0].Metadata.MasterOf("orders"), Is.EqualTo(master.Self));

        await mesh[0].PutAsync("orders", Item("a", "1"), cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);

        // The master stops: the controller moves the collection to an active node, which keeps the data.
        master.Deactivate();
        await TestMesh.WaitUntilAsync(() => mesh[0].Metadata.MasterOf("orders") is { } m && m != master.Self, cancellationToken);
        var next = await mesh[0].PutAsync("orders", Item("b", "2"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((next.Status, next.Version), Is.EqualTo((DataChangeStatus.Done, 2L)));
            Assert.That(next.Master, Is.Not.EqualTo(master.Self));
        }

        // Back, the old master becomes a replica of the new one.
        master.Activate();
        await TestMesh.WaitUntilAsync(() => master.GetItem("orders", "b") is not null, cancellationToken);
        Assert.That(master.GetItem("orders", "a"), Is.EqualTo(Item("a", "1")));
    }

    [Test]
    public async Task Put_many_is_one_version_replicated_everywhere_and_all_or_nothing(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        DataItem[] batch = [.. Enumerable.Range(0, 500).Select(i => Item($"k{i}", $"v{i}"))];

        var result = await mesh[2].PutManyAsync("orders", batch, cancellationToken);
        var refused = await mesh[2].PutManyAsync("orders", [Item("x", "1"), new DataItem(null, [], [1])], cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((result.Status, result.Version), Is.EqualTo((DataChangeStatus.Done, 1L)));
            Assert.That((refused.Status, refused.Version), Is.EqualTo((DataChangeStatus.InvalidItem, 1L)));
            Assert.That(mesh.Nodes.Select(n => n.DataStatus.Single().Count), Is.All.EqualTo(500));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "k499")), Is.All.EqualTo(Item("k499", "v499")));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "x")), Is.All.Null);
        }
    }

    [Test]
    public async Task Concurrent_puts_are_committed_together_and_a_refused_one_fails_alone(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));

        // While the first change waits for its replica, the others queue up and go together in the next ones.
        var puts = Enumerable.Range(0, 100).Select(i => master.PutAsync("orders", Item($"k{i}", $"v{i}"), cancellationToken)).ToList();
        var refused = master.PutManyAsync("orders", [Item("bad", "1"), new DataItem(null, [], [1])], cancellationToken);
        var empty = master.ApplyAsync("orders", [], cancellationToken);
        var results = await Task.WhenAll(puts);
        var last = results.Max(r => r.Version);
        await WaitForDataAsync(mesh, "orders", last, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Select(r => r.Status), Is.All.EqualTo(DataChangeStatus.Done));
            Assert.That(last, Is.LessThan(50), "far fewer versions than puts");
            Assert.That(results.GroupBy(r => r.Version).Max(g => g.Count()), Is.GreaterThan(1), "puts committed together share a version");
            Assert.That((await refused).Status, Is.EqualTo(DataChangeStatus.InvalidItem));
            Assert.That((await empty).Status, Is.EqualTo(DataChangeStatus.InvalidItem));
            Assert.That(mesh.Nodes.Select(n => n.DataStatus.Single().Count), Is.All.EqualTo(100));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "k99")), Is.All.EqualTo(Item("k99", "v99")));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "bad")), Is.All.Null, "all or nothing per request");
        }
    }

    [Test]
    public async Task Each_operation_is_one_data_frame_per_hop(CancellationToken cancellationToken)
    {
        // "first" goes to rank 0 and "orders" to rank 1, so rank 2 routes to a master that is not the controller.
        await using var mesh = await StartWithCollectionAsync(3, "first", cancellationToken);
        await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 0), cancellationToken);
        var (master, router, replica) = (mesh[1], mesh[2], mesh[0]);
        Assert.That(mesh[0].Metadata.MasterOf("orders"), Is.EqualTo(master.Self));

        MessageKind[] kinds = [MessageKind.DataPutForward, MessageKind.DataPutAck, MessageKind.DataReplicate, MessageKind.DataReplicateAck,
            MessageKind.DataQueryForward, MessageKind.DataQueryAck, MessageKind.DataSyncRequest, MessageKind.DataSnapshot];
        Dictionary<(MeshNode, MessageKind), long> Snapshot() => mesh.Nodes.SelectMany(n => kinds.Select(k => (n, k))).ToDictionary(p => p, p => p.n.FramesSent(p.k));
        long Sent(Dictionary<(MeshNode, MessageKind), long> before, MeshNode node, MessageKind kind) => node.FramesSent(kind) - before[(node, kind)];
        long Total(Dictionary<(MeshNode, MessageKind), long> before) => mesh.Nodes.Sum(n => kinds.Sum(k => Sent(before, n, k)));

        var before = Snapshot();
        await router.PutManyAsync("orders", [.. Enumerable.Range(0, 200).Select(i => Item($"k{i}", "v"))], cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);
        await TestMesh.WaitUntilAsync(() => Total(before) >= 6, cancellationToken); // The second replica's ack may come after the answer.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Sent(before, router, MessageKind.DataPutForward), Is.EqualTo(1), "router -> master: one forward for 200 items");
            Assert.That(Sent(before, master, MessageKind.DataPutAck), Is.EqualTo(1));
            Assert.That(Sent(before, master, MessageKind.DataReplicate), Is.EqualTo(2), "one change frame per peer");
            Assert.That(Sent(before, router, MessageKind.DataReplicateAck) + Sent(before, replica, MessageKind.DataReplicateAck), Is.EqualTo(2), "one confirmation per peer");
            Assert.That(Total(before), Is.EqualTo(6), "no sync or other data frame");
        }

        before = Snapshot();
        var all = await router.GetAllAsync("orders", cancellationToken);
        var one = await router.GetOneAsync("orders", "k7", cancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((all.Items.Count, one.Item?.Key), Is.EqualTo((200, "k7")));
            Assert.That(Sent(before, router, MessageKind.DataQueryForward), Is.EqualTo(2), "one per read");
            Assert.That(Sent(before, master, MessageKind.DataQueryAck), Is.EqualTo(2), "200 items come back in one frame");
            Assert.That(Total(before), Is.EqualTo(4));
            Assert.That(Sent(before, replica, MessageKind.DataQueryForward), Is.Zero);
        }
    }

    [Test]
    public async Task Reads_are_routed_to_the_master(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var replica = mesh.Nodes.Last(n => n != master);
        await master.PutManyAsync("orders", [Item("a", "1"), Item("b", "2")], cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);

        // The replica stops getting changes; reads through it still see the master's data.
        replica.Deactivate();
        await TestMesh.WaitForStateAsync(master, replica.Self, NodeState.Disabled, cancellationToken);
        await master.PutAsync("orders", Item("a", "changed"), cancellationToken);

        var one = await replica.GetOneAsync("orders", "a", cancellationToken);
        var missing = await replica.GetOneAsync("orders", "zz", cancellationToken);
        var all = await replica.GetAllAsync("orders", cancellationToken);
        var unknown = await replica.GetAllAsync("nope", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replica.GetItem("orders", "a"), Is.EqualTo(Item("a", "1")), "the replica's own copy is behind");
            Assert.That((one.Status, one.Version, one.Master, one.Item), Is.EqualTo((DataChangeStatus.Done, 2L, master.Self, Item("a", "changed"))));
            Assert.That((missing.Status, missing.Item), Is.EqualTo((DataChangeStatus.Done, (DataItem?)null)));
            Assert.That(all.Items.OrderBy(i => i.Key), Is.EqualTo(new[] { Item("a", "changed"), Item("b", "2") }));
            Assert.That(unknown.Status, Is.EqualTo(DataChangeStatus.UnknownCollection));
        }
    }

    [Test]
    public async Task Get_all_over_the_message_limit_is_refused_not_split(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(2, "orders", cancellationToken);
        var limit = (int)TestMesh.Options.MaxMessageSize;
        await mesh[0].PutManyAsync("orders", [Item("a", new string('x', limit / 2))], cancellationToken);
        await mesh[0].PutManyAsync("orders", [Item("b", new string('y', limit / 2))], cancellationToken);

        var all = await mesh[1].GetAllAsync("orders", cancellationToken);
        var one = await mesh[1].GetOneAsync("orders", "a", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((all.Status, all.Items), Is.EqualTo((DataChangeStatus.TooLarge, Array.Empty<DataItem>())));
            Assert.That(one.Status, Is.EqualTo(DataChangeStatus.Done));
        }
    }

    [Test]
    public async Task Client_puts_through_any_node(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        await using var client = new MeshClient([mesh[2].Self], new MeshClientOptions { ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3) });

        var result = await client.PutAsync(" orders ", Item("k", "v"), cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((result.Status, result.Version, result.Master), Is.EqualTo((DataChangeStatus.Done, 1L, mesh[0].Metadata.MasterOf("orders"))));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "k")), Is.All.EqualTo(Item("k", "v")));
        }
    }

    [Test]
    public async Task Deletes_replicate_and_a_returning_replica_gets_only_the_newer_entries(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var replica = mesh.Nodes.Last(n => n != master);
        await master.PutManyAsync("orders", [.. Enumerable.Range(0, 100).Select(i => Item($"k{i}", "v"))], cancellationToken);
        var deleted = await master.DeleteAsync("orders", "k0", cancellationToken);
        await WaitForDataAsync(mesh, "orders", 2, cancellationToken);
        Assert.That((deleted.Status, mesh.Nodes.Select(n => n.GetItem("orders", "k0"))), Is.EqualTo((DataChangeStatus.Done, new DataItem?[] { null, null, null })));

        replica.Deactivate();
        await TestMesh.WaitForStateAsync(master, replica.Self, NodeState.Disabled, cancellationToken);
        await master.DeleteAsync("orders", "k1", cancellationToken);
        await master.PutAsync("orders", Item("k2", "changed"), cancellationToken);
        var synced = replica.EntriesSynced;

        replica.Activate();
        await WaitForDataAsync(mesh, "orders", 4, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replica.EntriesSynced - synced, Is.EqualTo(2), "only k1's delete marker and k2");
            Assert.That(replica.GetEntry("orders", "k1"), Is.Null);
            Assert.That(replica.GetItem("orders", "k2"), Is.EqualTo(Item("k2", "changed")));
            Assert.That(mesh.Nodes.Select(n => n.DataStatus.Single().Count), Is.All.EqualTo(98));
        }
    }

    private static DataItem[] LargeItems(string prefix, int count) =>
        [.. Enumerable.Range(0, count).Select(i => Item($"{prefix}{i}", new string('v', 1000)))];

    [Test]
    public async Task A_catch_up_larger_than_a_frame_comes_in_pages(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var replica = mesh.Nodes.Last(n => n != master);
        replica.Deactivate();
        await TestMesh.WaitForStateAsync(master, replica.Self, NodeState.Disabled, cancellationToken);
        for (var batch = 0; batch < 4; batch++)
        {
            Assert.That((await master.PutManyAsync("orders", LargeItems($"b{batch}-", 500), cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        }

        var synced = replica.EntriesSynced;
        var frames = master.FramesSent(MessageKind.DataSnapshot);
        replica.Activate();
        await WaitForDataAsync(mesh, "orders", 4, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replica.EntriesSynced - synced, Is.EqualTo(2000), "the changes, about 2 MB: twice MaxMessageSize");
            Assert.That(master.FramesSent(MessageKind.DataSnapshot) - frames, Is.GreaterThanOrEqualTo(2000 * 1000 / TestMesh.Options.SyncPageSize));
            Assert.That(replica.DataStatus.Single().Count, Is.EqualTo(2000));
            Assert.That(replica.GetItem("orders", "b3-499"), Is.EqualTo(LargeItems("b3-", 500)[^1]));
            Assert.That(master.SyncSessionCount, Is.Zero, "the last page ends the session");
        }
    }

    [Test]
    public async Task A_full_copy_larger_than_a_frame_comes_in_pages(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var replica = mesh.Nodes.Last(n => n != master);
        await master.PutAsync("orders", Item("old", "gone"), cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);
        replica.Deactivate();
        await TestMesh.WaitForStateAsync(master, replica.Self, NodeState.Disabled, cancellationToken);
        Assert.That((await master.FeedAsync("orders", LargeItems("f", 500), cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        for (var batch = 0; batch < 2; batch++)
        {
            Assert.That((await master.PutManyAsync("orders", LargeItems($"b{batch}-", 500), cancellationToken)).Status, Is.EqualTo(DataChangeStatus.Done));
        }

        var synced = replica.EntriesSynced;
        replica.Activate();
        await WaitForDataAsync(mesh, "orders", 4, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replica.EntriesSynced - synced, Is.EqualTo(1500), "a full copy (the replica is older than the feed): 1.5 MB");
            Assert.That(replica.GetEntry("orders", "old"), Is.Null);
            Assert.That(replica.DataStatus.Single().Count, Is.EqualTo(1500));
            Assert.That(master.SyncSessionCount, Is.Zero);
        }
    }

    private static MeshClient FeedClient(TestMesh mesh) =>
        new([mesh[0].Self], new MeshClientOptions { FeedPageSize = 64 * 1024, MaxMessageSize = TestMesh.Options.MaxMessageSize, HealthCheckInterval = TimeSpan.Zero });

    [Test]
    public async Task A_feed_larger_than_a_frame_is_streamed_in_pages_and_replicated(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        await master.PutAsync("orders", Item("old", "gone"), cancellationToken);
        await using var client = FeedClient(mesh);
        var items = LargeItems("f", 1500);
        var frames = master.FramesSent(MessageKind.DataReplicate);

        var result = await client.FeedStreamAsync("orders", items, cancellationToken);
        await WaitForDataAsync(mesh, "orders", 2, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((result.Status, result.Version), Is.EqualTo((DataChangeStatus.Done, 2L)), "1.5 MB: over MaxMessageSize");
            Assert.That(master.FramesSent(MessageKind.DataReplicate) - frames, Is.GreaterThanOrEqualTo(2 * (1 + (1500 * 1000 / (64 * 1024)))), "every page and the commit to both replicas");
            foreach (var node in mesh.Nodes)
            {
                Assert.That(node.DataStatus.Single().Count, Is.EqualTo(1500), node.Self.ToString());
                Assert.That(node.GetEntry("orders", "old"), Is.Null, node.Self.ToString());
                Assert.That(node.GetEntry("orders", "f1499"), Is.EqualTo(new DataEntry("f1499", 2, items[^1])), node.Self.ToString());
            }
        }

        // The collection's changes go on after it.
        Assert.That((await client.PutAsync("orders", Item("after", "x"), cancellationToken)).Version, Is.EqualTo(3));
    }

    [Test]
    public async Task A_streamed_feed_with_a_key_twice_changes_nothing(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        await mesh[0].PutAsync("orders", Item("old", "kept"), cancellationToken);
        await using var client = FeedClient(mesh);

        var result = await client.FeedStreamAsync("orders", [.. LargeItems("f", 300), .. LargeItems("f", 1)], cancellationToken);
        var after = await client.PutAsync("orders", Item("after", "x"), cancellationToken);
        await WaitForDataAsync(mesh, "orders", 2, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(DataChangeStatus.InvalidItem), "f0 fed twice, in the last page");
            Assert.That((after.Status, after.Version), Is.EqualTo((DataChangeStatus.Done, 2L)), "no version made by the feed");
            Assert.That(mesh.Nodes.Select(n => n.DataStatus.Single().Count), Is.All.EqualTo(2));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "old")), Is.All.EqualTo(Item("old", "kept")));
        }
    }

    [Test]
    public async Task A_streamed_feed_its_sender_abandons_expires_and_changes_go_on(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        await mesh[0].PutAsync("orders", Item("old", "kept"), cancellationToken);
        await using var client = FeedClient(mesh);

        static IEnumerable<DataItem> Broken()
        {
            foreach (var item in LargeItems("f", 300))
            {
                yield return item;
            }

            throw new InvalidOperationException("The source failed.");
        }

        Assert.That(async () => await client.FeedStreamAsync("orders", Broken(), cancellationToken), Throws.InstanceOf<InvalidOperationException>());

        // Held by the feed until it expires (FeedSessionTimeout), then applied.
        var started = Stopwatch.GetTimestamp();
        var after = await client.PutAsync("orders", Item("after", "x"), cancellationToken);
        await WaitForDataAsync(mesh, "orders", 2, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((after.Status, after.Version), Is.EqualTo((DataChangeStatus.Done, 2L)));
            Assert.That(Stopwatch.GetElapsedTime(started), Is.GreaterThan(TestMesh.Options.FeedSessionTimeout / 2));
            Assert.That(mesh.Nodes.Select(n => n.DataStatus.Single().Count), Is.All.EqualTo(2));
            Assert.That(mesh.Nodes.Select(n => n.GetEntry("orders", "f0")), Is.All.Null);
        }
    }

    [Test]
    public async Task A_change_no_replica_confirms_is_reported_not_replicated(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(2, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var replica = mesh.Nodes.Single(n => n != master);

        replica.Deactivate();
        await TestMesh.WaitForStateAsync(master, replica.Self, NodeState.Disabled, cancellationToken);
        var result = await master.PutAsync("orders", Item("a", "1"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((result.Status, result.Version), Is.EqualTo((DataChangeStatus.NotReplicated, 1L)));
            Assert.That(master.GetItem("orders", "a"), Is.EqualTo(Item("a", "1")), "the master keeps it");
        }
    }

    [Test]
    public async Task A_new_master_that_is_behind_catches_up_before_serving(CancellationToken cancellationToken)
    {
        // "first" goes to rank 0, "orders" to rank 1; rank 2 masters nothing.
        await using var mesh = await StartWithCollectionAsync(3, "first", cancellationToken);
        await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 0), cancellationToken);
        var (controller, master, behind) = (mesh[0], mesh[1], mesh[2]);
        Assert.That(controller.Metadata.MasterOf("orders"), Is.EqualTo(master.Self));

        // Rank 2 misses two changes; only rank 0 gets them.
        behind.Deactivate();
        await TestMesh.WaitForStateAsync(master, behind.Self, NodeState.Disabled, cancellationToken);
        await master.PutAsync("orders", Item("a", "1"), cancellationToken);
        await master.PutAsync("orders", Item("b", "2"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => controller.GetDataVersion("orders") == 2, cancellationToken);

        // The master stops and rank 2 returns: "orders" moves to rank 2 (the least loaded), still at version 0.
        master.Deactivate();
        await TestMesh.WaitForStateAsync(controller, master.Self, NodeState.Disabled, cancellationToken);
        behind.Activate();
        await TestMesh.WaitUntilAsync(() => controller.Metadata.MasterOf("orders") == behind.Self, cancellationToken);
        var next = await controller.PutAsync("orders", Item("c", "3"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((next.Status, next.Version, next.Master), Is.EqualTo((DataChangeStatus.Done, 3L, behind.Self)), "version 3, not 1");
            Assert.That(behind.GetItem("orders", "a"), Is.EqualTo(Item("a", "1")));
            Assert.That(controller.GetItem("orders", "c"), Is.EqualTo(Item("c", "3")));
        }
    }

    [Test]
    public async Task A_feed_replaces_the_content_everywhere_as_one_version(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var router = mesh.Nodes.First(n => n.Self != mesh[0].Metadata.MasterOf("orders"));
        await router.PutManyAsync("orders", [Item("a", "1"), Item("b", "1")], cancellationToken);
        await router.DeleteAsync("orders", "b", cancellationToken);

        var fed = await router.FeedAsync("orders", [Item("c", "3"), Item("a", "2")], cancellationToken);
        await WaitForDataAsync(mesh, "orders", 3, cancellationToken);
        var again = await router.FeedAsync("orders", [Item("a", "2"), Item("c", "3")], cancellationToken);
        var twice = await router.FeedAsync("orders", [Item("a", "1"), Item("a", "2")], cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((fed.Status, fed.Version), Is.EqualTo((DataChangeStatus.Done, 3L)));
            Assert.That(mesh.Nodes.Select(n => (n.GetEntry("orders", "a"), n.GetEntry("orders", "c"))),
                Is.All.EqualTo((new DataEntry("a", 3, Item("a", "2")), new DataEntry("c", 3, Item("c", "3")))), "every item has the feed's version");
            Assert.That(mesh.Nodes.Select(n => n.GetEntry("orders", "b")), Is.All.Null, "the delete marker is gone");
            Assert.That((again.Status, again.Version), Is.EqualTo((DataChangeStatus.Unchanged, 3L)), "same content, no version");
            Assert.That((twice.Status, twice.Version), Is.EqualTo((DataChangeStatus.InvalidItem, 3L)));
        }

        var emptied = await router.FeedAsync("orders", [], cancellationToken);
        await WaitForDataAsync(mesh, "orders", 4, cancellationToken);
        Assert.That((emptied.Status, mesh.Nodes.Select(n => n.DataStatus.Single().Count)), Is.EqualTo((DataChangeStatus.Done, new[] { 0, 0, 0 })));
    }

    [Test]
    public async Task Conditional_changes_apply_only_to_items_at_their_expected_version(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var router = mesh.Nodes.First(n => n != master);
        await using var client = new MeshClient([router.Self], new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });

        var created = await client.ApplyAsync("orders", [DataOperation.Put(Item("a", "1"), DataOperation.Absent)], cancellationToken);
        var createdAgain = await client.ApplyAsync("orders", [DataOperation.Put(Item("a", "x"), DataOperation.Absent)], cancellationToken);
        var read = await client.GetOneAsync("orders", "a", cancellationToken);
        var updated = await client.ApplyAsync("orders", [DataOperation.Put(Item("a", "2"), read.Entries.Single().Version)], cancellationToken);
        var stale = await client.ApplyAsync("orders", [DataOperation.Put(Item("a", "3"), read.Entries.Single().Version)], cancellationToken);

        // All or nothing: one failed condition, nothing of the change applies (b is not created).
        var mixed = await client.ApplyAsync("orders", [DataOperation.Put(Item("b", "1"), DataOperation.Absent), DataOperation.Delete("a", 1)], cancellationToken);
        var deleted = await client.ApplyAsync("orders", [DataOperation.Delete("a", updated.Version)], cancellationToken);
        var recreated = await router.ApplyAsync("orders", [DataOperation.Put(Item("a", "4"), DataOperation.Absent)], cancellationToken);
        await WaitForDataAsync(mesh, "orders", recreated.Version, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((created.Status, createdAgain.Status), Is.EqualTo((DataChangeStatus.Done, DataChangeStatus.Conflict)));
            Assert.That(createdAgain.Conflict, Is.EqualTo(new DataConflict("a", created.Version)), "it exists, at the version that created it");
            Assert.That(updated.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That((stale.Status, stale.Conflict), Is.EqualTo((DataChangeStatus.Conflict, new DataConflict("a", updated.Version))));
            Assert.That((mixed.Status, mixed.Conflict), Is.EqualTo((DataChangeStatus.Conflict, new DataConflict("a", updated.Version))));
            Assert.That(mesh.Nodes.Select(n => n.GetItem("orders", "b")), Is.All.Null);
            Assert.That(deleted.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(recreated.Status, Is.EqualTo(DataChangeStatus.Done), "a delete marker counts as absent");
            Assert.That(mesh.Nodes.Select(n => n.GetEntry("orders", "a")), Is.All.EqualTo(new DataEntry("a", recreated.Version, Item("a", "4"))));
        }
    }

    [Test]
    public async Task In_one_group_commit_a_condition_on_a_key_written_just_before_fails(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));

        // Many concurrent creations of the same key: whatever the grouping, exactly one wins.
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(i =>
            master.ApplyAsync("orders", [DataOperation.Put(Item("only", $"{i}"), DataOperation.Absent)], cancellationToken)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Count(r => r.Status == DataChangeStatus.Done), Is.EqualTo(1));
            Assert.That(results.Count(r => r.Status == DataChangeStatus.Conflict), Is.EqualTo(49));
        }
    }

    [Test]
    public async Task A_replica_that_lost_a_change_catches_up_from_the_masters_heartbeats(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var replica = mesh.Nodes.Last(n => n != master);
        await master.PutAsync("orders", Item("a", "1"), cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);

        // The change never reaches the replica, and nothing follows it: no further change, no notice.
        replica.DropReplicatedChanges = true;
        var put = await master.PutAsync("orders", Item("b", "1"), cancellationToken);
        replica.DropReplicatedChanges = false;
        var clock = Stopwatch.StartNew();
        await WaitForDataAsync(mesh, "orders", 2, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(put.Status, Is.EqualTo(DataChangeStatus.Done), "the other replica has it");
            Assert.That(replica.GetItem("orders", "b"), Is.EqualTo(Item("b", "1")));
            Assert.That(clock.Elapsed, Is.LessThan(TestMesh.Options.HeartbeatInterval * 20), "within a few heartbeats");
        }
    }

    [Test]
    public async Task A_replica_behind_a_feed_gets_a_full_copy_then_only_changes(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        var master = mesh.Nodes.Single(n => n.Self == mesh[0].Metadata.MasterOf("orders"));
        var replica = mesh.Nodes.Last(n => n != master);
        await master.PutManyAsync("orders", [.. Enumerable.Range(0, 50).Select(i => Item($"old{i}", "v"))], cancellationToken);
        await WaitForDataAsync(mesh, "orders", 1, cancellationToken);

        // Missed: a feed, then a put. The changes since version 1 are not known past the feed: a full copy.
        replica.Deactivate();
        await TestMesh.WaitForStateAsync(master, replica.Self, NodeState.Disabled, cancellationToken);
        await master.FeedAsync("orders", [Item("x", "1"), Item("y", "1")], cancellationToken);
        await master.PutAsync("orders", Item("z", "1"), cancellationToken);
        var before = replica.EntriesSynced;
        replica.Activate();
        await WaitForDataAsync(mesh, "orders", 3, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replica.EntriesSynced - before, Is.EqualTo(3), "the full copy: x, y and z, nothing of the old content");
            Assert.That(replica.DataStatus.Single().Count, Is.EqualTo(3));
            Assert.That(replica.GetItem("orders", "old0"), Is.Null);
        }

        // Missed after the feed: only the changes.
        replica.Deactivate();
        await TestMesh.WaitForStateAsync(master, replica.Self, NodeState.Disabled, cancellationToken);
        await master.DeleteAsync("orders", "x", cancellationToken);
        before = replica.EntriesSynced;
        replica.Activate();
        await WaitForDataAsync(mesh, "orders", 4, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replica.EntriesSynced - before, Is.EqualTo(1), "only x's delete marker");
            Assert.That(replica.GetEntry("orders", "x"), Is.Null);
            Assert.That(replica.GetItem("orders", "y"), Is.EqualTo(Item("y", "1")));
        }
    }

    [Test]
    public async Task Client_feeds_a_collection(CancellationToken cancellationToken)
    {
        await using var mesh = await StartWithCollectionAsync(3, "orders", cancellationToken);
        await using var client = new MeshClient([mesh[2].Self], new MeshClientOptions { ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3) });
        await client.PutAsync("orders", Item("gone", "1"), cancellationToken);

        var fed = await client.FeedAsync("orders", [Item("k", "v")], cancellationToken);
        var all = await client.GetAllAsync("orders", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((fed.Status, fed.Version), Is.EqualTo((DataChangeStatus.Done, 2L)));
            Assert.That(all.Entries, Is.EqualTo(new[] { new DataEntry("k", 2, Item("k", "v")) }));
        }
    }
}
