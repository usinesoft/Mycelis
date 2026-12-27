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

        shell.Add(new Command(
            "export-all",
            "Write every collection to a directory, one <name>.json each (unchanged files untouched, other files never). "
            + "--delete removes the .json files of no collection; --dry-run only says what would be done.",
            async (a, ct) =>
            {
                if (!TryOptions(a, out var directory, out var delete, out var dryRun))
                {
                    return await Usage(output, "export-all <directory> [--delete] [--dry-run]");
                }

                IReadOnlyList<ConfigFileEntry> entries;
                try
                {
                    entries = await ConfigFiles.ExportAllAsync(config, directory, delete, dryRun, ct);
                }
                catch (InvalidOperationException e)
                {
                    await output.WriteLineAsync($"Nothing exported: {e.Message}");
                    return true;
                }

                await Report(output, entries, dryRun, export: true);
                return true;
            })
        {
            Arguments = "<directory> [--delete] [--dry-run]",
        });

        shell.Add(new Command(
            "import-all",
            "Replace each collection with its <name>.json file of a directory (top level only; creates collections). Every file is "
            + "checked first: one invalid file and nothing is imported. --delete removes the collections with no file; --dry-run only says what would be done.",
            async (a, ct) =>
            {
                if (!TryOptions(a, out var directory, out var delete, out var dryRun))
                {
                    return await Usage(output, "import-all <directory> [--delete] [--dry-run]");
                }

                await Report(output, await ConfigFiles.ImportAllAsync(config, directory, delete, dryRun, ct), dryRun, export: false);
                return true;
            })
        {
            Arguments = "<directory> [--delete] [--dry-run]",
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

    /// <summary>One directory, and the options --delete and --dry-run in any place.</summary>
    private static bool TryOptions(string[] arguments, out string directory, out bool delete, out bool dryRun)
    {
        delete = arguments.Contains("--delete", StringComparer.Ordinal);
        dryRun = arguments.Contains("--dry-run", StringComparer.Ordinal);
        string[] rest = [.. arguments.Where(a => a is not ("--delete" or "--dry-run"))];
        directory = rest.Length == 1 ? rest[0] : "";
        return rest.Length == 1 && !rest[0].StartsWith("--", StringComparison.Ordinal);
    }

    private static async Task Report(TextWriter output, IReadOnlyList<ConfigFileEntry> entries, bool dryRun, bool export)
    {
        foreach (var e in entries)
        {
            var version = e.Version is { } v ? $" (version {v})" : "";
            await output.WriteLineAsync(e.Action switch
            {
                ConfigFileAction.Written when export => $"  written    {e.File}{version}",
                ConfigFileAction.Written => $"  imported   '{e.Collection}' from {e.File}{(e.Error is null ? "" : $": {e.Error}")}",
                ConfigFileAction.Unchanged => $"  unchanged  {(export ? e.File : $"'{e.Collection}'")}{version}",
                ConfigFileAction.Extra when export => $"  extra      {e.File}: no collection '{e.Collection}' (kept; --delete removes it)",
                ConfigFileAction.Extra => $"  extra      '{e.Collection}': no file {e.File} (kept; --delete removes it)",
                ConfigFileAction.Deleted when export => $"  deleted    {e.File}",
                ConfigFileAction.Deleted => $"  removed    '{e.Collection}'",
                _ => $"  FAILED     '{e.Collection}' ({e.File}): {e.Error}",
            });
        }

        var counts = entries.GroupBy(e => e.Action).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}");
        await output.WriteLineAsync((dryRun ? "Dry run, nothing changed: " : "") + (entries.Count == 0 ? "no collections, no files." : string.Join(", ", counts) + "."));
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
