using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Mycelis.Mesh;

public enum DataChangeStatus : byte
{
    /// <summary>The master applied the change and at least one replica confirmed it (for a read: done).</summary>
    Done = 0,

    /// <summary>No collection has that name.</summary>
    UnknownCollection = 1,

    /// <summary>An operation can not be applied (the test store needs a key), or there is none.</summary>
    InvalidItem = 2,

    /// <summary>The node the request was routed to is not (or no longer, or not active as) the collection's master.</summary>
    NotMaster = 3,

    /// <summary>The master is not connected to the node that received the request, or did not answer in time.</summary>
    Unreachable = 4,

    /// <summary>The frame this operation needs (the change to replicate, or the answer) would exceed <c>MaxMessageSize</c>.</summary>
    TooLarge = 5,

    /// <summary>
    /// The master applied the change, but no replica confirmed it within <c>ForwardTimeout</c> (or it has no active
    /// peer). The change stays on the master and reaches the replicas when they catch up; it is lost if the master
    /// goes down first.
    /// </summary>
    NotReplicated = 6,

    /// <summary>A feed with exactly the current content: nothing changed and no version was made.</summary>
    Unchanged = 7,

    /// <summary>The master could not save the change to its storage: nothing changed.</summary>
    StorageFailed = 8,

    /// <summary>The product refused the change (<see cref="MeshProduct.ValidateChange"/>); <see cref="DataChangeResult.Message"/> says why. Nothing changed.</summary>
    Rejected = 9,

    /// <summary>
    /// A page of a streamed feed (<see cref="DataChangeKind.FeedPage"/>) the master can not take: it holds no such feed
    /// any more (expired, master changed, or a page missing or sent twice). The feed was dropped and nothing changed:
    /// feed again from the start.
    /// </summary>
    Interrupted = 10,

    /// <summary>
    /// An operation's <see cref="DataOperation.ExpectedVersion"/> did not match (the item changed since it was read, or
    /// a request committed just before in the same group wrote it): nothing changed. <see cref="DataChangeResult.Conflict"/>
    /// names the first such key and its current version. Read again and retry.
    /// </summary>
    Conflict = 11,
}

/// <summary>The key whose expected version did not match, and its version on the master (<see cref="DataOperation.Absent"/> if none).</summary>
public sealed record DataConflict(string Key, long Version);

/// <summary>What a data change does to a collection's content.</summary>
public enum DataChangeKind : byte
{
    /// <summary>Puts and deletes, applied to the current content.</summary>
    Apply = 0,

    /// <summary>A whole new content (puts only), replacing the current one.</summary>
    Feed = 1,

    /// <summary>
    /// One page of a feed too large for one frame (puts only, <see cref="DataChange.Stream"/> says which): the master
    /// builds the new content page by page, holding the collection's changes until the last page, and switches it in then.
    /// </summary>
    FeedPage = 2,
}

/// <summary>What a page of a streamed feed asks for.</summary>
public enum FeedStep : byte
{
    /// <summary>More items; other pages follow.</summary>
    Items = 0,

    /// <summary>The last items: the content is complete (a client's last page makes the master switch it in).</summary>
    Last = 1,

    /// <summary>Master to replica, after the last page: switch the complete content in (no items).</summary>
    Commit = 2,
}

/// <summary>Which streamed feed a page belongs to (an id its sender chose), its number (from 0), and its step.</summary>
public readonly record struct FeedStream(ulong Id, int Page, FeedStep Step);

/// <summary>A data change as sent to a master and replicated: its kind and its operations.</summary>
public sealed record DataChange(DataChangeKind Kind, IReadOnlyList<DataOperation> Operations)
{
    public static DataChange Apply(IReadOnlyList<DataOperation> operations) => new(DataChangeKind.Apply, operations);

    public static DataChange Feed(IReadOnlyList<DataItem> items) => new(DataChangeKind.Feed, [.. items.Select(item => DataOperation.Put(item))]);

    /// <summary>A page of a streamed feed (<see cref="DataChangeKind.FeedPage"/>).</summary>
    public static DataChange FeedPage(FeedStream stream, IReadOnlyList<DataItem> items) =>
        new(DataChangeKind.FeedPage, [.. items.Select(item => DataOperation.Put(item))]) { Stream = stream };

    /// <summary>For a <see cref="DataChangeKind.FeedPage"/>: the feed and page.</summary>
    public FeedStream Stream { get; init; }

    /// <summary>The items of a feed.</summary>
    public IReadOnlyList<DataItem> Items => [.. Operations.Select(o => o.Item!)];
}

/// <summary>A collection's items at one version (<see cref="MeshNode.GetSnapshot"/>).</summary>
public sealed record CollectionSnapshot(long Version, IReadOnlyList<DataEntry> Items);

/// <summary>A read of a collection's data, answered by the collection's master.</summary>
public enum DataQuery : byte
{
    /// <summary>The item stored under a key.</summary>
    One = 0,

    /// <summary>Every item.</summary>
    All = 1,
}

