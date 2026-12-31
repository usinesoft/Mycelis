using System.Globalization;
using System.Text;
using Mycelis.Mesh;

namespace Mycelis.Config;

/// <summary>What <see cref="ConfigFiles"/> did, or would do (dry run), with one collection or file.</summary>
public enum ConfigFileAction
{
    /// <summary>Export: the file was written (new or changed). Import: the collection got a new version (or was created).</summary>
    Written,

    /// <summary>The file, or the collection, already held exactly this document: nothing written.</summary>
    Unchanged,

    /// <summary>Export: a <c>.json</c> file of no collection, kept. Import: a collection with no file, kept.</summary>
    Extra,

    /// <summary>As <see cref="Extra"/>, deleted (<c>--delete</c>).</summary>
    Deleted,

    /// <summary>This one failed (<see cref="ConfigFileEntry.Error"/>); the others went on.</summary>
    Failed,
}

/// <param name="Collection">The collection's name.</param>
/// <param name="File">The file's name in the directory.</param>
/// <param name="Version">The collection's version written or read, when known.</param>
public sealed record ConfigFileEntry(string Collection, string File, ConfigFileAction Action, long? Version = null, string? Error = null);

/// <summary>A file given by its name (no folder) and its text, for an import that does not read a directory.</summary>
public sealed record ConfigFile(string Name, string Content);

/// <summary>A collection exported: its document (indented, \n line endings), or why it could not be read.</summary>
public sealed record ConfigFileDocument(string Collection, string File, long? Version, string? Json, string? Error = null);

/// <summary>
/// All the collections to and from a directory, one JSON document per collection (<see cref="FileName"/>). Nothing is
/// assumed about the directory (often a git working tree): files other than the top-level <c>*.json</c> are never read
/// nor touched, written files have \n line endings whatever the system, and a file that holds the same document, its
/// line endings aside, is not rewritten. Not a snapshot: each collection is read, or replaced, on its own.
/// </summary>
public static class ConfigFiles
{
    public const string Extension = ".json";

    /// <summary>Characters some file system refuses in a file name, escaped as %XX (with % itself).</summary>
    private const string Unsafe = "<>:\"/\\|?*%";

    private static readonly string[] DeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>
    /// The file of a collection: its name and <c>.json</c>, with the characters a file system may refuse written as
    /// %XX (UTF-8): <c>&lt; &gt; : " / \ | ? * %</c>, control characters, a leading or trailing space or dot, and the
    /// first letter of a Windows device name (CON, NUL, COM1…). Readable for usual names, and reversible
    /// (<see cref="CollectionName"/>).
    /// </summary>
    public static string FileName(string collection)
    {
        ArgumentException.ThrowIfNullOrEmpty(collection);
        var name = new StringBuilder();
        for (var i = 0; i < collection.Length; i++)
        {
            var c = collection[i];
            var edge = (i == 0 || i == collection.Length - 1) && c is ' ' or '.';
            var device = i == 0 && IsDeviceName(collection);
            if (char.IsControl(c) || Unsafe.Contains(c, StringComparison.Ordinal) || edge || device)
            {
                foreach (var b in Encoding.UTF8.GetBytes(collection.Substring(i, char.IsSurrogatePair(collection, i) ? 2 : 1)))
                {
                    name.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }

                if (char.IsSurrogatePair(collection, i))
                {
                    i++;
                }
            }
            else
            {
                name.Append(c);
            }
        }

        return name.Append(Extension).ToString();
    }

    /// <summary>The collection of a file name (<see cref="FileName"/> reversed), or null if it does not end in <c>.json</c>.</summary>
    public static string? CollectionName(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (!fileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) || fileName.Length == Extension.Length)
        {
            return null;
        }

