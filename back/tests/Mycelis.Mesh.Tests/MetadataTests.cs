namespace Mycelis.Mesh.Tests;

public class MeshMetadataTests
{
    private static readonly NodeAddress A = NodeAddress.Parse("10.0.0.1:6100");
    private static readonly NodeAddress B = NodeAddress.Parse("10.0.0.2:6100");
    private static readonly NodeAddress C = NodeAddress.Parse("10.0.0.3:6100");
    private static readonly NodeAddress[] Nodes = [A, B, C];

    private static MeshMetadata With(params string[] names) => With(Nodes, names);

    private static MeshMetadata With(NodeAddress[] nodes, params string[] names)
    {
        var metadata = MeshMetadata.Initial;
        foreach (var name in names)
        {
            Assert.That(metadata.TryApply(CollectionChange.Add(name), nodes, out var next), Is.EqualTo(CollectionChangeStatus.Done));
            metadata = next!;
        }

        return metadata;
    }

    private static int[] Loads(MeshMetadata metadata, params NodeAddress[] nodes) =>
        [.. nodes.Select(n => metadata.CollectionsOf(n).Count)];

    [Test]
    public void New_collections_go_to_the_least_loaded_node_lowest_rank_first()
    {
        var metadata = With("a", "b", "c", "d");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.Collections.Select(metadata.MasterOf), Is.EqualTo(new[] { A, B, C, A }));
            Assert.That(metadata.CollectionsOf(A), Is.EqualTo(new[] { "a", "d" }));
            Assert.That(metadata.MasterOf("nope"), Is.Null);
        }
    }

    [Test]
    public void Rename_keeps_the_master_and_remove_frees_its_slot()
    {
        var metadata = With("a", "b", "c");
        metadata.TryApply(CollectionChange.Rename("b", "x"), Nodes, out var renamed);
        renamed!.TryApply(CollectionChange.Remove("a"), Nodes, out var removed);
        removed!.TryApply(CollectionChange.Add("d"), Nodes, out var added);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(renamed.MasterOf("x"), Is.EqualTo(B));
            Assert.That(added!.MasterOf("d"), Is.EqualTo(A), "A has no collection left");
        }
    }

    [Test]
    public void Balanced_masters_need_no_rebalance()
    {
        Assert.That(With("a", "b", "c", "d").Rebalance(Nodes), Is.Null);
    }

    [Test]
    public void Collections_of_a_node_that_left_move_to_the_least_loaded_nodes()
    {
        var metadata = With("a", "b", "c", "d", "e", "f"); // A: a d, B: b e, C: c f

        var rebalanced = metadata.Rebalance([A, C]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rebalanced!.Version, Is.EqualTo(metadata.Version + 1));
            Assert.That(Loads(rebalanced, A, B, C), Is.EqualTo(new[] { 3, 0, 3 }));
            Assert.That(rebalanced.MasterOf("a"), Is.EqualTo(A), "collections of the remaining nodes stay put");
            Assert.That(rebalanced.MasterOf("f"), Is.EqualTo(C));
            Assert.That(rebalanced.Rebalance([A, C]), Is.Null);
        }
    }

    [Test]
    public void A_master_moves_only_to_a_node_that_holds_the_data()
    {
        var metadata = With([A, B], "a", "b", "c"); // A: a c, B: b; C joins
        var fromA = new LineageSegment(A, 1);
        CopyState? Empty(string collection, NodeAddress node) => node == C ? new CopyState(0, null) : new CopyState(50, fromA);
        CopyState? Behind(string collection, NodeAddress node) => node == C ? new CopyState(10, fromA) : new CopyState(5000, fromA);
        CopyState? Synced(string collection, NodeAddress node) => node == C ? new CopyState(48, fromA) : new CopyState(50, fromA);
        CopyState? Unknown(string collection, NodeAddress node) => node == C ? null : new CopyState(50, fromA);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.Rebalance(Nodes, Empty), Is.Null, "C holds nothing yet");
            Assert.That(metadata.Rebalance(Nodes, Behind, maxLag: 1000), Is.Null, "C is more than 1000 versions behind");
            Assert.That(metadata.Rebalance(Nodes, Unknown), Is.Null, "C did not answer");
            Assert.That(metadata.Rebalance(Nodes, Synced)!.MasterOf("c"), Is.EqualTo(C), "C follows A, 2 versions behind");
            Assert.That(metadata.Rebalance(Nodes, Synced)!.MasterOf("c"), Is.EqualTo(metadata.Rebalance(Nodes)!.MasterOf("c")), "the same move as without conditions");
        }
    }

    [Test]
    public void A_collection_whose_master_left_goes_to_the_most_advanced_copy()
    {
        var metadata = With([A, B, C], "a", "b", "c"); // A: a, B: b, C: c; C leaves
        var fromC = new LineageSegment(C, 1);
        CopyState? Copies(string collection, NodeAddress node) =>
            collection != "c" ? new CopyState(1, new LineageSegment(node, 1)) : node == B ? new CopyState(90, fromC) : new CopyState(70, fromC);
        CopyState? NoData(string collection, NodeAddress node) => new CopyState(0, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.Rebalance([A, B], Copies)!.MasterOf("c"), Is.EqualTo(B), "B holds v90, A v70");
            Assert.That(metadata.Rebalance([A, B])!.MasterOf("c"), Is.EqualTo(A), "without conditions: the least loaded, lowest rank");
            Assert.That(metadata.Rebalance([A, B], NoData)!.MasterOf("c"), Is.EqualTo(A), "no copy has a history: the least loaded");
        }
    }

    [Test]
    public void A_joining_node_takes_collections_until_the_spread_is_at_most_one()
    {
        var metadata = With([A], "a", "b", "c", "d", "e");

        var rebalanced = metadata.Rebalance(Nodes)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Loads(rebalanced, A, B, C), Is.EqualTo(new[] { 1, 2, 2 }).Or.EqualTo(new[] { 2, 2, 1 }).Or.EqualTo(new[] { 2, 1, 2 }));
            Assert.That(rebalanced.Collections, Is.EqualTo(metadata.Collections), "only masters change");
            Assert.That(rebalanced.Rebalance(Nodes), Is.Null);
        }
    }

    [Test]
    public void Adding_a_collection_without_any_node_is_refused()
    {
        Assert.That(() => MeshMetadata.Initial.TryApply(CollectionChange.Add("a"), [], out _), Throws.ArgumentException);
    }

    [Test]
    public void Initial_metadata_is_version_0_without_collections()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MeshMetadata.Initial.Version, Is.Zero);
            Assert.That(MeshMetadata.Initial.Collections, Is.Empty);
        }
    }

    [Test]
    public void Each_change_increments_the_version_and_keeps_the_original()
    {
        var one = With("orders");

        Assert.That(one.TryApply(CollectionChange.Rename("orders", "sales"), Nodes, out var two), Is.EqualTo(CollectionChangeStatus.Done));
        Assert.That(two!.TryApply(CollectionChange.Add("users"), Nodes, out var three), Is.EqualTo(CollectionChangeStatus.Done));
        Assert.That(three!.TryApply(CollectionChange.Remove("sales"), Nodes, out var four), Is.EqualTo(CollectionChangeStatus.Done));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new[] { one.Version, two.Version, three.Version, four!.Version }, Is.EqualTo(new long[] { 1, 2, 3, 4 }));
            Assert.That(one.Collections, Is.EqualTo(new[] { "orders" }), "immutable");
            Assert.That(three.Collections, Is.EqualTo(new[] { "sales", "users" }));
            Assert.That(four.Collections, Is.EqualTo(new[] { "users" }));
        }
    }

    [Test]
    public void Rename_keeps_the_position()
    {
        var metadata = With("a", "b", "c");

        metadata.TryApply(CollectionChange.Rename("b", "x"), Nodes, out var renamed);

        Assert.That(renamed!.Collections, Is.EqualTo(new[] { "a", "x", "c" }));
    }

    [Test]
    public void Names_are_trimmed_and_case_sensitive()
    {
        var metadata = With("  Orders ", "orders");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.Collections, Is.EqualTo(new[] { "Orders", "orders" }));
            Assert.That(metadata.TryApply(CollectionChange.Add("Orders"), Nodes, out _), Is.EqualTo(CollectionChangeStatus.AlreadyExists));
            Assert.That(metadata.TryApply(CollectionChange.Remove(" orders"), Nodes, out _), Is.EqualTo(CollectionChangeStatus.Done));
            Assert.That(metadata.TryApply(CollectionChange.Remove("ORDERS"), Nodes, out _), Is.EqualTo(CollectionChangeStatus.NotFound));
        }
    }

    [Test]
    public void Failed_changes_produce_no_new_metadata()
    {
        var metadata = With("a", "b");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.TryApply(CollectionChange.Add("a"), Nodes, out var added), Is.EqualTo(CollectionChangeStatus.AlreadyExists));
            Assert.That(added, Is.Null);
            Assert.That(metadata.TryApply(CollectionChange.Remove("z"), Nodes, out _), Is.EqualTo(CollectionChangeStatus.NotFound));
            Assert.That(metadata.TryApply(CollectionChange.Rename("z", "y"), Nodes, out _), Is.EqualTo(CollectionChangeStatus.NotFound));
            Assert.That(metadata.TryApply(CollectionChange.Rename("a", "b"), Nodes, out _), Is.EqualTo(CollectionChangeStatus.AlreadyExists));
            Assert.That(metadata.TryApply(CollectionChange.Rename("a", " "), Nodes, out _), Is.EqualTo(CollectionChangeStatus.InvalidName));
        }
    }

    [Test]
    public void A_transient_collection_stays_transient_when_renamed()
    {
        var metadata = With("a", "@t");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.TryApply(CollectionChange.Rename("a", "@a"), Nodes, out _), Is.EqualTo(CollectionChangeStatus.InvalidName));
            Assert.That(metadata.TryApply(CollectionChange.Rename("@t", "t"), Nodes, out _), Is.EqualTo(CollectionChangeStatus.InvalidName));
            Assert.That(metadata.TryApply(CollectionChange.Rename("@t", "@u"), Nodes, out _), Is.EqualTo(CollectionChangeStatus.Done));
        }
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("tab\there")]
    [TestCase(null)]
    public void Invalid_names_are_rejected(string? name)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MeshMetadata.NormalizeName(name), Is.Null);
            Assert.That(MeshMetadata.Initial.TryApply(new CollectionChange(CollectionOperation.Add, name!), Nodes, out _), Is.EqualTo(CollectionChangeStatus.InvalidName));
        }
    }

    [Test]
    public void Name_length_is_limited_in_utf8_bytes()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MeshMetadata.NormalizeName(new string('a', MeshMetadata.MaxNameBytes)), Is.Not.Null);
            Assert.That(MeshMetadata.NormalizeName(new string('a', MeshMetadata.MaxNameBytes + 1)), Is.Null);
            Assert.That(MeshMetadata.NormalizeName(new string('é', MeshMetadata.MaxNameBytes / 2 + 1)), Is.Null, "2 bytes each");
        }
    }

    [Test]
    public void Metadata_round_trips()
    {
        var metadata = With("orders", "my users", "Ünïcødé");

        Assert.That(MeshMetadata.TryParse(metadata.Serialize(), out var parsed), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed!.Version, Is.EqualTo(3));
            Assert.That(parsed.Collections, Is.EqualTo(metadata.Collections));
            Assert.That(parsed.Collections.Select(parsed.MasterOf), Is.EqualTo(metadata.Collections.Select(metadata.MasterOf)));
        }
    }

    [Test]
    public void Settings_are_kept_from_add_through_rename_rebalance_and_the_wire()
    {
        var metadata = MeshMetadata.Initial;
        Assert.That(metadata.TryApply(CollectionChange.Add("a", "{\"keys\":4}"), [A], out var next), Is.EqualTo(CollectionChangeStatus.Done));
        Assert.That(next!.TryApply(CollectionChange.Add("b"), [A], out next), Is.EqualTo(CollectionChangeStatus.Done));
        Assert.That(next!.TryApply(CollectionChange.Rename("a", "c"), [A], out next), Is.EqualTo(CollectionChangeStatus.Done));
        var rebalanced = next!.Rebalance(Nodes)!;
        Assert.That(MeshMetadata.TryParse(rebalanced.Serialize(), out var parsed), Is.True);
        Assert.That(rebalanced.TryApply(CollectionChange.Remove("c"), Nodes, out var removed), Is.EqualTo(CollectionChangeStatus.Done));
        var tooLong = rebalanced.TryApply(CollectionChange.Add("d", new string('x', MeshMetadata.MaxSettingsBytes + 1)), Nodes, out var refused);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rebalanced.MasterOf("b"), Is.Not.EqualTo(A), "the rebalance moved a master");
            Assert.That((parsed!.SettingsOf("c"), parsed.SettingsOf("b"), parsed.SettingsOf("a")), Is.EqualTo(("{\"keys\":4}", (string?)null, (string?)null)));
            Assert.That(removed!.SettingsOf("c"), Is.Null);
            Assert.That((tooLong, refused), Is.EqualTo((CollectionChangeStatus.InvalidSettings, (MeshMetadata?)null)));
        }
    }

    [Test]
    public void Malformed_metadata_is_rejected()
    {
        var bytes = With("a", "b").Serialize();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MeshMetadata.TryParse(bytes.AsSpan(0, bytes.Length - 1), out _), Is.False, "truncated");
            Assert.That(MeshMetadata.TryParse([.. bytes, 0], out _), Is.False, "trailing byte");
            Assert.That(MeshMetadata.TryParse([], out _), Is.False, "empty");
        }
    }
}