/// <param name="Version">The collection's data version after the change, or the master's current one if not applied.</param>
/// <param name="Master">The collection's master as seen by the node that received the change, when known.</param>
/// <param name="Message">Why the product rejected the change (<see cref="DataChangeStatus.Rejected"/> only).</param>
/// <param name="Conflict">The key that did not have its expected version (<see cref="DataChangeStatus.Conflict"/> only).</param>
public sealed record DataChangeResult(DataChangeStatus Status, long Version, NodeAddress? Master, string? Message = null, DataConflict? Conflict = null);

/// <param name="Version">The master's data version the items were read at.</param>
/// <param name="Master">The collection's master as seen by the node that received the request, when known.</param>
/// <param name="Entries">The items read, each with the version that put it: for <see cref="DataQuery.One"/> none or one.</param>
public sealed record DataQueryResult(DataChangeStatus Status, long Version, NodeAddress? Master, IReadOnlyList<DataEntry> Entries)
{
    /// <summary>The items read, without their versions.</summary>
    public IReadOnlyList<DataItem> Items => [.. Entries.Select(e => e.Item!)];

    /// <summary>The item of a <see cref="DataQuery.One"/> read, or null.</summary>
    public DataItem? Item => Entries.Count > 0 ? Entries[0].Item : null;
}

/// <summary>Version and size of one collection's data on one node.</summary>
public sealed record CollectionDataStatus(string Name, long Version, int Count)
{
    /// <summary>The masters this copy's data came from (empty: a store that never took over nor synced).</summary>
    public IReadOnlyList<LineageSegment> Lineage { get; init; } = [];

    /// <summary>
    /// A transient collection (<see cref="TransientCollections"/>): the version reservation this node found at start,
    /// which its data may have reached before it stopped; 0 for none.
    /// </summary>
    public long VersionFloor { get; init; }

    public bool Equals(CollectionDataStatus? other) =>
        other is not null && Name == other.Name && Version == other.Version && Count == other.Count && Lineage.SequenceEqual(other.Lineage)
        && VersionFloor == other.VersionFloor;

    public override int GetHashCode() => HashCode.Combine(Name, Version, Count, Lineage.Count);
}

/// <summary>What one node holds: its metadata and the data status of each collection it has a store for.</summary>
public sealed record NodeContent(MeshMetadata Metadata, IReadOnlyList<CollectionDataStatus> Data);

/// <summary>
/// A run of versions of a collection written by one master: from <see cref="Start"/> up to the next segment's start
/// (or the current version for the last one). A collection's lineage is the list of its segments, oldest first.
/// </summary>
public readonly record struct LineageSegment(NodeAddress Master, long Start);

/// <summary>How a node answers a sync request.</summary>
internal enum SnapshotKind : byte
{
    /// <summary>Only the entries newer than the requester's version: its data is a prefix of the answering node's.</summary>
    Changes = 0,

    /// <summary>Every entry, delete markers included: the requester's data took another path.</summary>
    Full = 1,

    /// <summary>An entry alone would exceed <c>MaxMessageSize</c>: nothing is sent.</summary>
    TooLarge = 2,

    /// <summary>The paged answer's session is gone (expired, finished or unknown): ask again from the start.</summary>
    Expired = 3,

    /// <summary>
    /// The answering node is the collection's master but has not taken it over yet (not Ready): its copy may be empty or
    /// behind, so it sends nothing. The requester keeps its data; the master's version notice, once Ready, brings it back.
    /// </summary>
    NotReady = 4,
}

/// <summary>
/// One page of a sync answer: <see cref="Entries"/> start at the offset the requester asked for, out of
/// <see cref="Total"/>. <see cref="Session"/> names the answer kept for the next pages, 0 when this is the last.
/// </summary>
internal sealed record SnapshotPage(
    string Collection, SnapshotKind Kind, long Version, long BaseVersion, IReadOnlyList<LineageSegment> Lineage,
    IReadOnlyList<DataEntry> Entries, uint Session, int Total);

/// <summary>
/// Wire format of the data frames (little-endian). Every operation is one data frame on each hop (except paged sync answers), whatever the number
/// of items. Building blocks:
/// <list type="bullet">
/// <item>name: as in <see cref="MeshMetadata"/> (uint16 length + UTF-8); key: int32 length + UTF-8;</item>
/// <item>item: key flag (1 byte: 0 = null, 1 = key follows), [key], index count (int32) + int64 values, value length (int32) + bytes;</item>
/// <item>operation: 0 + item (put) or 1 + key (delete); entry: 0 + version (int64) + item, or 1 + version + key (delete marker);</item>
/// <item>lists: count (int32) + elements; lineage: count + (master address, start version (int64)) per segment.</item>
/// </list>
/// Frames:
/// <list type="bullet">
/// <item>change: kind (1 byte), for a feed page its stream (id (uint64), page (int32), step (1 byte)), operations;</item>
/// <item>change request, client to node: name, change; response: status (1 byte), version (int64), master (0 or address);</item>
/// <item>change forward, node to master: request id (uint32), name, operations; ack: id, status, version;</item>
/// <item>replicate, master to peers: id, name, version, operations (one change); replicate ack: id, applied (1 byte);</item>
/// <item>query request, client to node: query (1 byte), name, [key]; response: status, version, master, entries;</item>
/// <item>query forward, node to master: id, query request; ack: id, status, version, entries;</item>
/// <item>version notice, master to peer: name, version;</item>
/// <item>sync request: id, name, the requester's version and lineage, session (uint32, 0 = a new answer), offset (int32,
/// first entry wanted); snapshot page: id, session (0 = last page), total entry count (int32), name, kind (1 byte),
/// version, base version, lineage, the page's entries;</item>
/// <item>content request, peer to peer: id; content: id, metadata length (int32), metadata, count (int32), then per
/// collection its name, version (int64) and item count (int32).</item>
/// </list>
/// </summary>
internal static class DataMessages
{
    private const int MaxKeyBytes = 64 * 1024;

