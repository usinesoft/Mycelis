using Mycelis.Mesh;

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
            Assert.That(shell.Commands.Select(c => c.Name), Is.EqualTo(new[] { "help", "mesh", "start", "stop", "exit" }));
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
    public async Task Mesh_notes_a_switch_away_from_the_connected_node()
    {
        var (shell, output) = CreateShell(new FakeClient { ConnectedNode = Node0, Topology = Topology });

        await shell.ExecuteAsync("mesh", CancellationToken.None);

        Assert.That(output.ToString(), Does.StartWith("note: 127.0.0.1:6100 is inactive or unreachable; now connected to 127.0.0.1:6101."));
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

        public IReadOnlyList<NodeAddress> Nodes => [Node0];

        public NodeAddress? ConnectedNode { get; set; }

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
