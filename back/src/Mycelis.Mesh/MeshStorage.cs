using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mycelis.Mesh;

/// <summary>
/// The durable copy of what a node holds: its metadata, and per collection its data (entries with their versions,
/// delete markers included), version, base version and lineage. <see cref="MeshNode"/> writes it before it changes its
/// memory (a master before it replicates, a replica before it confirms) and reloads it when it starts. Without a
/// storage a node keeps everything in memory only. The node disposes its storage when it stops.
/// </summary>
public abstract class MeshStorage : IDisposable
{
    /// <summary>The saved metadata, or null if none was saved.</summary>
    /// <exception cref="InvalidDataException">The saved metadata is unreadable.</exception>
    public abstract MeshMetadata? LoadMetadata();

    /// <summary>Replaces the saved metadata, atomically.</summary>
    public abstract void SaveMetadata(MeshMetadata metadata);

    /// <summary>Every saved collection.</summary>
    /// <exception cref="InvalidDataException">A saved collection is unreadable.</exception>
    public abstract IReadOnlyList<StoredCollection> LoadCollections();

    /// <summary>Replaces the saved copy of <see cref="StoredCollection.Name"/>, atomically.</summary>
    public abstract void SaveCollection(StoredCollection collection);

    /// <summary>
    /// Saves a change to a collection already saved, atomically: <paramref name="changes"/> holds the collection's
    /// version, base version and lineage after the change, and only the entries it changed (none for a change of
    /// lineage only); an entry replaces the saved one of its key unless that one has a higher version. A storage that
    /// keeps whole copies calls <paramref name="entries"/> for every entry after the change (the default:
    /// <see cref="SaveCollection"/>); one that appends saves only the changes.
    /// </summary>
    public virtual void SaveChanges(StoredCollection changes, Func<IReadOnlyList<DataEntry>> entries)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(entries);
        SaveCollection(changes with { Entries = entries() });
    }

    /// <summary>Deletes the saved copy of collection <paramref name="name"/>, if any.</summary>
    public abstract void DeleteCollection(string name);

    /// <summary>
    /// The saved state of this node in the metadata agreement (<see cref="MetadataConsensus"/>), or null if none was
    /// saved. The default keeps none: a storage that does not override both methods forgets the node's promises at a
    /// restart, which a crash between a commit and its push can then turn into lost or diverging metadata.
    /// </summary>
    /// <exception cref="InvalidDataException">The saved state is unreadable.</exception>
    public virtual MetadataConsensus? LoadConsensus() => null;

    /// <summary>Replaces the saved state of this node in the metadata agreement, atomically and durably.</summary>
    public virtual void SaveConsensus(MetadataConsensus consensus)
    {
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases what the storage keeps open (files).</summary>
    protected virtual void Dispose(bool disposing)
    {
    }
}

/// <summary>The saved state of one collection on one node.</summary>
public sealed record StoredCollection(
    string Name, long Version, long BaseVersion, IReadOnlyList<LineageSegment> Lineage, IReadOnlyList<DataEntry> Entries);

/// <summary>
/// <see cref="MeshStorage"/> as JSON files in one directory: <c>metadata.json</c>, and one file per collection in
/// <c>collections/</c>. Each file is replaced whole by <see cref="TransactionalFile"/>, so a crash leaves either the old
/// or the new copy. A collection file is named after the collection (lower-case letters, digits, '-' and '_' kept,
/// every other UTF-8 byte as %XX, cut to 40 characters) plus a hash of the exact name, since names are case-sensitive
/// and file systems may not be; the name itself is inside the file. Every change rewrites the whole collection file:
/// fine for collections of moderate size.
/// </summary>
public sealed class JsonFileMeshStorage : MeshStorage
{
    private const int Format = 1;
    private const string Extension = ".json";
    private static readonly StorageJsonContext Json = StorageJsonContext.Default;

    private readonly string metadataPath;
    private readonly string consensusPath;
    private readonly string collectionsDirectory;

    public JsonFileMeshStorage(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        Directory = Path.GetFullPath(directory);
        metadataPath = Path.Combine(Directory, "metadata" + Extension);
        consensusPath = Path.Combine(Directory, "consensus" + Extension);
        collectionsDirectory = Path.Combine(Directory, "collections");
        System.IO.Directory.CreateDirectory(collectionsDirectory);
    }

