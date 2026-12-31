using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace Mycelis.Mesh;

/// <summary>
/// <see cref="MeshStorage"/> for large collections: the metadata as in <see cref="JsonFileMeshStorage"/>
/// (<c>metadata.json</c>), each collection as an append-only binary log in <c>collections/</c> (named like the JSON
/// files, extension <c>.log</c>). A change appends one record with only the entries it changed
/// (<see cref="SaveChanges"/>), so its cost does not grow with the collection; a whole copy (a feed, a full sync, a
/// rename) writes a new file and switches to it. At start every log is read back (later entries win unless older) and
/// rewritten as one copy when it holds more than that: compaction happens at restart only.
/// <para>
/// File: <c>MYLG</c>, format (int32 LE), then records: length (int32 LE) and a body (collection name, kind
/// Changes/Full, version, base version, lineage, entries, as in a sync answer). A record cut short at the end of a
/// file is a write that never completed (the change was not made): it is dropped. Any other damage throws
/// <see cref="InvalidDataException"/>.
/// </para>
/// </summary>
public sealed class LogFileMeshStorage : MeshStorage
{
    private const int Format = 1;
    private const string Extension = ".log";
    private const string TemporaryExtension = ".log.tmp";

    // A whole copy is written as a Full record then Changes records of this many entries (records stay well under 2 GiB).
    private const int EntriesPerRecord = 65_536;

    private static readonly byte[] Header = [(byte)'M', (byte)'Y', (byte)'L', (byte)'G', Format, 0, 0, 0];

    private readonly JsonFileMeshStorage metadata;
    private readonly string collectionsDirectory;
    private readonly ConcurrentDictionary<string, FileStream> logs = new(StringComparer.Ordinal);

    /// <param name="directory">Where the files go (created if needed).</param>
    /// <param name="flushToDisk">
    /// Whether every save waits until the disk has it (survives a power loss), or only the operating system (survives a
    /// crash of the process, and is much faster).
    /// </param>
    public LogFileMeshStorage(string directory, bool flushToDisk = true)
    {
        metadata = new JsonFileMeshStorage(directory);
        Directory = metadata.Directory;
        FlushToDisk = flushToDisk;
        collectionsDirectory = Path.Combine(Directory, "collections");
    }

    /// <summary>The directory holding the files.</summary>
    public string Directory { get; }

    public bool FlushToDisk { get; }

    public override MeshMetadata? LoadMetadata() => metadata.LoadMetadata();

    public override void SaveMetadata(MeshMetadata metadata) => this.metadata.SaveMetadata(metadata);

    public override MetadataConsensus? LoadConsensus() => metadata.LoadConsensus();

    public override void SaveConsensus(MetadataConsensus consensus) => metadata.SaveConsensus(consensus);

    public override IReadOnlyList<StoredCollection> LoadCollections()
    {
        // Compaction may replace any log: nothing stays open.
        foreach (var name in logs.Keys)
        {
            Close(name);
        }

        // A temporary file is a whole copy that was never switched to: its save did not complete.
        foreach (var leftover in System.IO.Directory.EnumerateFiles(collectionsDirectory, "*" + TemporaryExtension))
        {
            File.Delete(leftover);
        }

        List<StoredCollection> collections = [];
        foreach (var path in System.IO.Directory.EnumerateFiles(collectionsDirectory, "*" + Extension).Order(StringComparer.Ordinal))
        {
            var (collection, records, complete) = Read(path);
            if (collection is null)
            {
                File.Delete(path);
                continue;
            }

            if (records > 1 || !complete)
            {
                WriteWhole(collection, path);
            }

            collections.Add(collection);
        }

        return collections;
    }

    public override void SaveCollection(StoredCollection collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var path = PathOf(collection.Name);
        Close(collection.Name);
        WriteWhole(collection, path);
    }

