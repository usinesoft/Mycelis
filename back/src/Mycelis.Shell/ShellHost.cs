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

                Usage: {programName} [--tls] [--token=<token>] [--datacenter=<name>] [--rack=<name>] <host:port> [<host:port>...]

                Connects to the first available node (mesh TCP port, e.g. localhost:6100) and reads commands
                from the console, or from standard input when it is redirected. Type 'help' for the commands.
                With --datacenter (and --rack) it moves to an active node in the same datacenter (and rack).
                --tls connects with TLS, required by a mesh that uses it (the nodes' certificate is not checked).
                --token gives the client's token in a mesh with an access list ('access' command), else the
                environment variable MYCELIS_TOKEN does. Prefer the variable: a command line can be seen by others.
                """);
            return args.Length == 0 ? 1 : 0;
        }

        var clientOptions = new MeshClientOptions { Token = NullIfEmpty(Environment.GetEnvironmentVariable("MYCELIS_TOKEN")) };
        List<NodeAddress> nodes = [];
        foreach (var endpoint in args)
        {
            if (endpoint.StartsWith("--datacenter=", StringComparison.OrdinalIgnoreCase))
            {
                clientOptions.Datacenter = endpoint["--datacenter=".Length..];
                continue;
            }

            if (endpoint.StartsWith("--token=", StringComparison.OrdinalIgnoreCase))
            {
                clientOptions.Token = NullIfEmpty(endpoint["--token=".Length..]);
                continue;
            }

            if (endpoint.Equals("--tls", StringComparison.OrdinalIgnoreCase))
            {
                clientOptions.UseTls = true;
                continue;
            }

            if (endpoint.StartsWith("--rack=", StringComparison.OrdinalIgnoreCase))
            {
                clientOptions.Rack = endpoint["--rack=".Length..];
                continue;
            }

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

        if (nodes.Count == 0)
        {
            await Console.Error.WriteLineAsync("At least one node (host:port) is required.").ConfigureAwait(false);
            return 1;
        }

        MeshClient client;
        try
        {
            client = new MeshClient(nodes, clientOptions);
        }
        catch (ArgumentException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return 1;
        }

        await using var _ = client;
        var interactive = !Console.IsInputRedirected;

        try
        {
            var connected = await client.ConnectAsync().ConfigureAwait(false);
            Console.WriteLine(client.Location.IsNone ? $"Connected to {connected}." : $"Connected to {connected} (client location {client.Location}).");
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

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