    /// <summary>The directory holding the files.</summary>
    public string Directory { get; }

    public override MeshMetadata? LoadMetadata()
    {
        if (TransactionalFile.Read(metadataPath) is not { } content)
        {
            return null;
        }

        var file = Deserialize(content, Json.MetadataFile, metadataPath);
        List<(string, NodeAddress, string?)> collections = [];
        foreach (var collection in file.Collections ?? [])
        {
            if (collection?.Name is null || !NodeAddress.TryParse(collection.Master, out var master))
            {
                throw Invalid(metadataPath);
            }

            collections.Add((collection.Name, master, collection.Settings));
        }

        var keys = (file.SecretKeys ?? []).Select(k => k is { KeyId: { } id, Certificate: { } certificate, Wrapped: { } wrapped }
            ? new SecretKeyWrap(id, certificate, wrapped)
            : throw Invalid(metadataPath)).ToList();
        return file.Format == Format && MeshMetadata.TryCreate(file.Version, collections, keys) is { } metadata
            ? metadata
            : throw Invalid(metadataPath);
    }

    public override void SaveMetadata(MeshMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var file = new MetadataFile(
            Format, metadata.Version, [.. metadata.Collections.Select(name => new MetadataCollection(name, metadata.MasterOf(name)!.ToString(), metadata.SettingsOf(name)))],
            metadata.SecretKeys.Count == 0 ? null : [.. metadata.SecretKeys.Select(k => new SecretKeyRecord(k.KeyId, k.Certificate, k.Wrapped))]);
        TransactionalFile.Write(metadataPath, JsonSerializer.SerializeToUtf8Bytes(file, Json.MetadataFile));
    }