        var escaped = fileName[..^Extension.Length];
        var bytes = new List<byte>(escaped.Length);
        for (var i = 0; i < escaped.Length; i++)
        {
            // a % not followed by two hex digits (a file named by hand) is kept as it is
            if (escaped[i] == '%' && i + 2 < escaped.Length
                && byte.TryParse(escaped.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b))
            {
                bytes.Add(b);
                i += 2;
            }
            else
            {
                var length = char.IsSurrogatePair(escaped, i) ? 2 : 1;
                bytes.AddRange(Encoding.UTF8.GetBytes(escaped.Substring(i, length)));
                i += length - 1;
            }
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }

    private static bool IsDeviceName(string collection)
    {
        var stem = collection.Split('.')[0].TrimEnd();
        return DeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a collection goes to folders: not the mesh's own collections (the access list, not configuration), nor
    /// secrets (folders, often a git working tree, would hold them in clear), nor transient collections (runtime state,
    /// lost when the mesh stops).
    /// </summary>
    private static bool InFolders(string collection) =>
        !MeshAccess.IsReserved(collection) && !MeshSecrets.IsSecret(collection) && !TransientCollections.IsTransient(collection);

    /// <summary>
    /// Every collection of the store with its file name and document (\n line endings), as an export writes them; a
    /// collection that could not be read has its error instead. Names that differ only by case would share a file on
    /// Windows and macOS: refused.
    /// </summary>
    /// <exception cref="InvalidOperationException">Two collection names differ only by case.</exception>
    public static async Task<IReadOnlyList<ConfigFileDocument>> ReadAllAsync(ConfigClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var metadata = await client.Mesh.GetMetadataAsync(cancellationToken).ConfigureAwait(false);
        var files = metadata.Collections.Where(InFolders).ToDictionary(c => c, FileName, StringComparer.Ordinal);
        var clashes = files.GroupBy(f => f.Value, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList();
        if (clashes.Count > 0)
        {
            throw new InvalidOperationException(
                "These collections would share a file on a file system that ignores case: "
                + string.Join("; ", clashes.Select(g => string.Join(", ", g.Select(f => $"'{f.Key}'")))) + ". Rename one of each.");
        }

        List<ConfigFileDocument> documents = [];
        foreach (var (collection, file) in files)
        {
            var export = await client.ExportAsync(collection, cancellationToken).ConfigureAwait(false);
            documents.Add(export.Json is null
                ? new(collection, file, null, null, $"could not read it: {export.Status}")
                : new(collection, file, export.Version, Lf(export.Json)));
        }

        return documents;
    }

    /// <summary>
    /// Writes every collection of the store to <paramref name="directory"/> (created if needed), one file each. Names
    /// that differ only by case would share a file on Windows and macOS: the export then refuses, before writing anything.
    /// <c>.json</c> files of no collection are kept and listed (<see cref="ConfigFileAction.Extra"/>), or deleted with
    /// <paramref name="delete"/>. With <paramref name="dryRun"/> nothing is written nor deleted.
    /// </summary>
    /// <exception cref="InvalidOperationException">Two collection names differ only by case.</exception>
    public static async Task<IReadOnlyList<ConfigFileEntry>> ExportAllAsync(
        ConfigClient client, string directory, bool delete = false, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var documents = await ReadAllAsync(client, cancellationToken).ConfigureAwait(false);
        if (!dryRun)
        {
            Directory.CreateDirectory(directory);
        }

        List<ConfigFileEntry> entries = [];
        foreach (var (collection, file, version, json, error) in documents)
        {
            if (json is null)
            {
                entries.Add(new(collection, file, ConfigFileAction.Failed, Error: error));
                continue;
            }

            var path = Path.Combine(directory, file);
            try
            {
                if (File.Exists(path) && Lf(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)) == json)
                {
                    entries.Add(new(collection, file, ConfigFileAction.Unchanged, version));
                    continue;
                }

                if (!dryRun)
                {
                    await WriteAsync(path, json, cancellationToken).ConfigureAwait(false);
                }

                entries.Add(new(collection, file, ConfigFileAction.Written, version));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                entries.Add(new(collection, file, ConfigFileAction.Failed, Error: e.Message));
            }
        }

        var written = new HashSet<string>(documents.Select(d => d.File), StringComparer.OrdinalIgnoreCase);
        foreach (var path in JsonFiles(directory))
        {
            var file = Path.GetFileName(path);
            if (written.Contains(file) || CollectionName(file) is not { } collection)
            {
                continue;
            }

            entries.Add(Remove(collection, file, delete, dryRun, () => File.Delete(path)));
        }

        return entries;
    }

    /// <summary>
    /// Replaces each collection with the document of its file in <paramref name="directory"/> (every top-level
    /// <c>*.json</c>, see <see cref="FileName"/>), creating the collections that do not exist: one new version each, or
    /// none if it holds that document already. Every file is read and checked first; if any is not a valid
    /// configuration document, or two files name the same collection, nothing is imported and the exception lists them.
    /// Collections with no file are kept and listed (<see cref="ConfigFileAction.Extra"/>), or removed with
    /// <paramref name="delete"/>. With <paramref name="dryRun"/> the store is not changed.
    /// </summary>
    /// <exception cref="FormatException">A file is not a valid configuration document, or two files name one collection.</exception>
    /// <exception cref="DirectoryNotFoundException">No such directory.</exception>
    public static async Task<IReadOnlyList<ConfigFileEntry>> ImportAllAsync(
        ConfigClient client, string directory, bool delete = false, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"No directory {directory}.");
        }

