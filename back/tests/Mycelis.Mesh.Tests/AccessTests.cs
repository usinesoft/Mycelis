using System.Text;

namespace Mycelis.Mesh.Tests;

/// <summary>The access list (<see cref="MeshAccess"/>): tokens, roles, the reserved collection and its rules.</summary>
[CancelAfter(30_000)]
public class AccessTests
{
    private static MeshClient Client(TestMesh mesh, int rank, string? token = null) =>
        new([mesh[rank].Self], new MeshClientOptions { ConnectTimeout = TimeSpan.FromSeconds(2), RequestTimeout = TimeSpan.FromSeconds(3), Token = token });

    private static async Task<TestMesh> StartAsync(CancellationToken cancellationToken, string? storageRoot = null)
    {
        var mesh = TestMesh.Create(3, storageRoot);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        return mesh;
    }

    /// <summary>Waits until every node enforces the list (each reads its own copy).</summary>
    private static Task WaitForListAsync(TestMesh mesh, int identities, CancellationToken cancellationToken) =>
        TestMesh.WaitUntilAsync(
            () => mesh.Nodes.All(n => n.CurrentAccess() is { } list && list.Count == identities
                && list.Kind == (identities == 0 ? AccessList.AccessKind.Open : AccessList.AccessKind.Enforced)),
            cancellationToken);

    private static DataItem Item(string key, string value) => new(key, [], Encoding.UTF8.GetBytes(value));

    [Test]
    public async Task Without_identities_the_mesh_is_open_and_the_first_one_must_be_an_admin(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        await using var anonymous = Client(mesh, 1);

        var added = await anonymous.ChangeCollectionAsync(CollectionChange.Add("orders"), cancellationToken);
        var reader = await Assert.ThrowsAsync<InvalidOperationException>(() => MeshAccess.AddAsync(anonymous, "reader", AccessRole.Read, cancellationToken));
        var admin = await MeshAccess.AddAsync(anonymous, "admin", AccessRole.Admin, cancellationToken);
        await WaitForListAsync(mesh, 1, cancellationToken);
        var closed = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => anonymous.GetMetadataAsync(cancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(added.Status, Is.EqualTo(CollectionChangeStatus.Done));
            Assert.That(reader!.Message, Does.Contain("admin"));
            Assert.That(admin, Does.StartWith(MeshAccess.TokenPrefix).And.Length.EqualTo(MeshAccess.TokenPrefix.Length + 43));
            Assert.That(closed, Is.Not.Null, "the same connection is refused once the list has an identity");
        }
    }