public class ConsensusMessagesTests
{
    private static readonly NodeAddress A = NodeAddress.Parse("127.0.0.1:6100");
    private static readonly NodeAddress B = NodeAddress.Parse("[::1]:6101");

    [Test]
    public void Ballots_order_by_term_then_node()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(new MetadataBallot(2, A) > new MetadataBallot(1, B), Is.True);
            Assert.That(new MetadataBallot(1, B) > new MetadataBallot(1, A), Is.True);
            Assert.That(new MetadataBallot(1, A) >= new MetadataBallot(1, A), Is.True);
            Assert.That(new MetadataBallot(1, A) > null, Is.True, "any ballot beats no promise");
            Assert.That((MetadataBallot?)null < new MetadataBallot(0, A), Is.True);
        }
    }

    [Test]
    public void Prepare_promise_and_proposal_round_trip()
    {
        var ballot = new MetadataBallot(5, B);
        var metadata = MeshMetadata.TryCreate(3, [("orders", A, "{\"keys\":2}")])!;
        var state = new MetadataConsensus(new MetadataBallot(6, A), ballot, metadata);

        Assert.That(ConsensusMessages.TryParsePrepare(ConsensusMessages.Prepare(9, ballot), out var prepareId, out var prepared), Is.True);
        var promise = ConsensusMessages.Promise(9, promised: false, state, 2);
        Assert.That(ConsensusMessages.TryParsePromise(promise.AsSpan(sizeof(uint)), out var promised, out var parsed, out var version), Is.True);
        Assert.That(ConsensusMessages.TryParsePromise(ConsensusMessages.Promise(1, true, MetadataConsensus.Empty, 0).AsSpan(sizeof(uint)), out var empty, out var none, out _), Is.True);
        Assert.That(ConsensusMessages.TryParseProposal(ConsensusMessages.Proposal(4, ballot, metadata.Serialize()), out var proposalId, out var proposalBallot, out var proposed), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((prepareId, prepared), Is.EqualTo((9u, ballot)));
            Assert.That((promised, parsed.Promised, parsed.AcceptedBallot, version), Is.EqualTo((false, state.Promised, ballot, 2L)));
            Assert.That(parsed.Accepted!.Serialize(), Is.EqualTo(metadata.Serialize()));
            Assert.That((empty, none.Promised, none.AcceptedBallot, none.Accepted), Is.EqualTo((true, (MetadataBallot?)null, (MetadataBallot?)null, (MeshMetadata?)null)));
            Assert.That((proposalId, proposalBallot), Is.EqualTo((4u, ballot)));
            Assert.That(proposed!.Serialize(), Is.EqualTo(metadata.Serialize()));
            Assert.That(ConsensusMessages.TryParsePrepare(ConsensusMessages.Prepare(9, ballot).AsSpan(0, 8), out _, out _), Is.False, "cut short");
        }
    }
}