    // ---- Writing ----

    private sealed class Writer : IDisposable
    {
        private readonly PooledBufferStream stream = new();

        /// <summary>The stream written to, for a caller that keeps the pooled bytes (<see cref="Rent"/>).</summary>
        public PooledBufferStream Stream => stream;

        public Writer Byte(byte value)
        {
            stream.WriteByte(value);
            return this;
        }

        public Writer Int32(int value)
        {
            Span<byte> buffer = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
            stream.Write(buffer);
            return this;
        }

        public Writer Id(uint value)
        {
            Span<byte> buffer = stackalloc byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
            stream.Write(buffer);
            return this;
        }

        public Writer Int64(long value)
        {
            Span<byte> buffer = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
            stream.Write(buffer);
            return this;
        }

        public Writer Bytes(ReadOnlySpan<byte> bytes)
        {
            stream.Write(bytes);
            return this;
        }

        public Writer Name(string name)
        {
            MeshMetadata.WriteName(stream, name);
            return this;
        }

        public Writer Key(string key)
        {
            // Encoded in place: no array per key.
            var count = Encoding.UTF8.GetByteCount(key);
            if (count > MaxKeyBytes)
            {
                throw new ArgumentException($"Keys are limited to {MaxKeyBytes} UTF-8 bytes.", nameof(key));
            }

            Int32(count);
            stream.Advance(Encoding.UTF8.GetBytes(key, stream.GetSpan(count)));
            return this;
        }

        public Writer Address(NodeAddress? address)
        {
            if (address is null)
            {
                return Byte(0);
            }

            Span<byte> buffer = stackalloc byte[WireFormat.MaxAddressSize];
            return Bytes(buffer[..WireFormat.WriteAddress(buffer, address)]);
        }

        public Writer Item(DataItem item)
        {
            if (item.Key is null)
            {
                Byte(0);
            }
            else
            {
                Byte(1).Key(item.Key);
            }

            Int32(item.Indexes.Length);
            foreach (var index in item.Indexes)
            {
                Int64(index);
            }

            return Int32(item.Value.Length).Bytes(item.Value);
        }

        public Writer Operations(IReadOnlyList<DataOperation> operations)
        {
            Int32(operations.Count);
            foreach (var operation in operations)
            {
                // Kind 0 put, 1 delete; ConditionFlag set: the expected version (int64) follows.
                var kind = (byte)(operation.IsDelete ? 1 : 0);
                if (operation.ExpectedVersion is { } expected)
                {
                    Byte((byte)(kind | ConditionFlag)).Int64(expected);
                }
                else
                {
                    Byte(kind);
                }

                if (operation.IsDelete)
                {
                    Key(operation.DeletedKey!);
                }
                else
                {
                    Item(operation.Item!);
                }
            }

            return this;
        }

        public Writer Message(DataChangeStatus status, string? message, DataConflict? conflict = null) =>
            status switch
            {
                DataChangeStatus.Rejected => Key(message is { Length: > MaxMessageChars } ? message[..MaxMessageChars] : message ?? string.Empty),
                DataChangeStatus.Conflict => Key(conflict?.Key ?? string.Empty).Int64(conflict?.Version ?? 0),
                _ => this,
            };

        public Writer Change(DataChange change)
        {
            Byte((byte)change.Kind);
            if (change.Kind == DataChangeKind.FeedPage)
            {
                Int64((long)change.Stream.Id).Int32(change.Stream.Page).Byte((byte)change.Stream.Step);
            }

            return Operations(change.Operations);
        }

        public Writer Entries(IReadOnlyList<DataEntry> entries)
        {
            Int32(entries.Count);
            foreach (var entry in entries)
            {
                if (entry.Item is null)
                {
                    Byte(1).Int64(entry.Version).Key(entry.Key);
                }
                else
                {
                    Byte(0).Int64(entry.Version).Item(entry.Item);
                }
            }

            return this;
        }

        public Writer Lineage(IReadOnlyList<LineageSegment> lineage)
        {
            Int32(lineage.Count);
            foreach (var segment in lineage)
            {
                Address(segment.Master).Int64(segment.Start);
            }

            return this;
        }

        public byte[] ToArray() => stream.ToArray();

        public void Dispose() => stream.Dispose();
    }

    private static byte[] Build(Action<Writer> write)
    {
        using var writer = new Writer();
        write(writer);
        return writer.ToArray();
    }