    [Test]
    public async Task Each_role_allows_its_requests_and_no_more(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        string adminToken, readToken, writeToken;
        await using (var open = Client(mesh, 0))
        {
            await open.ChangeCollectionAsync(CollectionChange.Add("orders"), cancellationToken);
            adminToken = await MeshAccess.AddAsync(open, "admin", AccessRole.Admin, cancellationToken);
        }

        await using (var admin = Client(mesh, 0, adminToken))
        {
            readToken = await MeshAccess.AddAsync(admin, "reports", AccessRole.Read, cancellationToken);
            writeToken = await MeshAccess.AddAsync(admin, "loader", AccessRole.Write, cancellationToken);
        }

        await WaitForListAsync(mesh, 3, cancellationToken);

        // Through a slave and its routing, each client on its own node.
        await using var anonymous = Client(mesh, 1);
        await using var wrong = Client(mesh, 1, MeshAccess.CreateToken());
        await using var reads = Client(mesh, 2, readToken);
        await using var writes = Client(mesh, 1, writeToken);
        await using var admins = Client(mesh, 2, adminToken);

        var topology = await anonymous.GetTopologyAsync(cancellationToken);
        var noToken = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => anonymous.GetMetadataAsync(cancellationToken));
        var unknown = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => wrong.GetAllAsync("orders", cancellationToken));
        var metadata = await reads.GetMetadataAsync(cancellationToken);
        var readOnly = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => reads.PutAsync("orders", Item("a", "1"), cancellationToken));
        var put = await writes.PutAsync("orders", Item("a", "1"), cancellationToken);
        var read = await reads.GetOneAsync("orders", "a", cancellationToken);
        var notAdmin = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => writes.ChangeCollectionAsync(CollectionChange.Add("other"), cancellationToken));
        var commandNotAdmin = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => writes.SendCommandAsync(NodeCommand.Stop, 2, cancellationToken));
        var listNotAdmin = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => MeshAccess.ListAsync(writes, cancellationToken));
        var added = await admins.ChangeCollectionAsync(CollectionChange.Add("other"), cancellationToken);
        var identities = await MeshAccess.ListAsync(admins, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(topology.Nodes, Has.Count.EqualTo(3), "the topology needs no token");
            Assert.That(noToken!.Message, Does.Contain("connect with a token"));
            Assert.That(unknown!.Message, Does.Contain("not valid"));
            Assert.That(metadata.Contains("orders"), Is.True);
            Assert.That(readOnly!.Message, Does.Contain("role is read").And.Contain("needs write"));
            Assert.That(put.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(read.Entries.Single().Item!.Value, Is.EqualTo("1"u8.ToArray()));
            Assert.That(notAdmin!.Message, Does.Contain("needs admin"));
            Assert.That(commandNotAdmin, Is.Not.Null);
            Assert.That(listNotAdmin, Is.Not.Null, "the access list is admin only, reads included");
            Assert.That(added.Status, Is.EqualTo(CollectionChangeStatus.Done));
            Assert.That(identities.Select(i => (i.Name, i.Role)), Is.EqualTo(new[] { ("admin", AccessRole.Admin), ("loader", AccessRole.Write), ("reports", AccessRole.Read) }));
        }
    }

    [Test]
    public async Task Renewed_removed_and_changed_identities_take_effect_on_open_connections(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        await using var open = Client(mesh, 0);
        await open.ChangeCollectionAsync(CollectionChange.Add("orders"), cancellationToken);
        var adminToken = await MeshAccess.AddAsync(open, "admin", AccessRole.Admin, cancellationToken);
        await using var admin = Client(mesh, 0, adminToken);
        var loaderToken = await MeshAccess.AddAsync(admin, "loader", AccessRole.Write, cancellationToken);
        await WaitForListAsync(mesh, 2, cancellationToken);

        await using var loader = Client(mesh, 1, loaderToken);
        await loader.PutAsync("orders", Item("a", "1"), cancellationToken);

        await MeshAccess.SetRoleAsync(admin, "loader", AccessRole.Read, cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh[1].GetDataVersion(MeshAccess.Collection) == mesh[0].GetDataVersion(MeshAccess.Collection), cancellationToken);
        var demoted = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => loader.PutAsync("orders", Item("a", "2"), cancellationToken));
        var stillReads = await loader.GetOneAsync("orders", "a", cancellationToken);

        var renewed = await MeshAccess.RenewAsync(admin, "loader", cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh[1].GetDataVersion(MeshAccess.Collection) == mesh[0].GetDataVersion(MeshAccess.Collection), cancellationToken);
        var oldToken = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => loader.GetOneAsync("orders", "a", cancellationToken));
        await using var renewedClient = Client(mesh, 1, renewed);
        var newToken = await renewedClient.GetOneAsync("orders", "a", cancellationToken);

        await MeshAccess.RemoveAsync(admin, "loader", cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh[1].GetDataVersion(MeshAccess.Collection) == mesh[0].GetDataVersion(MeshAccess.Collection), cancellationToken);
        var removed = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => renewedClient.GetOneAsync("orders", "a", cancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(demoted!.Message, Does.Contain("role is read"));
            Assert.That(stillReads.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(oldToken!.Message, Does.Contain("not valid"));
            Assert.That(newToken.Status, Is.EqualTo(DataChangeStatus.Done));
            Assert.That(removed!.Message, Does.Contain("not valid"));
        }
    }

    [Test]
    public async Task The_list_keeps_an_admin_until_it_is_empty_and_then_the_mesh_is_open_again(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        await using var open = Client(mesh, 0);
        var adminToken = await MeshAccess.AddAsync(open, "admin", AccessRole.Admin, cancellationToken);
        await using var admin = Client(mesh, 0, adminToken);
        await MeshAccess.AddAsync(admin, "reader", AccessRole.Read, cancellationToken);

        var lastAdmin = await Assert.ThrowsAsync<InvalidOperationException>(() => MeshAccess.RemoveAsync(admin, "admin", cancellationToken));
        var demoteLast = await Assert.ThrowsAsync<InvalidOperationException>(() => MeshAccess.SetRoleAsync(admin, "admin", AccessRole.Write, cancellationToken));

        // Two operations in one change: swapping the admin for another one is fine, leaving none is not.
        var bothGone = await admin.ApplyAsync(MeshAccess.Collection, [DataOperation.Delete("admin"), DataOperation.Delete("nobody")], cancellationToken);
        var garbage = await admin.PutAsync(MeshAccess.Collection, Item("x", "not an entry"), cancellationToken);
        var feed = await admin.FeedAsync(MeshAccess.Collection, [], cancellationToken);

        await MeshAccess.RemoveAsync(admin, "reader", cancellationToken);
        await MeshAccess.RemoveAsync(admin, "admin", cancellationToken);
        await WaitForListAsync(mesh, 0, cancellationToken);
        await using var anonymous = Client(mesh, 2);
        var metadata = await anonymous.GetMetadataAsync(cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lastAdmin!.Message, Does.Contain("needs an admin"));
            Assert.That(demoteLast, Is.Not.Null);
            Assert.That(bothGone.Status, Is.EqualTo(DataChangeStatus.Rejected));
            Assert.That(garbage.Status, Is.EqualTo(DataChangeStatus.Rejected));
            Assert.That(feed.Status, Is.EqualTo(DataChangeStatus.Rejected));
            Assert.That(metadata.Contains(MeshAccess.Collection), Is.True, "the collection stays, empty");
        }
    }

    [Test]
    public async Task Names_starting_with_a_dollar_are_reserved(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(cancellationToken);
        await using var client = Client(mesh, 1);
        await client.ChangeCollectionAsync(CollectionChange.Add("orders"), cancellationToken);
        var token = await MeshAccess.AddAsync(client, "admin", AccessRole.Admin, cancellationToken); // creates $access
        await using var admin = Client(mesh, 1, token);

        var other = await admin.ChangeCollectionAsync(CollectionChange.Add("$other"), cancellationToken);
        var renameTo = await admin.ChangeCollectionAsync(CollectionChange.Rename("orders", "$orders"), cancellationToken);
        var renameFrom = await admin.ChangeCollectionAsync(CollectionChange.Rename(MeshAccess.Collection, "access"), cancellationToken);
        var remove = await admin.ChangeCollectionAsync(CollectionChange.Remove(MeshAccess.Collection), cancellationToken);
        var product = await admin.RequestAsync(MeshAccess.Collection, "anything", [], cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(other.Status, Is.EqualTo(CollectionChangeStatus.InvalidName));
            Assert.That(renameTo.Status, Is.EqualTo(CollectionChangeStatus.InvalidName));
            Assert.That(renameFrom.Status, Is.EqualTo(CollectionChangeStatus.InvalidName));
            Assert.That(remove.Status, Is.EqualTo(CollectionChangeStatus.InvalidName));
            Assert.That(product.Status, Is.EqualTo(ProductStatus.UnknownOperation));
        }
    }

    /// <summary>A second admin added through a node started open, as an admin who lost every token would (recovery).</summary>
    private static async Task<string> AddSecondAdminAsync(TestMesh mesh, CancellationToken cancellationToken)
    {
        await mesh.StopAsync(2);
        mesh.SetOpenAccess(2, true);
        mesh.StartAgain(2);
        await using var recovery = Client(mesh, 2);
        string token;
        while (true)
        {
            try
            {
                token = await MeshAccess.AddAsync(recovery, "recovered", AccessRole.Admin, cancellationToken);
                break;
            }
            catch (MeshClientException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(50, cancellationToken); // the node still joining the mesh
            }
        }

        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion(MeshAccess.Collection) == mesh[0].GetDataVersion(MeshAccess.Collection)), cancellationToken);
        await mesh.StopAsync(2);
        mesh.SetOpenAccess(2, false);
        mesh.StartAgain(2);
        return token;
    }

    [Test]
    public async Task A_node_started_with_open_access_ignores_the_list_and_one_restarted_from_its_files_enforces_it(CancellationToken cancellationToken)
    {
        var root = Directory.CreateTempSubdirectory("mycelis-access-").FullName;
        try
        {
            await using var mesh = await StartAsync(cancellationToken, root);
            await using (var open = Client(mesh, 0))
            {
                await open.ChangeCollectionAsync(CollectionChange.Add("orders"), cancellationToken);
                await MeshAccess.AddAsync(open, "admin", AccessRole.Admin, cancellationToken);
            }

            await WaitForListAsync(mesh, 1, cancellationToken);
            var recovered = await AddSecondAdminAsync(mesh, cancellationToken);

            // Node 2 started again from its files, without open access: it enforces the list at once.
            await using var anonymous = Client(mesh, 2);
            var refused = await Assert.ThrowsAsync<MeshAccessDeniedException>(() => anonymous.GetMetadataAsync(cancellationToken));
            await using var admin = Client(mesh, 2, recovered);
            var identities = await MeshAccess.ListAsync(admin, cancellationToken);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(refused, Is.Not.Null);
                Assert.That(identities.Select(i => i.Name), Is.EqualTo(new[] { "admin", "recovered" }));
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true); // the mesh deletes it when it is disposed
            }
        }
    }
}