public class CollectionChangeMessagesTests
{
    [Test]
    public void Certificate_changes_round_trip_without_a_name()
    {
        var add = CollectionChange.AddSecretCertificate([1, 2, 3]);
        var remove = CollectionChange.RemoveSecretCertificate(new byte[32]);

        Assert.That(CollectionChangeMessages.TryParseRequest(CollectionChangeMessages.SerializeRequest(add), out var parsedAdd), Is.True);
        Assert.That(CollectionChangeMessages.TryParseRequest(CollectionChangeMessages.SerializeRequest(remove), out var parsedRemove), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((parsedAdd!.Operation, parsedAdd.Name, parsedAdd.Certificate), Is.EqualTo((CollectionOperation.AddSecretCertificate, "", new byte[] { 1, 2, 3 })));
            Assert.That((parsedRemove!.Operation, parsedRemove.Certificate), Is.EqualTo((CollectionOperation.RemoveSecretCertificate, new byte[32])));
        }
    }

    [TestCase(CollectionOperation.Add, "orders", null)]
    [TestCase(CollectionOperation.Remove, "my users", null)]
    [TestCase(CollectionOperation.Rename, "a", "b")]
    public void Request_and_forward_round_trip(CollectionOperation operation, string name, string? newName)
    {
        var change = new CollectionChange(operation, name, newName);

        Assert.That(CollectionChangeMessages.TryParseRequest(CollectionChangeMessages.SerializeRequest(change), out var parsed), Is.True);
        Assert.That(CollectionChangeMessages.TryParseForward(CollectionChangeMessages.SerializeForward(7, change), out var id, out var forwarded), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed, Is.EqualTo(change));
            Assert.That(id, Is.EqualTo(7u));
            Assert.That(forwarded, Is.EqualTo(change));
        }
    }

    [TestCase(CollectionChangeStatus.Done, "127.0.0.1:6100")]
    [TestCase(CollectionChangeStatus.NoController, null)]
    public void Result_round_trips(CollectionChangeStatus status, string? controller)
    {
        var result = new CollectionChangeResult(status, 42, controller is null ? null : NodeAddress.Parse(controller));

        Assert.That(CollectionChangeMessages.TryParseResult(CollectionChangeMessages.SerializeResult(result), out var parsed), Is.True);
        Assert.That(parsed, Is.EqualTo(result));
    }

    [Test]
    public void Ack_body_parses_after_the_id()
    {
        var ack = CollectionChangeMessages.SerializeAck(9, CollectionChangeStatus.NotFound, 5);
        var refused = CollectionChangeMessages.SerializeAck(9, CollectionChangeStatus.InvalidSettings, 5, "keys: 1 to 64");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CollectionChangeMessages.TryParseAckBody(ack.AsSpan(sizeof(uint)), out var status, out var version, out var message), Is.True);
            Assert.That((status, version, message), Is.EqualTo((CollectionChangeStatus.NotFound, 5L, (string?)null)));
            Assert.That(CollectionChangeMessages.TryParseAckBody(refused.AsSpan(sizeof(uint)), out status, out version, out message), Is.True);
            Assert.That((status, version, message), Is.EqualTo((CollectionChangeStatus.InvalidSettings, 5L, "keys: 1 to 64")));
        }
    }

    [Test]
    public void Settings_and_the_reason_they_are_refused_round_trip()
    {
        var add = CollectionChange.Add("orders", "{\"keys\": 2}");
        var result = new CollectionChangeResult(CollectionChangeStatus.InvalidSettings, 3, NodeAddress.Parse("127.0.0.1:6100"), "Unknown cache setting");
        var withoutController = new CollectionChangeResult(CollectionChangeStatus.InvalidSettings, 3, null, "dropped: no controller to put it after");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CollectionChangeMessages.TryParseRequest(CollectionChangeMessages.SerializeRequest(add), out var parsed), Is.True);
            Assert.That(parsed, Is.EqualTo(add));
            Assert.That(CollectionChangeMessages.TryParseResult(CollectionChangeMessages.SerializeResult(result), out var parsedResult), Is.True);
            Assert.That(parsedResult, Is.EqualTo(result));
            Assert.That(CollectionChangeMessages.TryParseResult(CollectionChangeMessages.SerializeResult(withoutController), out parsedResult), Is.True);
            Assert.That(parsedResult, Is.EqualTo(withoutController with { Message = null }));
            Assert.That(CollectionChangeMessages.TryParseResult([.. CollectionChangeMessages.SerializeResult(result with { Status = CollectionChangeStatus.Done }), 1], out _),
                Is.False, "only a refusal carries a reason");
        }
    }

    [Test]
    public void Malformed_requests_are_rejected()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CollectionChangeMessages.TryParseRequest([], out _), Is.False);
            Assert.That(CollectionChangeMessages.TryParseRequest([9, 1, 0, (byte)'a'], out _), Is.False, "unknown operation");
            Assert.That(CollectionChangeMessages.TryParseRequest([2, 1, 0, (byte)'a'], out _), Is.False, "rename without a new name");
            Assert.That(CollectionChangeMessages.TryParseRequest([0, 5, 0, (byte)'a'], out _), Is.False, "truncated name");
        }
    }
}