    /// <summary>The message in a pooled buffer, sent from its <see cref="PooledBufferStream.WrittenMemory"/>; dispose it once sent.</summary>
    private static PooledBufferStream Rent(Action<Writer> write)
    {
        var writer = new Writer();
        try
        {
            write(writer);
            return writer.Stream;
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    public static byte[] SerializeChange(string collection, DataChange change) =>
        Build(w => w.Name(collection).Change(change));

    public static byte[] SerializeForward(uint id, string collection, DataChange change) =>
        Build(w => w.Id(id).Name(collection).Change(change));

    // On an operation's kind byte: an expected version (int64) follows.
    private const byte ConditionFlag = 0x80;

    // A rejection carries its reason, cut to MaxMessageChars characters.
    private const int MaxMessageChars = 4096;

    public static byte[] SerializeResult(DataChangeResult result) =>
        Build(w => w.Byte((byte)result.Status).Int64(result.Version).Address(result.Master).Message(result.Status, result.Message, result.Conflict));

    public static byte[] SerializeAck(uint id, DataChangeStatus status, long version, string? message = null, DataConflict? conflict = null) =>
        Build(w => w.Id(id).Byte((byte)status).Int64(version).Message(status, message, conflict));

    public static byte[] SerializeProductRequest(ProductRequest request) => SerializeProductRequest(request.Collection, request);

    /// <summary>The request for <paramref name="collection"/> (its normalized name), sized exactly: one per product request, the hot path of a cache get.</summary>
    public static byte[] SerializeProductRequest(string collection, ProductRequest request)
    {
        var nameLength = Encoding.UTF8.GetByteCount(collection);
        if (nameLength > MeshMetadata.MaxNameBytes)
        {
            throw new ArgumentException($"Collection names are limited to {MeshMetadata.MaxNameBytes} UTF-8 bytes.", nameof(collection));
        }

        var operationLength = Encoding.UTF8.GetByteCount(request.Operation);
        if (operationLength > MaxKeyBytes)
        {
            throw new ArgumentException($"Keys are limited to {MaxKeyBytes} UTF-8 bytes.", nameof(request));
        }

        var bytes = new byte[sizeof(ushort) + nameLength + sizeof(int) + operationLength + 1 + sizeof(long) + request.Body.Length];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)nameLength);
        Encoding.UTF8.GetBytes(collection, span[sizeof(ushort)..]);
        span = span[(sizeof(ushort) + nameLength)..];
        BinaryPrimitives.WriteInt32LittleEndian(span, operationLength);
        Encoding.UTF8.GetBytes(request.Operation, span[sizeof(int)..]);
        span = span[(sizeof(int) + operationLength)..];
        span[0] = (byte)request.ReadFrom;
        BinaryPrimitives.WriteInt64LittleEndian(span[1..], request.MinVersion);
        request.Body.CopyTo(span[(1 + sizeof(long))..]);
        return bytes;
    }

    public static byte[] SerializeProductForward(uint id, ProductRequest request) =>
        Build(w => w.Id(id).Bytes(SerializeProductRequest(request)));

