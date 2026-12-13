using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Mycelis.Mesh;

public enum CollectionOperation : byte
{
    Add = 0,
    Remove = 1,
    Rename = 2,
}

/// <summary>A change to the collections of the <see cref="MeshMetadata"/>.</summary>
/// <param name="NewName">The new name; only for <see cref="CollectionOperation.Rename"/>.</param>
public sealed record CollectionChange(CollectionOperation Operation, string Name, string? NewName = null)
{
    public static CollectionChange Add(string name) => new(CollectionOperation.Add, name);

    public static CollectionChange Remove(string name) => new(CollectionOperation.Remove, name);

    public static CollectionChange Rename(string name, string newName) => new(CollectionOperation.Rename, name, newName);
}

public enum CollectionChangeStatus : byte
{
    /// <summary>The controller applied the change; the metadata has a new version.</summary>
    Done = 0,

    /// <summary>A collection with that name (the new name, for a rename) already exists.</summary>
    AlreadyExists = 1,

    /// <summary>No collection has that name.</summary>
    NotFound = 2,

    /// <summary>The name is empty after trimming, holds control characters or is too long.</summary>
    InvalidName = 3,

    /// <summary>The node that received the request sees no controller (election under way, or no active peer).</summary>
    NoController = 4,

    /// <summary>The controller did not answer in time.</summary>
    Unreachable = 5,

    /// <summary>The node the request was routed to is no longer the controller; try again.</summary>
    NotController = 6,

    /// <summary>The controller could not get a majority of the nodes to accept the change: it was not applied.</summary>
    NoQuorum = 7,

    /// <summary>The controller could not save the new metadata to its storage: it was not applied.</summary>
    StorageFailed = 8,
}

/// <param name="MetadataVersion">The metadata version after the change, or the current one if it was not applied.</param>
/// <param name="Controller">The controller that handled the change, when one was found.</param>
public sealed record CollectionChangeResult(CollectionChangeStatus Status, long MetadataVersion, NodeAddress? Controller);

/// <summary>
/// Wire format of the collection-change frames (little-endian; names as in <see cref="MeshMetadata.WriteName"/>):
/// <list type="bullet">
/// <item>request, client to node: operation (1 byte), name, and the new name for a rename;</item>
/// <item>response, node to client: status (1 byte), metadata version (int64), then the controller address if known;</item>
/// <item>forward, node to controller: request id (uint32), then the request;</item>
/// <item>ack, controller to node: request id (uint32), status (1 byte), metadata version (int64).</item>
/// </list>
/// </summary>
internal static class CollectionChangeMessages
{
    /// <summary>The names must fit the wire (<see cref="MeshMetadata.MaxNameBytes"/>): validate them first.</summary>
    public static byte[] SerializeRequest(CollectionChange change)
    {
        using var stream = new MemoryStream();
        stream.WriteByte((byte)change.Operation);
        MeshMetadata.WriteName(stream, change.Name);
        if (change.Operation == CollectionOperation.Rename)
        {
            MeshMetadata.WriteName(stream, change.NewName ?? string.Empty);
        }

        return stream.ToArray();
    }

    public static bool TryParseRequest(ReadOnlySpan<byte> body, [NotNullWhen(true)] out CollectionChange? change)
    {
        change = null;
        if (body.IsEmpty || body[0] > (byte)CollectionOperation.Rename)
        {
            return false;
        }

        var operation = (CollectionOperation)body[0];
        var rest = body[1..];
        if (!MeshMetadata.TryReadName(ref rest, out var name))
        {
            return false;
        }

        string? newName = null;
        if (operation == CollectionOperation.Rename && !MeshMetadata.TryReadName(ref rest, out newName))
        {
            return false;
        }

        if (!rest.IsEmpty)
        {
            return false;
        }

        change = new CollectionChange(operation, name, newName);
        return true;
    }

    public static byte[] SerializeResult(CollectionChangeResult result)
    {
        Span<byte> buffer = stackalloc byte[1 + sizeof(long) + WireFormat.MaxAddressSize];
        buffer[0] = (byte)result.Status;
        BinaryPrimitives.WriteInt64LittleEndian(buffer[1..], result.MetadataVersion);
        var length = 1 + sizeof(long);
        if (result.Controller is not null)
        {
            length += WireFormat.WriteAddress(buffer[length..], result.Controller);
        }

        return buffer[..length].ToArray();
    }

    public static bool TryParseResult(ReadOnlySpan<byte> body, [NotNullWhen(true)] out CollectionChangeResult? result)
    {
        result = null;
        if (body.Length < 1 + sizeof(long) || body[0] > (byte)CollectionChangeStatus.StorageFailed)
        {
            return false;
        }

        var status = (CollectionChangeStatus)body[0];
        var version = BinaryPrimitives.ReadInt64LittleEndian(body[1..]);
        var rest = body[(1 + sizeof(long))..];
        NodeAddress? controller = null;
        if (!rest.IsEmpty && (!WireFormat.TryReadAddress(ref rest, out controller) || !rest.IsEmpty))
        {
            return false;
        }

        result = new CollectionChangeResult(status, version, controller);
        return true;
    }

    public static byte[] SerializeForward(uint id, CollectionChange change)
    {
        var request = SerializeRequest(change);
        var buffer = new byte[sizeof(uint) + request.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, id);
        request.CopyTo(buffer, sizeof(uint));
        return buffer;
    }

    public static bool TryParseForward(ReadOnlySpan<byte> body, out uint id, [NotNullWhen(true)] out CollectionChange? change)
    {
        id = 0;
        change = null;
        if (body.Length < sizeof(uint))
        {
            return false;
        }

        id = BinaryPrimitives.ReadUInt32LittleEndian(body);
        return TryParseRequest(body[sizeof(uint)..], out change);
    }

    public static byte[] SerializeAck(uint id, CollectionChangeStatus status, long version)
    {
        var buffer = new byte[sizeof(uint) + 1 + sizeof(long)];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, id);
        buffer[sizeof(uint)] = (byte)status;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(sizeof(uint) + 1), version);
        return buffer;
    }

    /// <summary>Parses an ack body without its request id (the id is consumed by the routing node).</summary>
    public static bool TryParseAckBody(ReadOnlySpan<byte> body, out CollectionChangeStatus status, out long version)
    {
        status = default;
        version = 0;
        if (body.Length != 1 + sizeof(long) || body[0] > (byte)CollectionChangeStatus.StorageFailed)
        {
            return false;
        }

        status = (CollectionChangeStatus)body[0];
        version = BinaryPrimitives.ReadInt64LittleEndian(body[1..]);
        return true;
    }
}
