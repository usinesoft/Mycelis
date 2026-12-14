using Mycelis.Mesh;
using Mycelis.Shell;

namespace Mycelis.Config.Cli;

/// <summary>The configuration store's commands, added to the console client's shell.</summary>
public static class ConfigCommands
{
    public static void Register(CommandShell shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        var config = new ConfigClient(shell.Client);
        var output = shell.Output;

        shell.Add(new Command("import", "Replace a collection with a JSON document file, as one new version (creates the collection).", async (a, ct) =>
        {
            if (a.Length != 2)
            {
                return await Usage(output, "import <collection> <file>");
            }

            var result = await config.ImportAsync(a[0], await File.ReadAllTextAsync(a[1], ct), cancellationToken: ct);
            await output.WriteLineAsync(result.Status switch
            {
                DataChangeStatus.Done => $"'{a[0]}' imported from {a[1]} (version {result.Version}, master {result.Master}).",
                DataChangeStatus.Unchanged => $"'{a[0]}' already holds exactly this document: no new version (version {result.Version}).",
                _ => Refused(result),
            });
            return true;
        })
        {
            Arguments = "<collection> <file>",
        });

        shell.Add(new Command("export", "Write a collection's document (as imported, no references resolved) to a file, or show it.", async (a, ct) =>
        {
            if (a.Length is < 1 or > 2)
            {
                return await Usage(output, "export <collection> [<file>]");
            }

            var export = await config.ExportAsync(a[0], ct);
            if (export.Json is null)
            {
                await output.WriteLineAsync($"Could not read '{a[0]}': {export.Status}.");
            }
            else if (a.Length == 2)
            {
                await File.WriteAllTextAsync(a[1], export.Json, ct);
                await output.WriteLineAsync($"'{a[0]}' version {export.Version} written to {a[1]}.");
            }
            else
            {
                await output.WriteAsync(export.Json);
            }

            return true;
        })
        {
            Arguments = "<collection> [<file>]",
        });

        shell.Add(new Command("set", "Set one key to a JSON value (text that is not JSON is stored as a string). Quote JSON with ': '{\"a\": 1}'.", async (a, ct) =>
        {
            if (a.Length < 3)
            {
                return await Usage(output, "set <collection> <key> <value>");
            }

            var result = await config.SetAsync(a[0], a[1], string.Join(' ', a[2..]), ct);
            await output.WriteLineAsync(result.Status == DataChangeStatus.Done
                ? $"'{a[0]}': '{a[1]}' set (version {result.Version})."
                : Refused(result));
            return true;
        })
        {
            Arguments = "<collection> <key> <value>",
        });

        shell.Add(new Command("resolve", "Show a collection's document, or one key, with every {{ reference }} resolved.", async (a, ct) =>
        {
            if (a.Length is < 1 or > 2)
            {
                return await Usage(output, "resolve <collection> [<key>]");
            }

            var resolution = await config.ResolveAsync(a[0], a.Length == 2 ? a[1] : null, ct);
            if (resolution.Json is null)
            {
                await output.WriteLineAsync(resolution.Status == ProductStatus.Failed
                    ? $"Could not resolve '{a[0]}':{Environment.NewLine}  {resolution.Error?.Replace(Environment.NewLine, Environment.NewLine + "  ", StringComparison.Ordinal)}"
                    : $"Could not resolve '{a[0]}': {resolution.Status}.");
            }
            else
            {
                await output.WriteAsync(resolution.Json);
                await output.WriteLineAsync("versions: " + string.Join(", ", resolution.Versions.Select(v => $"{v.Key} v{v.Value}")));
            }

            return true;
        })
        {
            Arguments = "<collection> [<key>]",
        });
    }

    private static async Task<bool> Usage(TextWriter output, string usage)
    {
        await output.WriteLineAsync($"Usage: {usage}");
        return true;
    }

    private static string Refused(DataChangeResult result) => result.Status switch
    {
        DataChangeStatus.Rejected => $"Rejected: {result.Message}",
        DataChangeStatus.UnknownCollection => "No such collection.",
        DataChangeStatus.NotReplicated => $"Applied by the master {result.Master} (version {result.Version}), but no other node confirmed it: it is lost if the master fails now.",
        _ => $"Not done: {result.Status} (master {result.Master?.ToString() ?? "unknown"}).",
    };
}
