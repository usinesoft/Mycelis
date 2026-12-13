using System.Net.Sockets;
using Mycelis.Mesh;

namespace Mycelis.Shell;

/// <summary>The whole console client: parses the node list, connects, and runs a <see cref="CommandShell"/>.</summary>
public static class ShellHost
{
    /// <summary>
    /// Runs the client on the console. <paramref name="configure"/> adds a product's commands. Returns the exit code.
    /// </summary>
    /// <param name="programName">The executable's name, for the usage text.</param>
    public static async Task<int> RunAsync(string[] args, string programName, Action<CommandShell>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0 || args.Any(a => a is "-h" or "--help" or "/?"))
        {
            Console.WriteLine($"""
                Interactive client for a Mycelis mesh.

                Usage: {programName} <host:port> [<host:port>...]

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
                nodes.Add(await NodeAddressResolver.ResolveAsync(endpoint).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is FormatException or SocketException or InvalidOperationException)
            {
                await Console.Error.WriteLineAsync($"Invalid node '{endpoint}': {ex.Message}").ConfigureAwait(false);
                return 1;
            }
        }

        await using var client = new MeshClient(nodes);
        var interactive = !Console.IsInputRedirected;

        try
        {
            var connected = await client.ConnectAsync().ConfigureAwait(false);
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

        var shell = new CommandShell(client, Console.In, Console.Out, interactive);
        configure?.Invoke(shell);
        await shell.RunAsync(CancellationToken.None).ConfigureAwait(false);
        return 0;
    }
}