    public static byte[] SerializeProductResult(ProductResult result)
    {
        // Sized exactly: one per product answer, the hot path of a cache get.
        Span<byte> address = stackalloc byte[WireFormat.MaxAddressSize];
        var addressLength = result.Master is null ? 1 : WireFormat.WriteAddress(address, result.Master);
        if (result.Master is null)
        {
            address[0] = 0;
        }

        var bytes = new byte[1 + sizeof(long) + addressLength + result.Body.Length];
        bytes[0] = (byte)result.Status;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), result.Version);
        address[..addressLength].CopyTo(bytes.AsSpan(1 + sizeof(long)));
        result.Body.CopyTo(bytes.AsSpan(1 + sizeof(long) + addressLength));
        return bytes;
    }

    public static byte[] SerializeProductAck(uint id, ProductStatus status, long version, ReadOnlySpan<byte> body)
    {
        using var writer = new Writer();
        writer.Id(id).Byte((byte)status).Int64(version).Bytes(body);
        return writer.ToArray();
    }

    public static byte[] SerializeReplicate(uint id, string collection, long version, IReadOnlyList<LineageSegment> lineage, DataChange change) =>
        Build(w => w.Id(id).Name(collection).Int64(version).Lineage(lineage).Change(change));

    /// <summary>
    /// A replicated change without its request id, in a pooled buffer: built once, sent to every replica with its own id
    /// in front (<see cref="PeerConnection.SendAsync(MessageKind, ReadOnlyMemory{byte}, ReadOnlyMemory{byte}, CancellationToken)"/>).
    /// </summary>
    public static PooledBufferStream RentReplicateBody(string collection, long version, IReadOnlyList<LineageSegment> lineage, DataChange change) =>
        Rent(w => w.Name(collection).Int64(version).Lineage(lineage).Change(change));

    public static byte[] SerializeReplicateAck(uint id, bool applied) =>
        Build(w => w.Id(id).Byte(applied ? (byte)1 : (byte)0));

    public static byte[] SerializeQuery(DataQuery query, string collection, string? key) =>
        Build(w =>
        {
            w.Byte((byte)query).Name(collection);
            if (query == DataQuery.One)
            {
                w.Key(key ?? throw new ArgumentNullException(nameof(key)));
            }
        });

    public static byte[] SerializeQueryForward(uint id, DataQuery query, string collection, string? key) =>
        Build(w => w.Id(id).Bytes(SerializeQuery(query, collection, key)));

    public static byte[] SerializeQueryResult(DataQueryResult result) =>
        Build(w => w.Byte((byte)result.Status).Int64(result.Version).Address(result.Master).Entries(result.Entries));

    public static byte[] SerializeQueryAck(uint id, DataChangeStatus status, long version, IReadOnlyList<DataEntry> entries) =>
        Build(w => w.Id(id).Byte((byte)status).Int64(version).Entries(entries));

    public static byte[] SerializeNotice(string collection, long version) =>
        Build(w => w.Name(collection).Int64(version));

    public static byte[] SerializeSyncRequest(
        uint id, string collection, long version, IReadOnlyList<LineageSegment> lineage, uint session = 0, int offset = 0) =>
        Build(w => w.Id(id).Name(collection).Int64(version).Lineage(lineage).Id(session).Int32(offset));

    public static byte[] SerializeSnapshotPage(
        uint id, uint session, int total, string collection, SnapshotKind kind, long version, long baseVersion,
        IReadOnlyList<LineageSegment> lineage, IReadOnlyList<DataEntry> entries) =>
        Build(w => w.Id(id).Id(session).Int32(total).Name(collection).Byte((byte)kind).Int64(version).Int64(baseVersion).Lineage(lineage).Entries(entries));

    /// <summary>The bytes <paramref name="entry"/> takes in a list of entries.</summary>
    /// <summary>Bytes of a put of <paramref name="item"/> in a change's operations.</summary>
    public static long PutSize(DataItem item) => EntrySize(new DataEntry(item.Key ?? string.Empty, 0, item)) - sizeof(long);

    public static long EntrySize(DataEntry entry)
    {
        long size = 1 + sizeof(long);
        if (entry.Item is not { } item)
        {
            return size + sizeof(int) + Encoding.UTF8.GetByteCount(entry.Key);
        }

        size += 1 + (item.Key is null ? 0 : sizeof(int) + Encoding.UTF8.GetByteCount(item.Key));
        return size + sizeof(int) + ((long)item.Indexes.Length * sizeof(long)) + sizeof(int) + item.Value.Length;
    }

    /// <summary>A snapshot body without request id: a record of <see cref="LogFileMeshStorage"/>.</summary>
    public static byte[] SerializeSnapshotBody(
        string collection, SnapshotKind kind, long version, long baseVersion, IReadOnlyList<LineageSegment> lineage, IReadOnlyList<DataEntry> entries) =>
        Build(w => w.Name(collection).Byte((byte)kind).Int64(version).Int64(baseVersion).Lineage(lineage).Entries(entries));

    public static byte[] SerializeContent(uint id, MeshMetadata metadata, IReadOnlyList<CollectionDataStatus> data) =>
        Build(w =>
        {
            var bytes = metadata.Serialize();
            w.Id(id).Int32(bytes.Length).Bytes(bytes).Int32(data.Count);
            foreach (var status in data)
            {
                w.Name(status.Name).Int64(status.Version).Int32(status.Count);
            }

            // Then each copy's lineage, in the same order (the controller moves a master only to a synchronized copy).
            foreach (var status in data)
            {
                w.Lineage(status.Lineage);
            }

            // Then, if any, each copy's version floor (transient collections), in the same order.
            if (data.Any(s => s.VersionFloor != 0))
            {
                foreach (var status in data)
                {
                    w.Int64(status.VersionFloor);
                }
            }
        });

    // ---- Reading ----

    private ref struct Reader(ReadOnlySpan<byte> source)
    {
        private ReadOnlySpan<byte> rest = source;

        public readonly bool End => rest.IsEmpty;

        public bool Byte(out byte value)
        {
            value = 0;
            if (rest.IsEmpty)
            {
                return false;
            }

            value = rest[0];
            rest = rest[1..];
            return true;
        }

        public bool Int32(out int value)
        {
            value = 0;
            if (rest.Length < sizeof(int))
            {
                return false;
            }

            value = BinaryPrimitives.ReadInt32LittleEndian(rest);
            rest = rest[sizeof(int)..];
            return true;
        }

        public bool Count(out int value) => Int32(out value) && value >= 0;

        public bool Id(out uint value)
        {
            value = 0;
            if (rest.Length < sizeof(uint))
            {
                return false;
            }

            value = BinaryPrimitives.ReadUInt32LittleEndian(rest);
            rest = rest[sizeof(uint)..];
            return true;
        }

        public bool Int64(out long value)
        {
            value = 0;
            if (rest.Length < sizeof(long))
            {
                return false;
            }

            value = BinaryPrimitives.ReadInt64LittleEndian(rest);
            rest = rest[sizeof(long)..];
            return true;
        }

        public bool Bytes(int length, out ReadOnlySpan<byte> bytes)
        {
            bytes = default;
            if (length < 0 || rest.Length < length)
            {
                return false;
            }

            bytes = rest[..length];
            rest = rest[length..];
            return true;
        }

        public bool Name([NotNullWhen(true)] out string? name) =>
            MeshMetadata.TryReadName(ref rest, out name) && MeshMetadata.NormalizeName(name) == name;

        /// <summary>Everything left, as the body of a product request or answer.</summary>
        public byte[] Rest()
        {
            var bytes = rest.ToArray();
            rest = default;
            return bytes;
        }

        public bool Message(DataChangeStatus status, out string? message, out DataConflict? conflict)
        {
            message = null;
            conflict = null;
            switch (status)
            {
                case DataChangeStatus.Rejected:
                    return Key(out message);

                case DataChangeStatus.Conflict:
                    if (!Key(out var key) || !Int64(out var version) || version < 0)
                    {
                        return false;
                    }

                    conflict = new DataConflict(key, version);
                    return true;

                default:
                    return true;
            }
        }

        public bool ProductStatus(out ProductStatus status)
        {
            status = default;
            if (!Byte(out var value) || value > (byte)Mesh.ProductStatus.Failed)
            {
                return false;
            }

            status = (ProductStatus)value;
            return true;
        }

        public bool Key([NotNullWhen(true)] out string? key)
        {
            key = null;
            if (!Int32(out var length) || length > MaxKeyBytes || !Bytes(length, out var bytes))
            {
                return false;
            }

            key = Encoding.UTF8.GetString(bytes);
            return true;
        }

        public bool Address(out NodeAddress? address)
        {
            address = null;
            if (rest.IsEmpty)
            {
                return false;
            }

            if (rest[0] == 0)
            {
                rest = rest[1..];
                return true;
            }

            return WireFormat.TryReadAddress(ref rest, out address);
        }

        public bool Item([NotNullWhen(true)] out DataItem? item)
        {
            item = null;
            string? key = null;
            if (!Byte(out var hasKey) || hasKey > 1 || (hasKey == 1 && !Key(out key)))
            {
                return false;
            }

            if (!Count(out var indexCount) || indexCount > rest.Length / sizeof(long))
            {
                return false;
            }

            var indexes = new long[indexCount];
            for (var i = 0; i < indexCount; i++)
            {
                Int64(out indexes[i]);
            }

            if (!Int32(out var length) || !Bytes(length, out var value))
            {
                return false;
            }

            item = new DataItem(key, indexes, value.ToArray());
            return true;
        }

        public bool Operations([NotNullWhen(true)] out IReadOnlyList<DataOperation>? operations)
        {
            operations = null;
            if (!Count(out var count))
            {
                return false;
            }

            var list = new List<DataOperation>(Math.Min(count, 1024));
            for (var i = 0; i < count; i++)
            {
                if (!Byte(out var kind))
                {
                    return false;
                }

                long? expected = null;
                if ((kind & ConditionFlag) != 0)
                {
                    if (!Int64(out var version) || version < 0)
                    {
                        return false;
                    }

                    expected = version;
                    kind = (byte)(kind & ~ConditionFlag);
                }

                if (kind == 0 && Item(out var item))
                {
                    list.Add(DataOperation.Put(item, expected));
                }
                else if (kind == 1 && Key(out var key))
                {
                    list.Add(DataOperation.Delete(key, expected));
                }
                else
                {
                    return false;
                }
            }

            operations = list;
            return true;
        }

        public bool Change([NotNullWhen(true)] out DataChange? change)
        {
            change = null;
            if (!Byte(out var kind) || kind > (byte)DataChangeKind.FeedPage)
            {
                return false;
            }

            FeedStream stream = default;
            if (kind == (byte)DataChangeKind.FeedPage)
            {
                if (!Int64(out var id) || !Int32(out var page) || page < 0 || !Byte(out var step) || step > (byte)FeedStep.Commit)
                {
                    return false;
                }

                stream = new FeedStream((ulong)id, page, (FeedStep)step);
            }

            // A feed holds unconditional puts only: it replaces everything.
            if (!Operations(out var operations)
                || (kind != (byte)DataChangeKind.Apply && operations.Any(o => o.IsDelete || o.ExpectedVersion is not null)))
            {
                return false;
            }

            change = new DataChange((DataChangeKind)kind, operations) { Stream = stream };
            return true;
        }

        public bool Entries([NotNullWhen(true)] out IReadOnlyList<DataEntry>? entries)
        {
            entries = null;
            if (!Count(out var count))
            {
                return false;
            }

            var list = new List<DataEntry>(Math.Min(count, 1024));
            for (var i = 0; i < count; i++)
            {
                if (!Byte(out var kind) || !Int64(out var version) || version < 0)
                {
                    return false;
                }

                if (kind == 0 && Item(out var item) && item.Key is not null)
                {
                    list.Add(new DataEntry(item.Key, version, item));
                }
                else if (kind == 1 && Key(out var key))
                {
                    list.Add(new DataEntry(key, version, null));
                }
                else
                {
                    return false;
                }
            }

            entries = list;
            return true;
        }

        public bool Lineage([NotNullWhen(true)] out IReadOnlyList<LineageSegment>? lineage)
        {
            lineage = null;
            if (!Count(out var count) || count > rest.Length)
            {
                return false;
            }

            var list = new List<LineageSegment>(count);
            for (var i = 0; i < count; i++)
            {
                if (!Address(out var master) || master is null || !Int64(out var start))
                {
                    return false;
                }

                list.Add(new LineageSegment(master, start));
            }

            lineage = list;
            return true;
        }

        public bool Status(out DataChangeStatus status)
        {
            status = default;
            if (!Byte(out var value) || value > (byte)DataChangeStatus.Conflict)
            {
                return false;
            }

            status = (DataChangeStatus)value;
            return true;
        }
    }

    public static bool TryParseChange(ReadOnlySpan<byte> body, [NotNullWhen(true)] out string? collection, [NotNullWhen(true)] out DataChange? change)
    {
        var reader = new Reader(body);
        change = null;
        return reader.Name(out collection) && reader.Change(out change) && reader.End;
    }

    public static bool TryParseForward(
        ReadOnlySpan<byte> body, out uint id, [NotNullWhen(true)] out string? collection, [NotNullWhen(true)] out DataChange? change)
    {
        var reader = new Reader(body);
        collection = null;
        change = null;
        return reader.Id(out id) && reader.Name(out collection) && reader.Change(out change) && reader.End;
    }

    public static bool TryParseResult(ReadOnlySpan<byte> body, [NotNullWhen(true)] out DataChangeResult? result)
    {
        var reader = new Reader(body);
        result = null;
        if (!reader.Status(out var status) || !reader.Int64(out var version) || !reader.Address(out var master)
            || !reader.Message(status, out var message, out var conflict) || !reader.End)
        {
            return false;
        }

        result = new DataChangeResult(status, version, master, message, conflict);
        return true;
    }

    /// <summary>Parses a change ack body without its request id.</summary>
    public static bool TryParseAckBody(ReadOnlySpan<byte> body, out DataChangeStatus status, out long version, out string? message, out DataConflict? conflict)
    {
        var reader = new Reader(body);
        version = 0;
        message = null;
        conflict = null;
        return reader.Status(out status) && reader.Int64(out version) && reader.Message(status, out message, out conflict) && reader.End;
    }

    public static bool TryParseProductRequest(ReadOnlySpan<byte> body, [NotNullWhen(true)] out ProductRequest? request)
    {
        var reader = new Reader(body);
        request = null;
        if (!reader.Name(out var collection) || !reader.Key(out var operation) || operation.Length == 0
            || !reader.Byte(out var readFrom) || readFrom > (byte)ReadFrom.Replica || !reader.Int64(out var minVersion) || minVersion < 0)
        {
            return false;
        }

        request = new ProductRequest(collection, operation, reader.Rest()) { ReadFrom = (ReadFrom)readFrom, MinVersion = minVersion };
        return true;
    }

    public static bool TryParseProductForward(ReadOnlySpan<byte> body, out uint id, [NotNullWhen(true)] out ProductRequest? request)
    {
        request = null;
        var reader = new Reader(body);
        return reader.Id(out id) && TryParseProductRequest(body[sizeof(uint)..], out request);
    }

    public static bool TryParseProductResult(ReadOnlySpan<byte> body, [NotNullWhen(true)] out ProductResult? result)
    {
        var reader = new Reader(body);
        result = null;
        if (!reader.ProductStatus(out var status) || !reader.Int64(out var version) || !reader.Address(out var master))
        {
            return false;
        }

        result = new ProductResult(status, version, master, reader.Rest());
        return true;
    }

    /// <summary>Parses a product ack body without its request id.</summary>
    public static bool TryParseProductAckBody(ReadOnlySpan<byte> body, out ProductStatus status, out long version, [NotNullWhen(true)] out byte[]? result)
    {
        var reader = new Reader(body);
        version = 0;
        result = null;
        if (!reader.ProductStatus(out status) || !reader.Int64(out version))
        {
            return false;
        }

        result = reader.Rest();
        return true;
    }

    public static bool TryParseReplicate(
        ReadOnlySpan<byte> body, out uint id, [NotNullWhen(true)] out string? collection, out long version,
        [NotNullWhen(true)] out IReadOnlyList<LineageSegment>? lineage, [NotNullWhen(true)] out DataChange? change)
    {
        var reader = new Reader(body);
        collection = null;
        version = 0;
        lineage = null;
        change = null;
        return reader.Id(out id) && reader.Name(out collection) && reader.Int64(out version) && version > 0
            && reader.Lineage(out lineage) && reader.Change(out change) && reader.End;
    }

    public static bool TryParseQuery(ReadOnlySpan<byte> body, out DataQuery query, [NotNullWhen(true)] out string? collection, out string? key)
    {
        var reader = new Reader(body);
        query = default;
        collection = null;
        key = null;
        if (!reader.Byte(out var value) || value > (byte)DataQuery.All)
        {
            return false;
        }

        query = (DataQuery)value;
        return reader.Name(out collection) && (query != DataQuery.One || reader.Key(out key)) && reader.End;
    }

    public static bool TryParseQueryForward(ReadOnlySpan<byte> body, out uint id, out DataQuery query, [NotNullWhen(true)] out string? collection, out string? key)
    {
        query = default;
        collection = null;
        key = null;
        if (body.Length < sizeof(uint))
        {
            id = 0;
            return false;
        }

        id = BinaryPrimitives.ReadUInt32LittleEndian(body);
        return TryParseQuery(body[sizeof(uint)..], out query, out collection, out key);
    }

    public static bool TryParseQueryResult(ReadOnlySpan<byte> body, [NotNullWhen(true)] out DataQueryResult? result)
    {
        var reader = new Reader(body);
        result = null;
        if (!reader.Status(out var status) || !reader.Int64(out var version) || !reader.Address(out var master)
            || !reader.Entries(out var entries) || !reader.End)
        {
            return false;
        }

        result = new DataQueryResult(status, version, master, entries);
        return true;
    }

    /// <summary>Parses a query ack body without its request id.</summary>
    public static bool TryParseQueryAckBody(
        ReadOnlySpan<byte> body, out DataChangeStatus status, out long version, [NotNullWhen(true)] out IReadOnlyList<DataEntry>? entries)
    {
        var reader = new Reader(body);
        version = 0;
        entries = null;
        return reader.Status(out status) && reader.Int64(out version) && reader.Entries(out entries) && reader.End;
    }

    public static bool TryParseNotice(ReadOnlySpan<byte> body, [NotNullWhen(true)] out string? collection, out long version)
    {
        var reader = new Reader(body);
        version = 0;
        return reader.Name(out collection) && reader.Int64(out version) && reader.End;
    }

    public static bool TryParseSyncRequest(
        ReadOnlySpan<byte> body,
        out uint id,
        [NotNullWhen(true)] out string? collection,
        out long version,
        [NotNullWhen(true)] out IReadOnlyList<LineageSegment>? lineage,
        out uint session,
        out int offset)
    {
        var reader = new Reader(body);
        collection = null;
        version = 0;
        lineage = null;
        session = 0;
        offset = 0;
        return reader.Id(out id) && reader.Name(out collection) && reader.Int64(out version) && version >= 0
            && reader.Lineage(out lineage) && reader.Id(out session) && reader.Count(out offset) && reader.End;
    }

    /// <summary>Parses a snapshot page without its request id.</summary>
    public static bool TryParseSnapshotPage(ReadOnlySpan<byte> body, [NotNullWhen(true)] out SnapshotPage? page)
    {
        page = null;
        if (body.Length < sizeof(uint) + sizeof(int))
        {
            return false;
        }

        var session = BinaryPrimitives.ReadUInt32LittleEndian(body);
        var total = BinaryPrimitives.ReadInt32LittleEndian(body[sizeof(uint)..]);
        if (total < 0 || !TryParseSnapshotBody(body[(sizeof(uint) + sizeof(int))..], out var collection, out var kind, out var version, out var baseVersion, out var lineage, out var entries))
        {
            return false;
        }

        page = new SnapshotPage(collection, kind, version, baseVersion, lineage, entries, session, total);
        return true;
    }

    /// <summary>Parses a snapshot body without its request id.</summary>
    public static bool TryParseSnapshotBody(
        ReadOnlySpan<byte> body,
        [NotNullWhen(true)] out string? collection,
        out SnapshotKind kind,
        out long version,
        out long baseVersion,
        [NotNullWhen(true)] out IReadOnlyList<LineageSegment>? lineage,
        [NotNullWhen(true)] out IReadOnlyList<DataEntry>? entries)
    {
        var reader = new Reader(body);
        kind = default;
        version = 0;
        baseVersion = 0;
        lineage = null;
        entries = null;
        if (!reader.Name(out collection) || !reader.Byte(out var value) || value > (byte)SnapshotKind.NotReady)
        {
            return false;
        }

        kind = (SnapshotKind)value;
        return reader.Int64(out version) && version >= 0 && reader.Int64(out baseVersion) && baseVersion >= 0 && baseVersion <= version
            && reader.Lineage(out lineage) && reader.Entries(out entries) && reader.End;
    }

    /// <summary>Parses a content body without its request id.</summary>
    public static bool TryParseContentBody(ReadOnlySpan<byte> body, [NotNullWhen(true)] out NodeContent? content)
    {
        var reader = new Reader(body);
        content = null;
        if (!reader.Count(out var length) || !reader.Bytes(length, out var bytes) || !MeshMetadata.TryParse(bytes, out var metadata)
            || !reader.Count(out var count))
        {
            return false;
        }

        var data = new List<CollectionDataStatus>(Math.Min(count, 1024));
        for (var i = 0; i < count; i++)
        {
            if (!reader.Name(out var name) || !reader.Int64(out var version) || !reader.Int32(out var items))
            {
                return false;
            }

            data.Add(new CollectionDataStatus(name, version, items));
        }

        for (var i = 0; i < data.Count && !reader.End; i++)
        {
            if (!reader.Lineage(out var lineage))
            {
                return false;
            }

            data[i] = data[i] with { Lineage = lineage };
        }

        for (var i = 0; i < data.Count && !reader.End; i++)
        {
            if (!reader.Int64(out var floor))
            {
                return false;
            }

            data[i] = data[i] with { VersionFloor = floor };
        }

        content = new NodeContent(metadata, data);
        return reader.End;
    }
}