    public override IReadOnlyList<StoredCollection> LoadCollections()
    {
        // A collection may survive only as file.json.bak after an interrupted write: list every name a write leaves.
        var paths = System.IO.Directory.EnumerateFiles(collectionsDirectory)
            .Select(TransactionalFile.TargetOf)
            .Where(path => path.EndsWith(Extension, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        List<StoredCollection> collections = [];
        foreach (var path in paths)
        {
            if (TransactionalFile.Read(path) is { } content)
            {
                collections.Add(Parse(Deserialize(content, Json.CollectionFile, path), path));
            }
        }

        return collections;
    }

    public override void SaveCollection(StoredCollection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var file = new CollectionFile(
            Format,
            collection.Name,
            collection.Version,
            collection.BaseVersion,
            [.. collection.Lineage.Select(s => new LineageEntry(s.Master.ToString(), s.Start))],
            [.. collection.Entries.Select(e => new EntryRecord(e.Key, e.Version, e.Item?.Indexes, e.Item?.Value))]);
        TransactionalFile.Write(PathOf(collection.Name), JsonSerializer.SerializeToUtf8Bytes(file, Json.CollectionFile));
    }

    public override void DeleteCollection(string name) => TransactionalFile.Delete(PathOf(name));

    public override MetadataConsensus? LoadConsensus()
    {
        if (TransactionalFile.Read(consensusPath) is not { } content)
        {
            return null;
        }

        var file = Deserialize(content, Json.ConsensusFile, consensusPath);
        MetadataBallot? Ballot(long term, string? node) =>
            node is null ? null : NodeAddress.TryParse(node, out var address) ? new MetadataBallot(term, address) : throw Invalid(consensusPath);

        MeshMetadata? accepted = null;
        if (file.Format != Format || (file.Accepted is { } bytes && !MeshMetadata.TryParse(bytes, out accepted)))
        {
            throw Invalid(consensusPath);
        }

        var acceptedBallot = Ballot(file.AcceptedTerm, file.AcceptedBy);
        return (acceptedBallot is null) == (accepted is null)
            ? new MetadataConsensus(Ballot(file.PromisedTerm, file.PromisedBy), acceptedBallot, accepted)
            : throw Invalid(consensusPath);
    }

    public override void SaveConsensus(MetadataConsensus consensus)
    {
        ArgumentNullException.ThrowIfNull(consensus);
        var file = new ConsensusFile(
            Format, consensus.Promised?.Term ?? 0, consensus.Promised?.Node.ToString(),
            consensus.AcceptedBallot?.Term ?? 0, consensus.AcceptedBallot?.Node.ToString(), consensus.Accepted?.Serialize());
        TransactionalFile.Write(consensusPath, JsonSerializer.SerializeToUtf8Bytes(file, Json.ConsensusFile));
    }

    /// <summary>The file of collection <paramref name="name"/>.</summary>
    internal string PathOf(string name) => Path.Combine(collectionsDirectory, FileNameOf(name) + Extension);

    internal static string FileNameOf(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var bytes = Encoding.UTF8.GetBytes(name);
        var readable = new StringBuilder();
        foreach (var b in bytes)
        {
            if (readable.Length >= 40)
            {
                break;
            }

            if (b is >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'_')
            {
                readable.Append((char)b);
            }
            else
            {
                readable.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 8));
        return $"{readable}.{hash}";
    }

    private static StoredCollection Parse(CollectionFile file, string path)
    {
        if (file.Format != Format || MeshMetadata.NormalizeName(file.Name) != file.Name || file.Name is null
            || file.Version < 0 || file.BaseVersion < 0 || file.BaseVersion > file.Version)
        {
            throw Invalid(path);
        }

        List<LineageSegment> lineage = [];
        foreach (var segment in file.Lineage ?? [])
        {
            if (segment is null || !NodeAddress.TryParse(segment.Master, out var master) || segment.Start < 1)
            {
                throw Invalid(path);
            }

            lineage.Add(new LineageSegment(master, segment.Start));
        }

        List<DataEntry> entries = [];
        HashSet<string> keys = new(StringComparer.Ordinal);
        foreach (var entry in file.Entries ?? [])
        {
            if (entry?.Key is null || entry.Version < 0 || entry.Version > file.Version || !keys.Add(entry.Key)
                || (entry.Value is null) != (entry.Indexes is null))
            {
                throw Invalid(path);
            }

            entries.Add(new DataEntry(entry.Key, entry.Version, entry.Value is null ? null : new DataItem(entry.Key, entry.Indexes!, entry.Value)));
        }

        return new StoredCollection(file.Name, file.Version, file.BaseVersion, lineage, entries);
    }

    private static T Deserialize<T>(byte[] content, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, string path)
    {
        try
        {
            return JsonSerializer.Deserialize(content, type) ?? throw Invalid(path);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"'{path}' is not a valid Mycelis file: {e.Message}", e);
        }
    }

    private static InvalidDataException Invalid(string path) => new($"'{path}' is not a valid Mycelis file.");
}

internal sealed record MetadataFile(int Format, long Version, List<MetadataCollection>? Collections, List<SecretKeyRecord>? SecretKeys = null);

/// <summary>A wrapped key of secret collections (<see cref="SecretKeyWrap"/>), each part in base64.</summary>
internal sealed record SecretKeyRecord(byte[]? KeyId, byte[]? Certificate, byte[]? Wrapped);

internal sealed record MetadataCollection(string? Name, string? Master, string? Settings = null);

/// <summary>A node's <see cref="MetadataConsensus"/>; the accepted metadata in its wire encoding, base64.</summary>
internal sealed record ConsensusFile(int Format, long PromisedTerm, string? PromisedBy, long AcceptedTerm, string? AcceptedBy, byte[]? Accepted);

internal sealed record CollectionFile(
    int Format, string? Name, long Version, long BaseVersion, List<LineageEntry>? Lineage, List<EntryRecord>? Entries);

internal sealed record LineageEntry(string? Master, long Start);

/// <summary>An item (<see cref="Indexes"/> and <see cref="Value"/>, base64) or a delete marker (both null).</summary>
internal sealed record EntryRecord(string? Key, long Version, long[]? Indexes, byte[]? Value);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MetadataFile))]
[JsonSerializable(typeof(CollectionFile))]
[JsonSerializable(typeof(ConsensusFile))]
internal sealed partial class StorageJsonContext : JsonSerializerContext;