[CancelAfter(30_000)]
public class MeshMetadataReplicationTests
{
    private static readonly MeshClientOptions ClientOptions = new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(2),
        RequestTimeout = TimeSpan.FromSeconds(3),
    };

    private static Task WaitForMetadataAsync(TestMesh mesh, long version, CancellationToken cancellationToken) =>
        TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.Metadata.Version == version), cancellationToken);

    [Test]
    public async Task Change_sent_to_a_slave_is_routed_to_the_controller_and_replicated(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[2].Self], ClientOptions);

        var result = await client.ChangeCollectionAsync(CollectionChange.Add("  orders "), cancellationToken);
        await WaitForMetadataAsync(mesh, 1, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(new CollectionChangeResult(CollectionChangeStatus.Done, 1, mesh[0].Self)));
            Assert.That(mesh.Nodes.Select(n => n.Metadata.Collections.Single()), Is.All.EqualTo("orders"));
        }
    }

    [Test]
    public async Task Client_of_a_stopped_node_moves_to_an_active_node_to_change_collections(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], ClientOptions);
        await client.ConnectAsync(cancellationToken);

        mesh[0].Deactivate();
        await TestMesh.WaitUntilAsync(() => mesh[1].Role == NodeRole.Controller && mesh[0].Controller is null, cancellationToken);
        var result = await client.ChangeCollectionAsync(CollectionChange.Add("catalog"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(new CollectionChangeResult(CollectionChangeStatus.Done, 1, mesh[1].Self)));
            Assert.That(client.ConnectedNode, Is.Not.EqualTo(mesh[0].Self));
        }
    }

    [Test]
    public async Task Every_node_metadata_can_be_read_including_a_stopped_one(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        mesh[2].Deactivate();
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh[1].Metadata.Version == 1, cancellationToken);

        var all = await mesh[1].ReadAllContentAsync(TimeSpan.FromSeconds(1), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(all.Keys, Is.EquivalentTo(mesh.Nodes.Select(n => n.Self)));
            Assert.That(all[mesh[0].Self]?.Metadata.Collections, Is.EqualTo(new[] { "orders" }));
            Assert.That(all[mesh[0].Self]?.Data.Select(d => (d.Name, d.Version, d.Count)), Is.EqualTo(new[] { ("orders", 0L, 0) }));
            Assert.That(all[mesh[1].Self]?.Metadata.Version, Is.EqualTo(1));
            Assert.That(all[mesh[2].Self]?.Metadata.Version, Is.Zero, "the stopped node answers with its own, older metadata");
        }
    }

    [Test]
    public async Task A_change_committed_but_not_pushed_before_the_controller_dies_neither_splits_nor_erases_the_metadata(CancellationToken cancellationToken)
    {
        var root = TempDirectory.Create();
        try
        {
            await using var mesh = TestMesh.Create(3, root);
            mesh.StartAll();
            await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
            await mesh.WaitUntilAllActiveAsync(cancellationToken);

            // The controller commits "x" (a majority accepted it, it saved it) and dies before its push or a heartbeat
            // with the new version reaches anyone.
            mesh[0].HeartbeatsPaused = true;
            mesh[0].SkipMetadataPush = true;
            var x = await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("x"), cancellationToken);
            await mesh.StopAsync(0);

            // The others elect a new controller, which commits "y".
            CollectionChangeResult y;
            do
            {
                await Task.Delay(100, cancellationToken);
                y = await mesh[2].ExecuteCollectionChangeAsync(CollectionChange.Add("y"), cancellationToken);
            }
            while (y.Status is CollectionChangeStatus.NoController or CollectionChangeStatus.NoQuorum
                or CollectionChangeStatus.NotController or CollectionChangeStatus.Unreachable);

            // The old controller comes back from its files, and the mesh settles on a controller.
            mesh.StartAgain(0);
            await mesh.WaitUntilAllActiveAsync(cancellationToken);
            await TestMesh.WaitUntilAsync(
                () => mesh.Nodes.Count(n => n.Role == NodeRole.Controller) == 1 && mesh.Nodes.Select(n => n.Controller).Distinct().Count() == 1,
                cancellationToken);
            var settled = mesh.Nodes.Select(n => (n.Metadata.Version, Collections: string.Join(",", n.Metadata.Collections))).ToList();

            // One more change, from any node.
            CollectionChangeResult z;
            do
            {
                await Task.Delay(100, cancellationToken);
                z = await mesh[1].ExecuteCollectionChangeAsync(CollectionChange.Add("z"), cancellationToken);
            }
            while (z.Status is CollectionChangeStatus.NoController or CollectionChangeStatus.NoQuorum
                or CollectionChangeStatus.NotController or CollectionChangeStatus.Unreachable);

            await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.Metadata.Version == z.MetadataVersion), cancellationToken);
            var final = mesh.Nodes.Select(n => string.Join(",", n.Metadata.Collections)).ToList();
            TestContext.Out.WriteLine($"x: {x}, y: {y}, z: {z}");
            TestContext.Out.WriteLine($"after the return: {string.Join(" | ", settled)}; controller {mesh[1].Controller}");
            TestContext.Out.WriteLine($"after z: {string.Join(" | ", final)}");

            using (Assert.EnterMultipleScope())
            {
                Assert.That((x.Status, y.Status, z.Status), Is.EqualTo((CollectionChangeStatus.Done, CollectionChangeStatus.Done, CollectionChangeStatus.Done)),
                    "every client was told its change was applied");
                Assert.That(settled.GroupBy(s => s.Version).Where(g => g.Select(s => s.Collections).Distinct().Count() > 1).Select(g => g.Key),
                    Is.Empty, "two nodes at the same metadata version hold different collections");
                Assert.That(final, Has.All.Contains("y"), "a change confirmed to its client was erased");
                Assert.That(final, Has.All.Contains("x"), "a change confirmed to its client was lost");
            }
        }
        finally
        {
            TempDirectory.Delete(root);
        }
    }

    [Test]
    public async Task A_node_keeps_its_promise_and_accepted_proposal_across_a_restart(CancellationToken cancellationToken)
    {
        var root = TempDirectory.Create();
        try
        {
            await using var mesh = TestMesh.Create(3, root);
            mesh.StartAll();
            await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
            await mesh.WaitUntilAllActiveAsync(cancellationToken);
            Assert.That((await mesh[1].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken)).Status, Is.EqualTo(CollectionChangeStatus.Done));
            await TestMesh.WaitUntilAsync(() => mesh[2].Metadata.Version == 1, cancellationToken);
            var before = mesh[2].Consensus;

            await mesh.RestartAsync(2);
            var after = mesh[2].Consensus;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(before.Promised, Is.EqualTo(new MetadataBallot(1, mesh[0].Self)), "the controller's first ballot");
                Assert.That(after.Promised, Is.EqualTo(before.Promised));
                Assert.That(after.AcceptedBallot, Is.EqualTo(before.Promised));
                Assert.That(after.Accepted?.Collections, Is.EqualTo(new[] { "orders" }));
                Assert.That(mesh[0].Consensus.Accepted?.Version, Is.EqualTo(1), "the controller accepts its own proposal first");
            }
        }
        finally
        {
            TempDirectory.Delete(root);
        }
    }

    [Test]
    public async Task Changes_in_a_row_all_commit(CancellationToken cancellationToken)
    {
        // Regression: a follower that adopted the controller's push saw itself ahead of the controller (whose heartbeat
        // still had the older version), followed itself and refused the next proposal (NoQuorum).
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        var results = new List<CollectionChangeStatus>();
        for (var i = 0; i < 30; i++)
        {
            // Different delays, so the next change lands at every point of the heartbeat cycle (100 ms).
            await Task.Delay(i * 37 % 100, cancellationToken);
            results.Add((await mesh[1 + (i % 2)].ExecuteCollectionChangeAsync(CollectionChange.Add($"c{i}"), cancellationToken)).Status);
        }

        Assert.That(results, Is.All.EqualTo(CollectionChangeStatus.Done));
    }

    [Test]
    public async Task Masters_are_spread_over_the_mesh_and_move_when_a_node_stops_and_returns(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        foreach (var name in new[] { "a", "b", "c", "d", "e", "f" })
        {
            Assert.That((await mesh[1].ExecuteCollectionChangeAsync(CollectionChange.Add(name), cancellationToken)).Status, Is.EqualTo(CollectionChangeStatus.Done));
        }

        int[] Loads() => [.. mesh.Nodes.Select(n => mesh[1].Metadata.CollectionsOf(n.Self).Count)];
        Assert.That(Loads(), Is.EqualTo(new[] { 2, 2, 2 }));

        mesh[2].Deactivate();
        await TestMesh.WaitUntilAsync(() => Loads() is [3, 3, 0], cancellationToken);

        mesh[2].Activate();
        await TestMesh.WaitUntilAsync(() => Loads() is [2, 2, 2] && mesh.Nodes.All(n => n.Metadata.Version == mesh[0].Metadata.Version), cancellationToken);
        Assert.That(mesh[2].Metadata.CollectionsOf(mesh[2].Self), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Controller_cut_off_from_the_majority_changes_nothing(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        // Node 0 still sees its peers active (and itself controller) for a few heartbeats, but they refuse its proposal.
        mesh[1].Deactivate();
        mesh[2].Deactivate();
        var result = await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(new CollectionChangeResult(CollectionChangeStatus.NoQuorum, 0, mesh[0].Self)));
            Assert.That(mesh.Nodes.Select(n => n.Metadata.Version), Is.All.Zero);
        }
    }

    /// <summary>Completes settings with a default and refuses "bad", as a product would.</summary>
    private sealed class SettingsProduct : MeshProduct
    {
        public override string? PrepareSettings(MeshNode node, string collection, string? settings) =>
            settings == "bad" ? throw new FormatException("'bad' is not a setting.") : (settings ?? "default") + " via " + node.Self;
    }

    [Test]
    public async Task The_controller_s_product_completes_or_refuses_the_settings_of_a_new_collection(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3, product: new SettingsProduct());
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[2].Self], ClientOptions);

        var given = await client.ChangeCollectionAsync(CollectionChange.Add("orders", "mine"), cancellationToken);
        var defaults = await client.ChangeCollectionAsync(CollectionChange.Add("users"), cancellationToken);
        var refused = await client.ChangeCollectionAsync(CollectionChange.Add("bad", "bad"), cancellationToken);
        await WaitForMetadataAsync(mesh, 2, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((given.Status, defaults.Status), Is.EqualTo((CollectionChangeStatus.Done, CollectionChangeStatus.Done)));
            Assert.That(refused, Is.EqualTo(new CollectionChangeResult(CollectionChangeStatus.InvalidSettings, 2, mesh[0].Self, "'bad' is not a setting.")));
            Assert.That(mesh.Nodes.Select(n => n.Metadata.SettingsOf("orders")), Is.All.EqualTo($"mine via {mesh[0].Self}"), "prepared once, on the controller");
            Assert.That(mesh.Nodes.Select(n => n.Metadata.SettingsOf("users")), Is.All.EqualTo($"default via {mesh[0].Self}"));
            Assert.That((await client.GetMetadataAsync(cancellationToken)).SettingsOf("orders"), Is.EqualTo($"mine via {mesh[0].Self}"));
        }
    }

    [Test]
    public async Task Controller_commits_with_a_majority_while_one_node_is_down(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);

        // Node 2 refuses the proposal; nodes 0 and 1 are a majority of three.
        mesh[2].Deactivate();
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        var result = await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add("orders"), cancellationToken);

        Assert.That(result, Is.EqualTo(new CollectionChangeResult(CollectionChangeStatus.Done, 1, mesh[0].Self)));
        await TestMesh.WaitUntilAsync(() => mesh[1].Metadata.Version == 1, cancellationToken);

        // Back, node 2 catches up from the heartbeats.
        mesh[2].Activate();
        await WaitForMetadataAsync(mesh, 1, cancellationToken);
    }

    [Test]
    public async Task Add_rename_remove_each_increment_the_version_on_every_node(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], ClientOptions);

        await client.ChangeCollectionAsync(CollectionChange.Add("a"), cancellationToken);
        await client.ChangeCollectionAsync(CollectionChange.Add("b"), cancellationToken);
        await client.ChangeCollectionAsync(CollectionChange.Rename("a", "c"), cancellationToken);
        var removed = await client.ChangeCollectionAsync(CollectionChange.Remove("b"), cancellationToken);
        await WaitForMetadataAsync(mesh, 4, cancellationToken);
        var read = await client.GetMetadataAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(removed.MetadataVersion, Is.EqualTo(4));
            Assert.That(mesh.Nodes.Select(n => string.Join(",", n.Metadata.Collections)), Is.All.EqualTo("c"));
            Assert.That(read.Version, Is.EqualTo(4));
            Assert.That(read.Collections, Is.EqualTo(new[] { "c" }));
            Assert.That(mesh[0].Role, Is.EqualTo(NodeRole.Controller), "the controller keeps its role as the version grows");
        }
    }

    [Test]
    public async Task Rejected_changes_leave_the_version_unchanged(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[1].Self], ClientOptions);
        await client.ChangeCollectionAsync(CollectionChange.Add("a"), cancellationToken);

        var duplicate = await client.ChangeCollectionAsync(CollectionChange.Add("a"), cancellationToken);
        var missing = await client.ChangeCollectionAsync(CollectionChange.Remove("zzz"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(duplicate, Is.EqualTo(new CollectionChangeResult(CollectionChangeStatus.AlreadyExists, 1, mesh[0].Self)));
            Assert.That(missing.Status, Is.EqualTo(CollectionChangeStatus.NotFound));
            Assert.That(mesh[0].Metadata.Version, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Without_a_controller_changes_are_refused(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        await using var client = new MeshClient([mesh[0].Self], ClientOptions);

        var result = await client.ChangeCollectionAsync(CollectionChange.Add("a"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(CollectionChangeStatus.NoController), "a home-alone node is not a controller");
            Assert.That(mesh[0].Metadata.Version, Is.Zero);
        }
    }

    [Test]
    public async Task Node_that_missed_changes_catches_up_from_heartbeats(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[1].Self], ClientOptions);

        mesh[2].Deactivate();
        await TestMesh.WaitForStateAsync(mesh[0], mesh[2].Self, NodeState.Disabled, cancellationToken);
        await client.ChangeCollectionAsync(CollectionChange.Add("a"), cancellationToken);
        await client.ChangeCollectionAsync(CollectionChange.Add("b"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh[1].Metadata.Version == 2, cancellationToken);
        Assert.That(mesh[2].Metadata.Version, Is.Zero, "a disabled node gets no push");

        mesh[2].Activate();
        await WaitForMetadataAsync(mesh, 2, cancellationToken);

        Assert.That(mesh[2].Metadata.Collections, Is.EqualTo(new[] { "a", "b" }));
    }

    [Test]
    public async Task Metadata_changed_event_reports_the_source(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2);
        var events = new System.Collections.Concurrent.ConcurrentQueue<(NodeAddress Node, long Version, NodeAddress Source)>();
        foreach (var node in mesh.Nodes)
        {
            node.MetadataChanged += (_, e) => events.Enqueue((node.Self, e.Metadata.Version, e.Source));
        }

        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh[1].ExecuteCollectionChangeAsync(CollectionChange.Add("a"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => events.Count == 2, cancellationToken);

        Assert.That(events, Is.EquivalentTo(new[] { (mesh[0].Self, 1L, mesh[0].Self), (mesh[1].Self, 1L, mesh[0].Self) }));
    }
}