    public override void SaveChanges(StoredCollection changes, Func<IReadOnlyList<DataEntry>> entries)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var log = logs.GetOrAdd(changes.Name, name => OpenLog(PathOf(name)));
        var end = log.Length;
        try
        {
            Append(log, changes, SnapshotKind.Changes, changes.Entries);
            log.Flush(FlushToDisk);
        }
        catch
        {
            // Leave no partial record in front of the next ones.
            Close(changes.Name);
            using (var cut = new FileStream(PathOf(changes.Name), FileMode.Open, FileAccess.Write, FileShare.None))
            {
                cut.SetLength(end);
            }

            throw;
        }
    }

    public override void DeleteCollection(string name)
    {
        Close(name);
        File.Delete(PathOf(name));
        File.Delete(PathOf(name) + ".tmp");
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var name in logs.Keys)
        {
            Close(name);
        }

        metadata.Dispose();
    }

    /// <summary>The log of collection <paramref name="name"/>.</summary>
    internal string PathOf(string name) => Path.Combine(collectionsDirectory, JsonFileMeshStorage.FileNameOf(name) + Extension);

    private static FileStream OpenLog(string path)
    {
        // Others may read it, or replace or delete it (a whole copy, a removal) once this handle is closed.
        var log = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete, 1 << 16);
        if (log.Length == 0)
        {
            log.Write(Header);
        }

        log.Seek(0, SeekOrigin.End);
        return log;
    }

    private static void Append(FileStream log, StoredCollection collection, SnapshotKind kind, IReadOnlyList<DataEntry> entries)
    {
        var body = DataMessages.SerializeSnapshotBody(collection.Name, kind, collection.Version, collection.BaseVersion, collection.Lineage, entries);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
        log.Write(length);
        log.Write(body);
    }

    /// <summary>Writes the whole collection to a new file, then switches to it.</summary>
    private void WriteWhole(StoredCollection collection, string path)
    {
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            file.Write(Header);
            var entries = collection.Entries;
            Append(file, collection, SnapshotKind.Full, [.. entries.Take(EntriesPerRecord)]);
            for (var start = EntriesPerRecord; start < entries.Count; start += EntriesPerRecord)
            {
                Append(file, collection, SnapshotKind.Changes, [.. entries.Skip(start).Take(EntriesPerRecord)]);
            }

            file.Flush(FlushToDisk);
        }

        File.Move(temporary, path, overwrite: true);
    }

    private void Close(string name)
    {
        if (logs.TryRemove(name, out var log))
        {
            log.Dispose();
        }
    }

    /// <summary>
    /// The collection a log holds (null for an empty one), how many records it has, and whether it ended cleanly (a
    /// record cut short at the end is dropped).
    /// </summary>
    private static (StoredCollection? Collection, int Records, bool Complete) Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        Span<byte> header = stackalloc byte[Header.Length];
        if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
        {
            return (null, 0, false);
        }

        if (!header.SequenceEqual(Header))
        {
            throw new InvalidDataException($"'{path}' is not a Mycelis log of format {Format}.");
        }

        Dictionary<string, DataEntry> entries = new(StringComparer.Ordinal);
        StoredCollection? last = null;
        var records = 0;
        Span<byte> prefix = stackalloc byte[sizeof(int)];
        while (true)
        {
            var read = file.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
            if (read == 0)
            {
                break;
            }

            var length = read == prefix.Length ? BinaryPrimitives.ReadInt32LittleEndian(prefix) : -1;
            if (read < prefix.Length || file.Length - file.Position < length)
            {
                return (Collection(last, entries), records, false);
            }

            if (length < 0)
            {
                throw new InvalidDataException($"'{path}' has a damaged record at {file.Position - prefix.Length}.");
            }

            var body = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                file.ReadExactly(body, 0, length);
                if (!DataMessages.TryParseSnapshotBody(body.AsSpan(0, length), out var name, out var kind, out var version, out var baseVersion, out var lineage, out var changed)
                    || kind is not (SnapshotKind.Changes or SnapshotKind.Full) || (last is not null && name != last.Name))
                {
                    throw new InvalidDataException($"'{path}' has a damaged record at {file.Position - length - prefix.Length}.");
                }

                if (kind == SnapshotKind.Full)
                {
                    entries.Clear();
                }

                foreach (var entry in changed)
                {
                    if (!entries.TryGetValue(entry.Key, out var current) || current.Version <= entry.Version)
                    {
                        entries[entry.Key] = entry;
                    }
                }

                last = new StoredCollection(name, version, baseVersion, lineage, []);
                records++;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(body);
            }
        }

        return (Collection(last, entries), records, true);
    }

    // Markers at or below the base version are no longer needed (a purge saved that base): dropped, so the copy
    // rewritten at load no longer holds them.
    private static StoredCollection? Collection(StoredCollection? last, Dictionary<string, DataEntry> entries) =>
        last is null ? null : last with { Entries = [.. entries.Values.Where(e => !e.IsDeleted || e.Version > last.BaseVersion)] };
}
