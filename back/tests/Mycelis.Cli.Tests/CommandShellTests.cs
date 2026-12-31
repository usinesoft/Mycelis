using System.Text;
using Mycelis.Mesh;
using Mycelis.Shell;

namespace Mycelis.Cli.Tests;

public class CommandShellTests
{
    private static readonly NodeAddress Node0 = NodeAddress.Parse("127.0.0.1:6100");
    private static readonly NodeAddress Node1 = NodeAddress.Parse("127.0.0.1:6101");
    private static readonly NodeAddress Node2 = NodeAddress.Parse("127.0.0.1:6102");

    private static readonly MeshTopologySnapshot Topology = new(
        Node1,
        0,
        [
            new TopologyNode(Node0, 0, NodeState.Active, NodeRole.Controller),
            new TopologyNode(Node1, 1, NodeState.Active, NodeRole.Slave),
            new TopologyNode(Node2, 2, NodeState.Disabled, null),
        ]);

    [Test]
    public async Task Help_lists_every_command()
    {
        var (shell, output) = CreateShell(new FakeClient());

        await shell.ExecuteAsync("help", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.ToString(), Does.Contain("help").And.Contain("mesh").And.Contain("exit, quit"));
            Assert.That(output.ToString(), Does.Contain("start <rank>").And.Contain("stop <rank>"));
            Assert.That(shell.Commands.Select(c => c.Name), Is.EqualTo(new[] { "help", "mesh", "start", "stop", "collections", "add", "remove", "rename", "change", "changemany", "feed", "delete", "get", "getall", "access", "secrets", "exit" }));
        }
    }

    [Test]
    public async Task Mesh_prints_the_topology_table()
    {
        var (shell, output) = CreateShell(new FakeClient { Topology = Topology });

        await shell.ExecuteAsync("mesh", CancellationToken.None);

        Assert.That(output.ToString(), Is.EqualTo(TopologyFormatter.Format(Topology)));
    }

    [Test]
    public async Task Change_puts_the_value_as_utf8_bytes_under_the_key()
    {
        var client = new FakeClient { PutResult = new DataChangeResult(DataChangeStatus.Done, 4, Node0) };
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync("change \" orders \" k1 \"hé llo\"", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Puts.Single().Collection, Is.EqualTo("orders"));
            Assert.That(client.Puts.Single().Item, Is.EqualTo(new DataItem("k1", [], System.Text.Encoding.UTF8.GetBytes("hé llo"))));
            Assert.That(output.ToString(), Is.EqualTo("'orders': 'k1' set (version 4, master 127.0.0.1:6100)." + Environment.NewLine));
        }
    }

    [TestCase(DataChangeStatus.UnknownCollection, "No collection named 'orders'.")]
    [TestCase(DataChangeStatus.NotMaster, "127.0.0.1:6100 is not the master of 'orders' (any more); try again.")]
    [TestCase(DataChangeStatus.Unreachable, "The master 127.0.0.1:6100 of 'orders' did not answer.")]
    public async Task Change_reports_a_refused_put(DataChangeStatus status, string expected)
    {
        var (shell, output) = CreateShell(new FakeClient { PutResult = new DataChangeResult(status, 0, Node0) });

        await shell.ExecuteAsync("change orders k v", CancellationToken.None);

        Assert.That(output.ToString(), Is.EqualTo(expected + Environment.NewLine));
    }

    [Test]
    public async Task Changemany_sends_every_pair_in_one_batch()
    {
        var client = new FakeClient { PutResult = new DataChangeResult(DataChangeStatus.Done, 5, Node0) };
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync("changemany orders a=1 b=x=y \"c=two words\"", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Batches.Single().Items.Select(i => (i.Key, System.Text.Encoding.UTF8.GetString(i.Value))),
                Is.EqualTo(new[] { ("a", "1"), ("b", "x=y"), ("c", "two words") }));
            Assert.That(output.ToString(), Is.EqualTo("'orders': 3 keys set in one change (version 5, master 127.0.0.1:6100)." + Environment.NewLine));
        }
    }

    [TestCase("changemany orders")]
    [TestCase("changemany orders novalue")]
    public async Task Changemany_needs_key_value_pairs(string line)
    {
        var client = new FakeClient();
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync(line, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.ToString(), Does.StartWith("Usage: changemany"));
            Assert.That(client.Batches, Is.Empty);
        }
    }

    [Test]
    public async Task Get_shows_the_value_or_says_the_key_is_missing()
    {
        var found = new DataQueryResult(DataChangeStatus.Done, 3, Node0, [new DataEntry("k1", 2, new DataItem("k1", [], System.Text.Encoding.UTF8.GetBytes("hello")))]);
        var (shell, output) = CreateShell(new FakeClient { QueryResult = found });
        var (missingShell, missingOutput) = CreateShell(new FakeClient { QueryResult = found with { Entries = [] } });

        await shell.ExecuteAsync("get orders k1", CancellationToken.None);
        await missingShell.ExecuteAsync("get orders k9", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.ToString(), Is.EqualTo("k1 = hello  (set at version 2; collection version 3, master 127.0.0.1:6100)" + Environment.NewLine));
            Assert.That(missingOutput.ToString(), Is.EqualTo("No key 'k9' in 'orders' (version 3, master 127.0.0.1:6100)." + Environment.NewLine));
        }
    }

    [Test]
    public async Task Getall_lists_the_items_by_key()
    {
        DataEntry Item(string key, string value) => new(key, key.Length, new DataItem(key, [], System.Text.Encoding.UTF8.GetBytes(value)));
        var client = new FakeClient { QueryResult = new DataQueryResult(DataChangeStatus.Done, 4, Node0, [Item("b", "2"), Item("aa", "1")]) };
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync("getall orders", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Queries.Single(), Is.EqualTo(("orders", (string?)null)));
            Assert.That(output.ToString().ReplaceLineEndings("\n"), Is.EqualTo("'orders' version 4 on master 127.0.0.1:6100: 2 items\n  aa = 1  (v2)\n  b  = 2  (v1)\n"));
        }
    }

    [Test]
    public async Task Feed_sends_the_whole_content_and_reports_an_unchanged_one()
    {
        var client = new FakeClient { PutResult = new DataChangeResult(DataChangeStatus.Done, 9, Node0) };
        var (shell, output) = CreateShell(client);
        var (sameShell, sameOutput) = CreateShell(new FakeClient { PutResult = new DataChangeResult(DataChangeStatus.Unchanged, 9, Node0) });

        await shell.ExecuteAsync("feed orders a=1 b=2", CancellationToken.None);
        await sameShell.ExecuteAsync("feed orders a=1 b=2", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Feeds.Single().Items.Select(i => i.Key), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(output.ToString(), Is.EqualTo("'orders' replaced by 2 keys (version 9, master 127.0.0.1:6100)." + Environment.NewLine));
            Assert.That(sameOutput.ToString(), Does.StartWith("'orders' already holds exactly these keys"));
        }
    }

    [Test]
    public async Task Delete_sends_the_key_to_the_client()
    {
        var client = new FakeClient { PutResult = new DataChangeResult(DataChangeStatus.Done, 7, Node0) };
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync("delete orders k1", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Deletes.Single(), Is.EqualTo(("orders", "k1")));
            Assert.That(output.ToString(), Is.EqualTo("'orders': 'k1' deleted (version 7, master 127.0.0.1:6100)." + Environment.NewLine));
        }
    }

    [Test]
    public async Task Change_reports_a_change_no_replica_confirmed()
    {
        var (shell, output) = CreateShell(new FakeClient { PutResult = new DataChangeResult(DataChangeStatus.NotReplicated, 2, Node0) });

        await shell.ExecuteAsync("change orders k v", CancellationToken.None);

        Assert.That(output.ToString(), Does.Contain("no other node confirmed it"));
    }

    [Test]
    public async Task Getall_reports_a_refused_read()
    {
        var (shell, output) = CreateShell(new FakeClient { QueryResult = new DataQueryResult(DataChangeStatus.TooLarge, 4, Node0, []) });

        await shell.ExecuteAsync("getall orders", CancellationToken.None);

        Assert.That(output.ToString(), Is.EqualTo("Too large for one message (MaxMessageSize)." + Environment.NewLine));
    }

    [TestCase("change orders k")]
    [TestCase("change orders k v extra")]
    public async Task Change_needs_three_arguments(string line)
    {
        var client = new FakeClient();
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync(line, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.ToString(), Does.StartWith("Usage: change <collection> <key> <value>"));
            Assert.That(client.Puts, Is.Empty);
        }
    }

    [Test]
    public async Task Change_notes_a_switch_away_from_the_connected_node()
    {
        var node1 = NodeAddress.Parse("127.0.0.1:6101");
        var (shell, output) = CreateShell(new FakeClient
        {
            ConnectedNode = Node0,
            SwitchTo = node1,
            ChangeResult = new CollectionChangeResult(CollectionChangeStatus.Done, 1, node1),
        });

        await shell.ExecuteAsync("add catalog", CancellationToken.None);

        Assert.That(output.ToString(), Is.EqualTo(
            "note: 127.0.0.1:6100 is inactive or unreachable; now connected to 127.0.0.1:6101." + Environment.NewLine
            + "Collection 'catalog' added (metadata v1, controller 127.0.0.1:6101)." + Environment.NewLine));
    }

    [Test]
    public async Task Mesh_notes_a_switch_away_from_the_connected_node()
    {
        var (shell, output) = CreateShell(new FakeClient { ConnectedNode = Node0, Topology = Topology });

        await shell.ExecuteAsync("mesh", CancellationToken.None);

        Assert.That(output.ToString(), Does.StartWith("note: 127.0.0.1:6100 is inactive or unreachable; now connected to 127.0.0.1:6101."));
    }

    [Test]
    public async Task Mesh_shows_locations_and_notes_a_move_to_a_closer_node()
    {
        var located = new MeshTopologySnapshot(Node1, 0,
        [
            new TopologyNode(Node0, 0, NodeState.Active, NodeRole.Controller, new NodeLocation("dc1", "r1")),
            new TopologyNode(Node1, 1, NodeState.Active, NodeRole.Slave, new NodeLocation("dc2", null)),
            new TopologyNode(Node2, 2, NodeState.Disabled, null),
        ]);
        var (shell, output) = CreateShell(new FakeClient { ConnectedNode = Node0, Topology = located, Location = new NodeLocation("dc2", "r1") });

        await shell.ExecuteAsync("mesh", CancellationToken.None);
        var lines = output.ToString().Split(Environment.NewLine);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines[0], Is.EqualTo("note: now connected to 127.0.0.1:6101, closer to dc2/r1 than 127.0.0.1:6100."));
            Assert.That(lines, Has.Some.EqualTo("Rank  Address         State     Role        Location"));
            Assert.That(lines, Has.Some.EqualTo("   0  127.0.0.1:6100  active    controller  dc1/r1"));
            Assert.That(lines, Has.Some.EqualTo("   2  127.0.0.1:6102  disabled  -           ?"));
        }
    }

    [Test]
    public async Task Mesh_warns_when_only_an_inactive_node_answers()
    {
        var inactive = new MeshTopologySnapshot(Node0, 0, [new TopologyNode(Node0, 0, NodeState.Disabled, NodeRole.HomeAlone)]);
        var (shell, output) = CreateShell(new FakeClient { ConnectedNode = Node0, Topology = inactive });

        await shell.ExecuteAsync("mesh", CancellationToken.None);

        Assert.That(output.ToString(), Does.StartWith("note: 127.0.0.1:6100 is inactive and no other node is active"));
    }

    [Test]
    public async Task Client_errors_are_reported_and_the_shell_continues()
    {
        var (shell, output) = CreateShell(new FakeClient { Error = new MeshClientException("No node available.") });

        var keepGoing = await shell.ExecuteAsync("mesh", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(keepGoing, Is.True);
            Assert.That(output.ToString(), Does.Contain("error: No node available."));
        }
    }

    [TestCase("bogus")]
    [TestCase("bogus with args")]
    public async Task Unknown_command_points_to_help(string line)
    {
        var (shell, output) = CreateShell(new FakeClient());

        await shell.ExecuteAsync(line, CancellationToken.None);

        Assert.That(output.ToString(), Does.Contain("Unknown command 'bogus'").And.Contain("help"));
    }

    [TestCase("MESH")]
    [TestCase("  mesh  ")]
    public async Task Commands_are_case_insensitive_and_trimmed(string line)
    {
        var client = new FakeClient { Topology = Topology };
        var (shell, _) = CreateShell(client);

        await shell.ExecuteAsync(line, CancellationToken.None);

        Assert.That(client.TopologyRequests, Is.EqualTo(1));
    }

    [TestCase("stop 1", NodeCommand.Stop, NodeCommandStatus.Done, "Node 127.0.0.1:6101 (rank 1) is now inactive.")]
    [TestCase("START 1", NodeCommand.Start, NodeCommandStatus.Done, "Node 127.0.0.1:6101 (rank 1) is now active.")]
    [TestCase("stop 1", NodeCommand.Stop, NodeCommandStatus.Unchanged, "Node 127.0.0.1:6101 (rank 1) is already inactive.")]
    [TestCase("start 1", NodeCommand.Start, NodeCommandStatus.Unreachable, "Node 127.0.0.1:6101 (rank 1) could not be reached from 127.0.0.1:6100.")]
    public async Task Start_and_stop_send_the_command_and_report_the_outcome(string line, NodeCommand command, NodeCommandStatus status, string expected)
    {
        var client = new FakeClient { ConnectedNode = Node0, CommandResult = new NodeCommandResult(status, Node1) };
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync(line, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Commands, Is.EqualTo(new[] { (command, 1) }));
            Assert.That(output.ToString().TrimEnd(), Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task Unknown_rank_is_reported()
    {
        var (shell, output) = CreateShell(new FakeClient { CommandResult = new NodeCommandResult(NodeCommandStatus.UnknownNode, null) });

        await shell.ExecuteAsync("stop 7", CancellationToken.None);

        Assert.That(output.ToString().TrimEnd(), Is.EqualTo("No node with rank 7."));
    }

    [TestCase("stop")]
    [TestCase("stop x")]
    [TestCase("stop -1")]
    [TestCase("stop 1 2")]
    public async Task Start_and_stop_need_one_rank(string line)
    {
        var client = new FakeClient();
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync(line, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.ToString().TrimEnd(), Is.EqualTo("Usage: stop <rank>"));
            Assert.That(client.Commands, Is.Empty);
        }
    }

    [Test]
    public async Task Collections_lists_the_metadata_of_the_connected_node()
    {
        var metadata = MeshMetadata.Initial;
        metadata.TryApply(CollectionChange.Add("orders"), [Node0, Node1], out metadata);
        metadata!.TryApply(CollectionChange.Add("my users", "{\"keys\":2}"), [Node0, Node1], out metadata);
        var (shell, output) = CreateShell(new FakeClient { ConnectedNode = Node1, Metadata = metadata! });

        await shell.ExecuteAsync("collections", CancellationToken.None);

        Assert.That(output.ToString().ReplaceLineEndings("\n"), Is.EqualTo(
            "Metadata v2 on 127.0.0.1:6101: 2 collections\n  orders    master 127.0.0.1:6100\n  my users  master 127.0.0.1:6101  {\"keys\":2}\n"));
    }

    [TestCase("add orders", CollectionOperation.Add, "orders", null, "Collection 'orders' added (metadata v3, controller 127.0.0.1:6100).")]
    [TestCase("add \"my orders\"", CollectionOperation.Add, "my orders", null, "Collection 'my orders' added (metadata v3, controller 127.0.0.1:6100).")]
    [TestCase("remove orders", CollectionOperation.Remove, "orders", null, "Collection 'orders' removed (metadata v3, controller 127.0.0.1:6100).")]
    [TestCase("rename a \" b \"", CollectionOperation.Rename, "a", "b", "Collection 'a' renamed to 'b' (metadata v3, controller 127.0.0.1:6100).")]
    public async Task Collection_changes_are_sent_trimmed_and_reported(string line, CollectionOperation operation, string name, string? newName, string expected)
    {
        var client = new FakeClient { ChangeResult = new CollectionChangeResult(CollectionChangeStatus.Done, 3, Node0) };
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync(line, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Changes, Is.EqualTo(new[] { new CollectionChange(operation, name, newName) }));
            Assert.That(output.ToString().TrimEnd(), Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task Add_sends_the_settings_and_explains_a_refusal()
    {
        var client = new FakeClient { ChangeResult = new CollectionChangeResult(CollectionChangeStatus.InvalidSettings, 3, Node0, "\"keys\" is a whole number from 1 to 64.") };
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync("add orders '{\"keys\": 99}'", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Changes, Is.EqualTo(new[] { CollectionChange.Add("orders", "{\"keys\": 99}") }));
            Assert.That(output.ToString().TrimEnd(), Is.EqualTo("The controller refused the settings: \"keys\" is a whole number from 1 to 64."));
        }
    }

    [TestCase(CollectionChangeStatus.AlreadyExists, "A collection named 'b' already exists.")]
    [TestCase(CollectionChangeStatus.NotFound, "No collection named 'a'.")]
    [TestCase(CollectionChangeStatus.NoController, "127.0.0.1:6101 sees no controller")]
    [TestCase(CollectionChangeStatus.Unreachable, "The controller 127.0.0.1:6100 did not answer.")]
    public async Task Refused_changes_are_explained(CollectionChangeStatus status, string expected)
    {
        var client = new FakeClient { ConnectedNode = Node1, ChangeResult = new CollectionChangeResult(status, 1, Node0) };
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync("rename a b", CancellationToken.None);

        Assert.That(output.ToString(), Does.StartWith(expected));
    }

    [TestCase("add", "Usage: add <name> [<settings>]")]
    [TestCase("add a b c", "Usage: add <name> [<settings>]")]
    [TestCase("remove a b", "Usage: remove <name>")]
    [TestCase("rename a", "Usage: rename <name> <new-name>")]
    [TestCase("add \"  \"", "'  ' is not a valid collection name.")]
    [TestCase("add \"open", "Unbalanced quote.")]
    [TestCase("add 'open", "Unbalanced quote.")]
    public async Task Bad_collection_commands_send_nothing(string line, string expected)
    {
        var client = new FakeClient();
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync(line, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.ToString().TrimEnd(), Is.EqualTo(expected));
            Assert.That(client.Changes, Is.Empty);
        }
    }

    [TestCase("a b  c", new[] { "a", "b", "c" })]
    [TestCase("add \"my orders\" x", new[] { "add", "my orders", "x" })]
    [TestCase("a\"b c\"d", new[] { "ab cd" })]
    [TestCase("x \"\"", new[] { "x", "" })]
    [TestCase("   ", new string[0])]
    [TestCase("set app db '{\"host\": \"x\"}'", new[] { "set", "app", "db", "{\"host\": \"x\"}" })]
    [TestCase("say \"it's\" 'a \"b\"'", new[] { "say", "it's", "a \"b\"" })]
    public void Tokenize_splits_on_spaces_and_honours_quotes(string line, string[] expected)
    {
        Assert.That(CommandShell.Tokenize(line), Is.EqualTo(expected));
    }

    [Test]
    public async Task Run_executes_lines_until_exit()
    {
        var client = new FakeClient { Topology = Topology };
        var output = new StringWriter();
        var shell = new CommandShell(client, new StringReader("mesh\n\nquit\nmesh\n"), output, interactive: false);

        await shell.RunAsync(CancellationToken.None);

        Assert.That(client.TopologyRequests, Is.EqualTo(1));
    }

    [Test]
    public async Task Run_stops_at_end_of_input()
    {
        var output = new StringWriter();
        var shell = new CommandShell(new FakeClient(), new StringReader("help"), output, interactive: false);

        await shell.RunAsync(CancellationToken.None);

        Assert.That(output.ToString(), Does.StartWith("Commands:"));
    }

    [Test]
    public async Task Interactive_prompt_shows_the_connected_node()
    {
        var output = new StringWriter();
        var shell = new CommandShell(new FakeClient { ConnectedNode = Node1 }, new StringReader(""), output, interactive: true);

        await shell.RunAsync(CancellationToken.None);

        Assert.That(output.ToString(), Is.EqualTo("mycelis [127.0.0.1:6101]> "));
    }

    [Test]
    public async Task A_product_adds_commands_listed_before_exit()
    {
        var client = new FakeClient();
        var (shell, output) = CreateShell(client);
        shell.Add(new Command("resolve", "Resolve a collection's references.", async (arguments, ct) =>
        {
            var result = await shell.Client.RequestAsync(arguments[0], "resolve", Encoding.UTF8.GetBytes(arguments[1]), ct);
            await shell.Output.WriteLineAsync($"{result.Status}: {Encoding.UTF8.GetString(result.Body)}");
            return true;
        })
        {
            Arguments = "<collection> <text>",
        });

        await shell.ExecuteAsync("resolve orders \"a b\"", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(shell.Commands.Select(c => c.Name).TakeLast(2), Is.EqualTo(new[] { "resolve", "exit" }));
            Assert.That(client.Requests.Select(r => (r.Collection, r.Operation)), Is.EqualTo(new[] { ("orders", "resolve") }));
            Assert.That(output.ToString(), Is.EqualTo("Done: orders:a b" + Environment.NewLine));
            Assert.That(() => shell.Add(new Command("get", "again", (_, _) => Task.FromResult(true))), Throws.ArgumentException);
            Assert.That(() => shell.Add(new Command("other", "alias taken", (_, _) => Task.FromResult(true), "quit")), Throws.ArgumentException);
        }
    }

    [Test]
    public async Task A_rejected_change_shows_the_reason()
    {
        var client = new FakeClient { PutResult = new DataChangeResult(DataChangeStatus.Rejected, 2, Node0, "'k' is not valid JSON") };
        var (shell, output) = CreateShell(client);

        await shell.ExecuteAsync("change orders k {oops", CancellationToken.None);

        Assert.That(output.ToString(), Is.EqualTo("Rejected: 'k' is not valid JSON" + Environment.NewLine));
    }

    [Test]
    public async Task Secrets_adds_a_certificate_by_its_public_part_and_reports_refusals()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        using var certificate = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=next", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(1));
        var file = Path.Combine(Path.GetTempPath(), $"mycelis-next-{Guid.NewGuid():N}.cer");
        await File.WriteAllBytesAsync(file, certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert));
        try
        {
            var done = new FakeClient { ChangeResult = new CollectionChangeResult(CollectionChangeStatus.Done, 4, Node0) };
            var (shell, output) = CreateShell(done);
            await shell.ExecuteAsync($"secrets add-certificate \"{file}\"", CancellationToken.None);
            await shell.ExecuteAsync("secrets", CancellationToken.None);

            var refusing = new FakeClient { ChangeResult = new CollectionChangeResult(CollectionChangeStatus.InvalidSettings, 4, Node0, "The nodes use it.") };
            var (refusingShell, refused) = CreateShell(refusing);
            await refusingShell.ExecuteAsync("secrets remove-certificate " + new string('a', 64), CancellationToken.None);
            await refusingShell.ExecuteAsync("secrets remove-certificate abc", CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(done.Changes.Single().Operation, Is.EqualTo(CollectionOperation.AddSecretCertificate));
                Assert.That(done.Changes.Single().Certificate, Is.EqualTo(certificate.RawData), "only the public part is sent");
                Assert.That(output.ToString(), Does.Contain("now wrapped for " + certificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)));
                Assert.That(output.ToString(), Does.Contain("No key for secret collections yet"));
                Assert.That(refusing.Changes.Single().Certificate, Is.EqualTo(Enumerable.Repeat((byte)0xAA, 32)));
                Assert.That(refused.ToString(), Does.Contain("refused: The nodes use it."));
                Assert.That(refused.ToString(), Does.Contain("error: 'abc' is not a certificate's SHA-256"));
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static (CommandShell Shell, StringWriter Output) CreateShell(IMeshClient client)
    {
        var output = new StringWriter();
        return (new CommandShell(client, TextReader.Null, output, interactive: false), output);
    }

    private sealed class FakeClient : IMeshClient
    {
        public MeshTopologySnapshot? Topology { get; init; }

        public MeshClientException? Error { get; init; }

        public int TopologyRequests { get; private set; }

        public NodeCommandResult? CommandResult { get; init; }

        public List<(NodeCommand Command, int Rank)> Commands { get; } = [];

        public MeshMetadata Metadata { get; init; } = MeshMetadata.Initial;

        public CollectionChangeResult? ChangeResult { get; init; }

        public List<CollectionChange> Changes { get; } = [];

        public Task<MeshMetadata> GetMetadataAsync(CancellationToken cancellationToken = default) => Task.FromResult(Metadata);

        public Task<CollectionChangeResult> ChangeCollectionAsync(CollectionChange change, CancellationToken cancellationToken = default)
        {
            Changes.Add(change);
            ConnectedNode = SwitchTo ?? ConnectedNode;
            return Task.FromResult(ChangeResult!);
        }

        public DataChangeResult? PutResult { get; init; }

        public List<(string Collection, DataItem Item)> Puts { get; } = [];

        public Task<DataChangeResult> PutAsync(string collection, DataItem item, CancellationToken cancellationToken = default)
        {
            Puts.Add((collection, item));
            return Task.FromResult(PutResult!);
        }

        public List<(string Collection, IReadOnlyList<DataItem> Items)> Batches { get; } = [];

        public Task<DataChangeResult> PutManyAsync(string collection, IReadOnlyList<DataItem> items, CancellationToken cancellationToken = default)
        {
            Batches.Add((collection, items));
            return Task.FromResult(PutResult!);
        }

        public List<(string Collection, string Key)> Deletes { get; } = [];

        public Task<DataChangeResult> DeleteAsync(string collection, string key, CancellationToken cancellationToken = default)
        {
            Deletes.Add((collection, key));
            return Task.FromResult(PutResult!);
        }

        public List<(string Collection, IReadOnlyList<DataItem> Items)> Feeds { get; } = [];

        public Task<DataChangeResult> FeedAsync(string collection, IReadOnlyList<DataItem> items, CancellationToken cancellationToken = default)
        {
            Feeds.Add((collection, items));
            return Task.FromResult(PutResult!);
        }

        public Task<DataChangeResult> ApplyAsync(string collection, IReadOnlyList<DataOperation> operations, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public List<(string Collection, string Operation, byte[] Body)> Requests { get; } = [];

        public Task<ProductResult> RequestAsync(string collection, string operation, byte[] body, CancellationToken cancellationToken = default)
        {
            Requests.Add((collection, operation, body));
            return Task.FromResult(new ProductResult(ProductStatus.Done, 4, Node0, Encoding.UTF8.GetBytes(collection + ":" + Encoding.UTF8.GetString(body))));
        }

        public DataQueryResult? QueryResult { get; init; }

        public List<(string Collection, string? Key)> Queries { get; } = [];

        public Task<DataQueryResult> GetOneAsync(string collection, string key, CancellationToken cancellationToken = default)
        {
            Queries.Add((collection, key));
            return Task.FromResult(QueryResult!);
        }

        public Task<DataQueryResult> GetAllAsync(string collection, CancellationToken cancellationToken = default)
        {
            Queries.Add((collection, null));
            return Task.FromResult(QueryResult!);
        }

        /// <summary>The node the client moves to during a collection change.</summary>
        public NodeAddress? SwitchTo { get; init; }

        public IReadOnlyList<NodeAddress> Nodes => [Node0];

        public NodeAddress? ConnectedNode { get; set; }

        public NodeLocation Location { get; init; } = NodeLocation.None;

        public Task<NodeAddress> ConnectAsync(CancellationToken cancellationToken = default) => Task.FromResult(Node0);

        public Task<MeshTopologySnapshot> GetTopologyAsync(CancellationToken cancellationToken = default)
        {
            TopologyRequests++;
            ConnectedNode = Topology?.Source ?? ConnectedNode;
            return Error is not null ? Task.FromException<MeshTopologySnapshot>(Error) : Task.FromResult(Topology!);
        }

        public Task<NodeCommandResult> SendCommandAsync(NodeCommand command, int rank, CancellationToken cancellationToken = default)
        {
            Commands.Add((command, rank));
            return Error is not null ? Task.FromException<NodeCommandResult>(Error) : Task.FromResult(CommandResult!);
        }
    }
}

public class TopologyFormatterTests
{
    [Test]
    public void Table_shows_ranks_states_roles_and_the_answering_node()
    {
        var topology = new MeshTopologySnapshot(
            NodeAddress.Parse("127.0.0.1:6101"),
            0,
            [
                new TopologyNode(NodeAddress.Parse("127.0.0.1:6100"), 0, NodeState.Active, NodeRole.Controller),
                new TopologyNode(NodeAddress.Parse("127.0.0.1:6101"), 1, NodeState.Active, NodeRole.Slave),
                new TopologyNode(NodeAddress.Parse("127.0.0.1:6102"), 2, NodeState.Disabled, null),
            ]);

        var text = TopologyFormatter.Format(topology).ReplaceLineEndings("\n");

        Assert.That(text, Is.EqualTo("""
            Topology seen by 127.0.0.1:6101 (metadata v0)
            Controller: 127.0.0.1:6100

            Rank  Address         State     Role
               0  127.0.0.1:6100  active    controller
             * 1  127.0.0.1:6101  active    slave
               2  127.0.0.1:6102  disabled  -
            * answering node

            """.ReplaceLineEndings("\n")));
    }

    [Test]
    public void Home_alone_node_has_no_controller()
    {
        var self = NodeAddress.Parse("127.0.0.1:6100");
        var topology = new MeshTopologySnapshot(self, 0, [new TopologyNode(self, 0, NodeState.Active, NodeRole.HomeAlone)]);

        Assert.That(TopologyFormatter.Format(topology), Does.Contain("Controller: none").And.Contain("home-alone"));
    }
}