        List<ConfigFile> files = [];
        List<string> errors = [];
        foreach (var path in JsonFiles(directory))
        {
            var file = Path.GetFileName(path);
            try
            {
                files.Add(new(file, await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{file}: {e.Message}");
            }
        }

        return await ImportAsync(client, files, errors, delete, dryRun, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="ImportAllAsync(ConfigClient, string, bool, bool, CancellationToken)"/> from files given by name
    /// (<see cref="FileName"/>, no folder) and text, e.g. the files of a folder a browser read: the same checks first,
    /// the same answer.
    /// </summary>
    /// <exception cref="FormatException">A file is not a <c>.json</c> file name, not a valid configuration document, or two files name one collection.</exception>
    public static Task<IReadOnlyList<ConfigFileEntry>> ImportAllAsync(
        ConfigClient client, IEnumerable<ConfigFile> files, bool delete = false, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(files);
        return ImportAsync(client, files, [], delete, dryRun, cancellationToken);
    }

    private static async Task<IReadOnlyList<ConfigFileEntry>> ImportAsync(
        ConfigClient client, IEnumerable<ConfigFile> files, List<string> errors, bool delete, bool dryRun, CancellationToken cancellationToken)
    {
        List<(string Collection, string File, string Json)> documents = [];
        foreach (var (file, json) in files.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            if (file.AsSpan().IndexOfAny('/', '\\') >= 0 || CollectionName(file) is not { } collection)
            {
                errors.Add($"{file}: not the name of a .json file");
                continue;
            }

            if (MeshAccess.IsReserved(collection))
            {
                errors.Add($"{file}: '{collection}' is reserved for the mesh (names starting with $)");
                continue;
            }

            if (MeshSecrets.IsSecret(collection))
            {
                errors.Add($"{file}: '{collection}' is a secret collection (names starting with #): folders hold no secrets, import it on its own");
                continue;
            }

            if (TransientCollections.IsTransient(collection))
            {
                errors.Add($"{file}: '{collection}' is a transient collection (names starting with @): folders hold no transient state, import it on its own");
                continue;
            }

            try
            {
                ConfigDocument.Split(json ?? throw new FormatException("no content"));
                documents.Add((collection, file, json));
            }
            catch (FormatException e)
            {
                errors.Add($"{file}: {e.Message}");
            }
        }

        errors.AddRange(documents.GroupBy(d => d.Collection, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .Select(g => $"{string.Join(", ", g.Select(d => d.File))}: all name the collection '{g.Key}'"));
        if (errors.Count > 0)
        {
            throw new FormatException("Nothing imported:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
        }

        var metadata = await client.Mesh.GetMetadataAsync(cancellationToken).ConfigureAwait(false);
        List<ConfigFileEntry> entries = [];
        foreach (var (collection, file, json) in documents)
        {
            if (dryRun)
            {
                var current = metadata.Contains(collection) ? await client.ExportAsync(collection, cancellationToken).ConfigureAwait(false) : null;
                var same = current?.Json is { } existing && ConfigDocument.Split(existing).SequenceEqual(ConfigDocument.Split(json), ItemComparer.Instance);
                entries.Add(new(collection, file, same ? ConfigFileAction.Unchanged : ConfigFileAction.Written, current?.Version));
                continue;
            }

            var result = await client.ImportAsync(collection, json, cancellationToken: cancellationToken).ConfigureAwait(false);
            entries.Add(result.Status switch
            {
                DataChangeStatus.Done or DataChangeStatus.NotReplicated => new(collection, file, ConfigFileAction.Written, result.Version,
                    result.Status == DataChangeStatus.NotReplicated ? "no replica confirmed it yet" : null),
                DataChangeStatus.Unchanged => new(collection, file, ConfigFileAction.Unchanged, result.Version),
                _ => new(collection, file, ConfigFileAction.Failed, Error: result.Message ?? result.Status.ToString()),
            });
        }

        var imported = new HashSet<string>(documents.Select(d => d.Collection), StringComparer.Ordinal);
        foreach (var collection in metadata.Collections.Where(c => !imported.Contains(c) && InFolders(c)))
        {
            ConfigFileEntry entry;
            if (delete && !dryRun)
            {
                var removed = await client.Mesh.ChangeCollectionAsync(CollectionChange.Remove(collection), cancellationToken).ConfigureAwait(false);
                entry = removed.Status is CollectionChangeStatus.Done or CollectionChangeStatus.NotFound
                    ? new(collection, FileName(collection), ConfigFileAction.Deleted)
                    : new(collection, FileName(collection), ConfigFileAction.Failed, Error: $"not removed: {removed.Status}");
            }
            else
            {
                entry = new(collection, FileName(collection), delete ? ConfigFileAction.Deleted : ConfigFileAction.Extra);
            }

            entries.Add(entry);
        }

        return entries;
    }

    /// <summary>The top-level <c>*.json</c> files of a directory (none if it does not exist).</summary>
    private static IEnumerable<string> JsonFiles(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).Where(f => CollectionName(Path.GetFileName(f)) is not null)
            : [];

    private static ConfigFileEntry Remove(string collection, string file, bool delete, bool dryRun, Action remove)
    {
        if (!delete)
        {
            return new(collection, file, ConfigFileAction.Extra);
        }

        try
        {
            if (!dryRun)
            {
                remove();
            }

            return new(collection, file, ConfigFileAction.Deleted);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(collection, file, ConfigFileAction.Failed, Error: e.Message);
        }
    }

    /// <summary>Writes UTF-8 (no BOM) to a temporary file next to it, then moves it over: never a half-written file.</summary>
    private static async Task WriteAsync(string path, string text, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    /// <summary>Same key, position and value: the import would be Unchanged.</summary>
    private sealed class ItemComparer : IEqualityComparer<DataItem>
    {
        public static readonly ItemComparer Instance = new();

        public bool Equals(DataItem? x, DataItem? y) =>
            x is not null && y is not null && x.Key == y.Key && x.Indexes.SequenceEqual(y.Indexes) && x.Value.AsSpan().SequenceEqual(y.Value);

        public int GetHashCode(DataItem obj) => StringComparer.Ordinal.GetHashCode(obj.Key ?? "");
    }
}
