using Mycelis.Mesh;

namespace Mycelis.Cli;

/// <param name="Execute">Runs the command with its arguments; returns <c>false</c> to leave the shell.</param>
internal sealed record Command(
    string Name,
    string Description,
    Func<string[], CancellationToken, Task<bool>> Execute,
    params string[] Aliases)
{
    /// <summary>Argument syntax shown by <c>help</c>, e.g. <c>&lt;rank&gt;</c>.</summary>
    public string Arguments { get; init; } = "";
}

/// <summary>Reads commands line by line and runs them against a mesh client.</summary>
internal sealed class CommandShell
{
    private readonly IMeshClient client;
    private readonly TextReader input;
    private readonly TextWriter output;
    private readonly bool interactive;
    private readonly List<Command> commands = [];
    private readonly Dictionary<string, Command> byName = new(StringComparer.OrdinalIgnoreCase);

    public CommandShell(IMeshClient client, TextReader input, TextWriter output, bool interactive)
    {
        this.client = client;
        this.input = input;
        this.output = output;
        this.interactive = interactive;

        Add(new Command("help", "List the available commands.", HelpAsync));
        Add(new Command("mesh", "Show the mesh topology as seen by the connected node (switching away from an inactive one).", MeshAsync));
        Add(new Command("start", "Make the node of that rank active again.", (a, ct) => NodeCommandAsync("start", NodeCommand.Start, a, ct))
        {
            Arguments = "<rank>",
        });
        Add(new Command("stop", "Make the node of that rank inactive (no heartbeats, seen disabled).", (a, ct) => NodeCommandAsync("stop", NodeCommand.Stop, a, ct))
        {
            Arguments = "<rank>",
        });
        Add(new Command("exit", "Leave the client.", (_, _) => Task.FromResult(false), "quit"));
    }

    public IReadOnlyList<Command> Commands => commands;

    /// <summary>Runs commands until end of input or an exit command.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (interactive)
            {
                await output.WriteAsync($"mycelis [{client.ConnectedNode?.ToString() ?? "not connected"}]> ");
                await output.FlushAsync(cancellationToken);
            }

            var line = await input.ReadLineAsync(cancellationToken);
            if (line is null || !await ExecuteAsync(line, cancellationToken))
            {
                break;
            }
        }
    }

    /// <summary>Runs one command line. Returns <c>false</c> when the shell should stop.</summary>
    public async Task<bool> ExecuteAsync(string line, CancellationToken cancellationToken)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            return true;
        }

        if (!byName.TryGetValue(words[0], out var command))
        {
            await output.WriteLineAsync($"Unknown command '{words[0]}'. Type 'help' for the list of commands.");
            return true;
        }

        try
        {
            return await command.Execute(words[1..], cancellationToken);
        }
        catch (MeshClientException ex)
        {
            await output.WriteLineAsync($"error: {ex.Message}");
            return true;
        }
    }

    private void Add(Command command)
    {
        commands.Add(command);
        foreach (var name in command.Aliases.Prepend(command.Name))
        {
            byName.Add(name, command);
        }
    }

    private async Task<bool> HelpAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var names = commands.ToDictionary(
            c => c,
            c => string.Join(", ", c.Aliases.Prepend(c.Name)) + (c.Arguments.Length > 0 ? " " + c.Arguments : ""));
        var width = names.Values.Max(n => n.Length);

        await output.WriteLineAsync("Commands:");
        foreach (var command in commands)
        {
            await output.WriteLineAsync($"  {names[command].PadRight(width)}  {command.Description}");
        }

        return true;
    }

    private async Task<bool> MeshAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments.Length > 0)
        {
            await output.WriteLineAsync("'mesh' takes no arguments.");
            return true;
        }

        var before = client.ConnectedNode;
        var topology = await client.GetTopologyAsync(cancellationToken);
        if (!topology.SourceIsActive)
        {
            await output.WriteLineAsync($"note: {topology.Source} is inactive and no other node is active; its view is not current.");
        }
        else if (before is not null && topology.Source != before)
        {
            await output.WriteLineAsync($"note: {before} is inactive or unreachable; now connected to {topology.Source}.");
        }

        await output.WriteAsync(TopologyFormatter.Format(topology));
        return true;
    }

    private async Task<bool> NodeCommandAsync(string name, NodeCommand command, string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments.Length != 1 || !int.TryParse(arguments[0], out var rank) || rank < 0)
        {
            await output.WriteLineAsync($"Usage: {name} <rank>");
            return true;
        }

        var result = await client.SendCommandAsync(command, rank, cancellationToken);
        var node = $"Node {result.Node} (rank {rank})";
        var state = command == NodeCommand.Stop ? "inactive" : "active";
        await output.WriteLineAsync(result.Status switch
        {
            NodeCommandStatus.Done => $"{node} is now {state}.",
            NodeCommandStatus.Unchanged => $"{node} is already {state}.",
            NodeCommandStatus.UnknownNode => $"No node with rank {rank}.",
            NodeCommandStatus.Unreachable => $"{node} could not be reached from {client.ConnectedNode?.ToString() ?? "the connected node"}.",
            _ => $"{node}: unexpected status {result.Status}.",
        });
        return true;
    }
}
