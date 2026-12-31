using System.Text;
using Mycelis.Mesh;

namespace Mycelis.Shell;

/// <summary>A shell command.</summary>
/// <param name="Execute">Runs the command with its arguments; returns <c>false</c> to leave the shell.</param>
public sealed record Command(
    string Name,
    string Description,
    Func<string[], CancellationToken, Task<bool>> Execute,
    params string[] Aliases)
{
    /// <summary>Argument syntax shown by <c>help</c>, e.g. <c>&lt;rank&gt;</c>.</summary>
    public string Arguments { get; init; } = "";
}

/// <summary>
/// Reads commands line by line and runs them against a mesh client. A product adds its own commands with
/// <see cref="Add"/>; they write to <see cref="Output"/> and use <see cref="Client"/> (for instance
/// <see cref="IMeshClient.RequestAsync"/>).
/// </summary>
public sealed class CommandShell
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

        Register(new Command("help", "List the available commands.", HelpAsync));
        Register(new Command("mesh", "Show the mesh topology as seen by the connected node (switching away from an inactive one).", MeshAsync));
        Register(new Command("start", "Make the node of that rank active again.", (a, ct) => NodeCommandAsync("start", NodeCommand.Start, a, ct))
        {
            Arguments = "<rank>",
        });
        Register(new Command("stop", "Make the node of that rank inactive (no heartbeats, seen disabled).", (a, ct) => NodeCommandAsync("stop", NodeCommand.Stop, a, ct))
        {
            Arguments = "<rank>",
        });
        Register(new Command("collections", "List the collections (metadata held by the connected node).", CollectionsAsync));
        Register(new Command(
            "add", "Add a collection, with the product's settings if given. Quote names with spaces: add \"my orders\" '{\"keys\": 2}'.",
            (a, ct) => ChangeAsync(CollectionOperation.Add, a, ct))
        {
            Arguments = "<name> [<settings>]",
        });
        Register(new Command("remove", "Remove a collection.", (a, ct) => ChangeAsync(CollectionOperation.Remove, a, ct))
        {
            Arguments = "<name>",
        });
        Register(new Command("rename", "Rename a collection.", (a, ct) => ChangeAsync(CollectionOperation.Rename, a, ct))
        {
            Arguments = "<name> <new-name>",
        });
        Register(new Command("change", "Set a key of a collection to a value (UTF-8 bytes), on the collection's master.", ChangeDataAsync)
        {
            Arguments = "<collection> <key> <value>",
        });
        Register(new Command("changemany", "Set many keys at once, as one change (one version) on the collection's master.", ChangeManyAsync)
        {
            Arguments = "<collection> <key>=<value>...",
        });
        Register(new Command("feed", "Replace the whole content of a collection with these keys, as one new version (no pairs: empty it).", FeedAsync)
        {
            Arguments = "<collection> [<key>=<value>...]",
        });
        Register(new Command("delete", "Delete a key of a collection, on the collection's master.", DeleteAsync)
        {
            Arguments = "<collection> <key>",
        });
        Register(new Command("get", "Show the value of a key, read on the collection's master.", GetAsync)
        {
            Arguments = "<collection> <key>",
        });
        Register(new Command("getall", "List every key and value of a collection, read on its master.", GetAllAsync)
        {
            Arguments = "<collection>",
        });
        Register(new Command(
            "access",
            "The mesh's access list (admin): list the identities, add one (prints its token, shown once), change its role, renew its token, remove it. No identity: the mesh is open; the first one must be an admin.",
            AccessAsync)
        {
            Arguments = "[list | add <name> <read|write|admin> | role <name> <role> | renew <name> | remove <name>]",
        });
        Register(new Command(
            "secrets",
            "The certificates the key of secret (#) collections is wrapped for (admin). To replace the mesh certificate: add-certificate the new one (its .cer/.pem, or its .pfx with the password in MYCELIS_CERTIFICATE_PASSWORD), switch every node to the new PFX, then remove-certificate the old one.",
            SecretsAsync)
        {
            Arguments = "[list | add-certificate <file> | remove-certificate <sha256>]",
        });
        Register(new Command("exit", "Leave the client.", (_, _) => Task.FromResult(false), "quit"));
    }

    public IReadOnlyList<Command> Commands => commands;

    /// <summary>The client the commands run against.</summary>
    public IMeshClient Client => client;

    /// <summary>Where commands write their results.</summary>
    public TextWriter Output => output;

    /// <summary>Adds a command, listed by <c>help</c> before <c>exit</c>.</summary>
    /// <exception cref="ArgumentException">A command already has that name or alias.</exception>
    public void Add(Command command)
    {
        ArgumentNullException.ThrowIfNull(command);
        Register(command, commands.FindIndex(c => c.Name == "exit"));
    }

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
        var words = Tokenize(line);
        if (words is null)
        {
            await output.WriteLineAsync("Unbalanced quote.");
            return true;
        }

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
        catch (Exception ex) when (ex is MeshClientException or ArgumentException or FormatException or IOException)
        {
            await output.WriteLineAsync($"error: {ex.Message}");
            return true;
        }
    }

    private void Register(Command command, int position = -1)
    {
        var names = command.Aliases.Prepend(command.Name).ToList();
        if (names.FirstOrDefault(byName.ContainsKey) is { } taken)
        {
            throw new ArgumentException($"A command is already named '{taken}'.", nameof(command));
        }

        commands.Insert(position < 0 ? commands.Count : position, command);
        foreach (var name in names)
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
            await output.WriteLineAsync(SwitchNote(before, topology.Source, topology));
        }

        await output.WriteAsync(TopologyFormatter.Format(topology));
        return true;
    }

    /// <summary>Why the client now talks to <paramref name="now"/>: <paramref name="before"/> failed, or (with a location) a closer node.</summary>
    private string SwitchNote(NodeAddress before, NodeAddress now, MeshTopologySnapshot? topology = null)
    {
        var wanted = client.Location;
        if (wanted.IsNone)
        {
            return $"note: {before} is inactive or unreachable; now connected to {now}.";
        }

        NodeLocation? LocationOf(NodeAddress node) => topology?.Nodes.FirstOrDefault(n => n.Address == node)?.Location;
        return topology is not null && NodeLocation.Closeness(wanted, LocationOf(now)) > NodeLocation.Closeness(wanted, LocationOf(before))
            ? $"note: now connected to {now}, closer to {wanted} than {before}."
            : $"note: now connected to {now} (was {before}: inactive, unreachable, or farther from {wanted}).";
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

    private async Task<bool> CollectionsAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments.Length > 0)
        {
            await output.WriteLineAsync("'collections' takes no arguments.");
            return true;
        }

        var metadata = await client.GetMetadataAsync(cancellationToken);
        var collections = metadata.Collections.Where(n => !MeshAccess.IsReserved(n)).ToList(); // the access list: 'access'
        var count = collections.Count;
        await output.WriteLineAsync($"Metadata v{metadata.Version} on {client.ConnectedNode}: {count} collection{(count == 1 ? "" : "s")}");
        var width = collections.Select(n => n.Length).DefaultIfEmpty(0).Max();
        foreach (var name in collections)
        {
            var settings = metadata.SettingsOf(name);
            await output.WriteLineAsync($"  {name.PadRight(width)}  master {metadata.MasterOf(name)}{(settings is null ? "" : "  " + settings)}");
        }

        return true;
    }

    private async Task<bool> AccessAsync(string[] arguments, CancellationToken cancellationToken)
    {
        const string usage = "Usage: access [list | add <name> <read|write|admin> | role <name> <role> | renew <name> | remove <name>]";
        try
        {
            switch (arguments)
            {
                case [] or ["list"]:
                    var identities = await MeshAccess.ListAsync(client, cancellationToken);
                    if (identities.Count == 0)
                    {
                        await output.WriteLineAsync("No identities: the mesh is open (every client is admin). Add an admin first: access add <name> admin");
                        break;
                    }

                    var width = identities.Max(i => i.Name.Length);
                    await output.WriteLineAsync($"{identities.Count} identit{(identities.Count == 1 ? "y" : "ies")}:");
                    foreach (var identity in identities)
                    {
                        await output.WriteLineAsync($"  {identity.Name.PadRight(width)}  {identity.Role.ToString().ToLowerInvariant()}");
                    }

                    break;

                case ["add", var name, var role]:
                    var token = await MeshAccess.AddAsync(client, name, MeshAccess.ParseRole(role), cancellationToken);
                    await WriteTokenAsync(name, token);
                    break;

                case ["role", var name, var role]:
                    await MeshAccess.SetRoleAsync(client, name, MeshAccess.ParseRole(role), cancellationToken);
                    await output.WriteLineAsync($"'{name}' is now {MeshAccess.ParseRole(role).ToString().ToLowerInvariant()}.");
                    break;

                case ["renew", var name]:
                    await WriteTokenAsync(name, await MeshAccess.RenewAsync(client, name, cancellationToken));
                    await output.WriteLineAsync("Its previous token no longer works.");
                    break;

                case ["remove", var name]:
                    await MeshAccess.RemoveAsync(client, name, cancellationToken);
                    await output.WriteLineAsync($"Removed '{name}'.");
                    break;

                default:
                    await output.WriteLineAsync(usage);
                    break;
            }
        }
        catch (InvalidOperationException ex)
        {
            await output.WriteLineAsync($"refused: {ex.Message}");
        }

        return true;
    }

    private async Task<bool> SecretsAsync(string[] arguments, CancellationToken cancellationToken)
    {
        try
        {
            switch (arguments)
            {
                case [] or ["list"]:
                    var keys = await MeshSecrets.ListAsync(client, cancellationToken);
                    if (keys.Count == 0)
                    {
                        await output.WriteLineAsync("No key for secret collections yet: the first # collection makes it.");
                        break;
                    }

                    await output.WriteLineAsync("The key of secret collections is wrapped for (certificate SHA-256, as each node logs its own at start):");
                    foreach (var key in keys)
                    {
                        await output.WriteLineAsync($"  {key.Certificate}  key {key.KeyId}");
                    }

                    break;

                case ["add-certificate", var file]:
                    using (var certificate = MeshSecrets.ReadCertificate(file, Environment.GetEnvironmentVariable("MYCELIS_CERTIFICATE_PASSWORD")))
                    {
                        var hash = Convert.ToHexString(certificate.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256));
                        var added = await MeshSecrets.AddCertificateAsync(client, certificate, cancellationToken);
                        await output.WriteLineAsync(added
                            ? $"The key of secret collections is now wrapped for {hash} ({certificate.Subject}, valid until {certificate.NotAfter:yyyy-MM-dd}) too. Switch every node to it, then remove the old certificate."
                            : $"The key of secret collections was already wrapped for {hash}.");
                    }

                    break;

                case ["remove-certificate", var hash]:
                    await MeshSecrets.RemoveCertificateAsync(client, hash, cancellationToken);
                    await output.WriteLineAsync($"The key of secret collections is no longer wrapped for {hash.ToUpperInvariant()}.");
                    break;

                default:
                    await output.WriteLineAsync("Usage: secrets [list | add-certificate <file> | remove-certificate <sha256>]");
                    break;
            }
        }
        catch (InvalidOperationException ex)
        {
            await output.WriteLineAsync($"refused: {ex.Message}");
        }

        return true;
    }

    private async Task WriteTokenAsync(string name, string token)
    {
        await output.WriteLineAsync($"Token of '{name}' (shown once, keep it secret; give it with --token or MYCELIS_TOKEN):");
        await output.WriteLineAsync($"  {token}");
    }

    private async Task<bool> ChangeAsync(CollectionOperation operation, string[] arguments, CancellationToken cancellationToken)
    {
        var verb = operation.ToString().ToLowerInvariant();
        var expected = operation == CollectionOperation.Rename ? 2 : 1;
        var settings = operation == CollectionOperation.Add && arguments.Length == 2 ? arguments[1] : null;
        if (arguments.Length != expected && settings is null)
        {
            await output.WriteLineAsync(operation switch
            {
                CollectionOperation.Rename => "Usage: rename <name> <new-name>",
                CollectionOperation.Add => "Usage: add <name> [<settings>]",
                _ => $"Usage: {verb} <name>",
            });
            return true;
        }

        var invalid = arguments.Take(expected).FirstOrDefault(a => MeshMetadata.NormalizeName(a) is null);
        if (invalid is not null)
        {
            await output.WriteLineAsync($"'{invalid}' is not a valid collection name.");
            return true;
        }

        var name = MeshMetadata.NormalizeName(arguments[0])!;
        var newName = expected == 2 ? MeshMetadata.NormalizeName(arguments[1]) : null;
        var before = client.ConnectedNode;
        var result = await client.ChangeCollectionAsync(new CollectionChange(operation, name, newName, settings), cancellationToken);
        if (before is not null && client.ConnectedNode is { } now && now != before)
        {
            await output.WriteLineAsync(SwitchNote(before, now));
        }

        var where = $"metadata v{result.MetadataVersion}, controller {result.Controller}";
        var master = "";
        if (result.Status == CollectionChangeStatus.Done && operation == CollectionOperation.Add)
        {
            // The controller pushed the new metadata before answering, so the connected node has it.
            var metadata = await client.GetMetadataAsync(cancellationToken);
            var assigned = metadata.MasterOf(name);
            master = (assigned is null ? "" : $", master {assigned}") + (metadata.SettingsOf(name) is { } kept ? $", settings {kept}" : "");
        }

        await output.WriteLineAsync(result.Status switch
        {
            CollectionChangeStatus.Done => operation switch
            {
                CollectionOperation.Add => $"Collection '{name}' added{master} ({where}).",
                CollectionOperation.Remove => $"Collection '{name}' removed ({where}).",
                _ => $"Collection '{name}' renamed to '{newName}' ({where}).",
            },
            CollectionChangeStatus.AlreadyExists => $"A collection named '{newName ?? name}' already exists.",
            CollectionChangeStatus.NotFound => $"No collection named '{name}'.",
            CollectionChangeStatus.InvalidName => "The controller rejected the name as invalid.",
            CollectionChangeStatus.NoController => $"{client.ConnectedNode} sees no controller (election under way, or no active peer).",
            CollectionChangeStatus.Unreachable => $"The controller {result.Controller} did not answer.",
            CollectionChangeStatus.NotController => $"{result.Controller?.ToString() ?? "That node"} is no longer the controller; try again.",
            CollectionChangeStatus.NoQuorum => $"The controller {result.Controller} could not reach a majority of the nodes; nothing was changed.",
            CollectionChangeStatus.StorageFailed => "The controller could not save the metadata to disk; nothing was changed.",
            CollectionChangeStatus.InvalidSettings => $"The controller refused the settings: {result.Message ?? "too long"}",
            _ => $"Unexpected status {result.Status}.",
        });
        return true;
    }

    private async Task<bool> ChangeDataAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments.Length != 3)
        {
            await output.WriteLineAsync("Usage: change <collection> <key> <value>");
            return true;
        }

        var collection = MeshMetadata.NormalizeName(arguments[0]);
        if (collection is null)
        {
            await output.WriteLineAsync($"'{arguments[0]}' is not a valid collection name.");
            return true;
        }

        var key = arguments[1];
        var result = await client.PutAsync(collection, new DataItem(key, [], Encoding.UTF8.GetBytes(arguments[2])), cancellationToken);
        await output.WriteLineAsync(result.Status == DataChangeStatus.Done
            ? $"'{collection}': '{key}' set (version {result.Version}, master {result.Master})."
            : Refused(result.Status, collection, result.Master, result.Message));
        return true;
    }

    private async Task<bool> ChangeManyAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var pairs = arguments.Skip(1).Select(a => a.Split('=', 2)).ToList();
        if (arguments.Length < 2 || pairs.Any(p => p.Length != 2))
        {
            await output.WriteLineAsync("Usage: changemany <collection> <key>=<value>...");
            return true;
        }

        if (MeshMetadata.NormalizeName(arguments[0]) is not { } collection)
        {
            await output.WriteLineAsync($"'{arguments[0]}' is not a valid collection name.");
            return true;
        }

        DataItem[] items = [.. pairs.Select(p => new DataItem(p[0], [], Encoding.UTF8.GetBytes(p[1])))];
        var result = await client.PutManyAsync(collection, items, cancellationToken);
        await output.WriteLineAsync(result.Status == DataChangeStatus.Done
            ? $"'{collection}': {items.Length} key{(items.Length == 1 ? "" : "s")} set in one change (version {result.Version}, master {result.Master})."
            : Refused(result.Status, collection, result.Master, result.Message));
        return true;
    }

    private async Task<bool> FeedAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var pairs = arguments.Skip(1).Select(a => a.Split('=', 2)).ToList();
        if (arguments.Length < 1 || pairs.Any(p => p.Length != 2))
        {
            await output.WriteLineAsync("Usage: feed <collection> [<key>=<value>...]");
            return true;
        }

        if (MeshMetadata.NormalizeName(arguments[0]) is not { } collection)
        {
            await output.WriteLineAsync($"'{arguments[0]}' is not a valid collection name.");
            return true;
        }

        DataItem[] items = [.. pairs.Select(p => new DataItem(p[0], [], Encoding.UTF8.GetBytes(p[1])))];
        var result = await client.FeedAsync(collection, items, cancellationToken);
        await output.WriteLineAsync(result.Status switch
        {
            DataChangeStatus.Done => $"'{collection}' replaced by {items.Length} key{(items.Length == 1 ? "" : "s")} (version {result.Version}, master {result.Master}).",
            DataChangeStatus.Unchanged => $"'{collection}' already holds exactly these keys: no new version (version {result.Version}).",
            DataChangeStatus.InvalidItem => $"The store of '{collection}' refused the content (a key given twice?).",
            _ => Refused(result.Status, collection, result.Master, result.Message),
        });
        return true;
    }

    private async Task<bool> DeleteAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments.Length != 2)
        {
            await output.WriteLineAsync("Usage: delete <collection> <key>");
            return true;
        }

        if (MeshMetadata.NormalizeName(arguments[0]) is not { } collection)
        {
            await output.WriteLineAsync($"'{arguments[0]}' is not a valid collection name.");
            return true;
        }

        var key = arguments[1];
        var result = await client.DeleteAsync(collection, key, cancellationToken);
        await output.WriteLineAsync(result.Status == DataChangeStatus.Done
            ? $"'{collection}': '{key}' deleted (version {result.Version}, master {result.Master})."
            : Refused(result.Status, collection, result.Master, result.Message));
        return true;
    }

    private async Task<bool> GetAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments.Length != 2)
        {
            await output.WriteLineAsync("Usage: get <collection> <key>");
            return true;
        }

        if (MeshMetadata.NormalizeName(arguments[0]) is not { } collection)
        {
            await output.WriteLineAsync($"'{arguments[0]}' is not a valid collection name.");
            return true;
        }

        var result = await client.GetOneAsync(collection, arguments[1], cancellationToken);
        await output.WriteLineAsync(result.Status != DataChangeStatus.Done
            ? Refused(result.Status, collection, result.Master)
            : result.Entries is [{ Item: { } item } entry]
                ? $"{item.Key} = {Encoding.UTF8.GetString(item.Value)}  (set at version {entry.Version}; collection version {result.Version}, master {result.Master})"
                : $"No key '{arguments[1]}' in '{collection}' (version {result.Version}, master {result.Master}).");
        return true;
    }

    private async Task<bool> GetAllAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments.Length != 1)
        {
            await output.WriteLineAsync("Usage: getall <collection>");
            return true;
        }

        if (MeshMetadata.NormalizeName(arguments[0]) is not { } collection)
        {
            await output.WriteLineAsync($"'{arguments[0]}' is not a valid collection name.");
            return true;
        }

        var result = await client.GetAllAsync(collection, cancellationToken);
        if (result.Status != DataChangeStatus.Done)
        {
            await output.WriteLineAsync(Refused(result.Status, collection, result.Master));
            return true;
        }

        var count = result.Entries.Count;
        await output.WriteLineAsync($"'{collection}' version {result.Version} on master {result.Master}: {count} item{(count == 1 ? "" : "s")}");
        var width = result.Entries.Select(e => e.Key.Length).DefaultIfEmpty(0).Max();
        foreach (var entry in result.Entries.Where(e => e.Item is not null).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            await output.WriteLineAsync($"  {entry.Key.PadRight(width)} = {Encoding.UTF8.GetString(entry.Item!.Value)}  (v{entry.Version})");
        }

        return true;
    }

    /// <summary>The message for a data operation the mesh did not carry out.</summary>
    private static string Refused(DataChangeStatus status, string collection, NodeAddress? master, string? message = null) => status switch
    {
        DataChangeStatus.Rejected => $"Rejected: {message}",
        DataChangeStatus.StorageFailed => $"The master {master} could not save the change to '{collection}' to disk; nothing was changed.",
        DataChangeStatus.UnknownCollection => $"No collection named '{collection}'.",
        DataChangeStatus.InvalidItem => $"The store of '{collection}' refused the item.",
        DataChangeStatus.NotMaster => $"{master?.ToString() ?? "That node"} is not the master of '{collection}' (any more); try again.",
        DataChangeStatus.Unreachable => $"The master {master} of '{collection}' did not answer.",
        DataChangeStatus.TooLarge => $"Too large for one message (MaxMessageSize).",
        DataChangeStatus.Interrupted => $"The master {master} dropped the streamed feed of '{collection}'; nothing was changed: feed again.",
        DataChangeStatus.NotReplicated => $"The master {master} applied the change to '{collection}', but no other node confirmed it: it is lost if the master fails now.",
        _ => $"Unexpected status {status}.",
    };

    /// <summary>
    /// Splits a command line on spaces. Double or single quotes group words; the other kind of quote is kept inside
    /// (JSON: <c>'{"a": 1}'</c>). Returns null on an unbalanced quote.
    /// </summary>
    internal static string[]? Tokenize(string line)
    {
        List<string> words = [];
        var current = new System.Text.StringBuilder();
        char? quote = null;
        var inWord = false;
        foreach (var c in line)
        {
            if (quote is null && c is '"' or '\'')
            {
                quote = c;
                inWord = true;
            }
            else if (c == quote)
            {
                quote = null;
            }
            else if (char.IsWhiteSpace(c) && quote is null)
            {
                if (inWord)
                {
                    words.Add(current.ToString());
                    current.Clear();
                    inWord = false;
                }
            }
            else
            {
                current.Append(c);
                inWord = true;
            }
        }

        if (quote is not null)
        {
            return null;
        }

        if (inWord)
        {
            words.Add(current.ToString());
        }

        return [.. words];
    }
}
