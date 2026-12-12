using System.Net.Sockets;
using Mycelis.Cli;
using Mycelis.Mesh;

if (args.Length == 0 || args.Any(a => a is "-h" or "--help" or "/?"))
{
    Console.WriteLine("""
        Interactive client for a Mycelis mesh.

        Usage: mycelis-cli <host:port> [<host:port>...]

        Connects to the first available node (mesh TCP port, e.g. localhost:6100) and reads commands
        from the console, or from standard input when it is redirected. Type 'help' for the commands.
        """);
    return args.Length == 0 ? 1 : 0;
}

List<NodeAddress> nodes = [];
foreach (var endpoint in args)
{
    try
    {
        nodes.Add(await NodeAddressResolver.ResolveAsync(endpoint));
    }
    catch (Exception ex) when (ex is FormatException or SocketException or InvalidOperationException)
    {
        Console.Error.WriteLine($"Invalid node '{endpoint}': {ex.Message}");
        return 1;
    }
}

await using var client = new MeshClient(nodes);
var interactive = !Console.IsInputRedirected;

try
{
    var connected = await client.ConnectAsync();
    Console.WriteLine($"Connected to {connected}.");
}
catch (MeshClientException ex)
{
    Console.WriteLine($"warning: {ex.Message} Commands will try again.");
}

if (interactive)
{
    Console.WriteLine("Type 'help' for the list of commands.");
}

await new CommandShell(client, Console.In, Console.Out, interactive).RunAsync(CancellationToken.None);
return 0;
