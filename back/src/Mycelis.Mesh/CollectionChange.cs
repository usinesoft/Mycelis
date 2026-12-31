using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Mycelis.Mesh;

public enum CollectionOperation : byte
{
    Add = 0,
    Remove = 1,
    Rename = 2,

    /// <summary>Wrap the key of secret collections for one more certificate (<see cref="CollectionChange.Certificate"/>: its DER).</summary>
    AddSecretCertificate = 3,

    /// <summary>Drop the key of secret collections wrapped for a certificate (<see cref="CollectionChange.Certificate"/>: its SHA-256).</summary>
    RemoveSecretCertificate = 4,
}

/// <summary>
/// A change to the collections of the <see cref="MeshMetadata"/>, or to the certificates the key of secret collections
/// is wrapped for (<see cref="MeshSecrets"/>; <see cref="Name"/> is then empty).
/// </summary>
/// <param name="NewName">The new name; only for <see cref="CollectionOperation.Rename"/>.</param>
/// <param name="Settings">
/// Only for <see cref="CollectionOperation.Add"/>: the collection's settings, in the product's format (null for its
/// defaults). The controller's product checks and completes them (<see cref="MeshProduct.PrepareSettings"/>), and they
/// are kept in the metadata (<see cref="MeshMetadata.SettingsOf"/>) for the collection's life.
/// </param>
/// <param name="Certificate">
/// For <see cref="CollectionOperation.AddSecretCertificate"/> the certificate (DER, public part only), for
/// <see cref="CollectionOperation.RemoveSecretCertificate"/> its SHA-256.
/// </param>
public sealed record CollectionChange(
    CollectionOperation Operation, string Name, string? NewName = null, string? Settings = null, byte[]? Certificate = null)
{
    /// <summary>Largest certificate in an <see cref="CollectionOperation.AddSecretCertificate"/>, in bytes.</summary>
    public const int MaxCertificateBytes = 16 * 1024;

    /// <summary>Whether <see cref="Operation"/> is about the certificates of secret collections, not a collection.</summary>
    public bool IsCertificateChange => Operation is CollectionOperation.AddSecretCertificate or CollectionOperation.RemoveSecretCertificate;

    /// <summary>Wrap the key of secret collections for <paramref name="certificate"/> too (its DER: the public part is enough).</summary>
    public static CollectionChange AddSecretCertificate(byte[] certificate) =>
        new(CollectionOperation.AddSecretCertificate, string.Empty, Certificate: certificate);

    /// <summary>Drop the key of secret collections wrapped for the certificate whose SHA-256 is <paramref name="certificateHash"/>.</summary>
    public static CollectionChange RemoveSecretCertificate(byte[] certificateHash) =>
        new(CollectionOperation.RemoveSecretCertificate, string.Empty, Certificate: certificateHash);

    public static CollectionChange Add(string name, string? settings = null) => new(CollectionOperation.Add, name, Settings: settings);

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

    /// <summary>The product refused the settings of a new collection (see the result's message), or they are too long.</summary>
    InvalidSettings = 9,
}

/// <param name="MetadataVersion">The metadata version after the change, or the current one if it was not applied.</param>
/// <param name="Controller">The controller that handled the change, when one was found.</param>
/// <param name="Message">For <see cref="CollectionChangeStatus.InvalidSettings"/>: why.</param>
public sealed record CollectionChangeResult(CollectionChangeStatus Status, long MetadataVersion, NodeAddress? Controller, string? Message = null);

/// <summary>
/// Wire format of the collection-change frames (little-endian; names as in <see cref="MeshMetadata.WriteName"/>):
/// <list type="bullet">
/// <item>request, client to node: operation (1 byte), name, then the new name for a rename, the settings for an add
/// (<see cref="MeshMetadata.WriteSettings"/>); for a certificate change, the operation then the certificate or its
/// hash (uint16 length + bytes), no name;</item>
/// <item>response, node to client: status (1 byte), metadata version (int64), then the controller address if known,
/// then for InvalidSettings (with a controller) the reason as UTF-8 (the rest of the frame);</item>
/// <item>forward, node to controller: request id (uint32), then the request;</item>
/// <item>ack, controller to node: request id (uint32), status (1 byte), metadata version (int64), then for
/// InvalidSettings the reason as UTF-8.</item>
/// </list>
/// </summary>
internal static class CollectionChangeMessages
{
    // A reason is cut to MaxMessageChars characters.
    private const int MaxMessageChars = 4096;

    private static byte[] MessageBytes(CollectionChangeStatus status, string? message) =>
        status == CollectionChangeStatus.InvalidSettings && message is not null
            ? Encoding.UTF8.GetBytes(message.Length > MaxMessageChars ? message[..MaxMessageChars] : message)
            : [];

    /// <summary>The names must fit the wire (<see cref="MeshMetadata.MaxNameBytes"/>): validate them first.</summary>
    public static byte[] SerializeRequest(CollectionChange change)
    {
        using var stream = new MemoryStream();
        stream.WriteByte((byte)change.Operation);
        if (change.IsCertificateChange)
        {
            var certificate = change.Certificate ?? [];
            Span<byte> length = stackalloc byte[sizeof(ushort)];
            BinaryPrimitives.WriteUInt16LittleEndian(length, checked((ushort)certificate.Length));
            stream.Write(length);
            stream.Write(certificate);
            return stream.ToArray();
        }

        MeshMetadata.WriteName(stream, change.Name);
        if (change.Operation == CollectionOperation.Rename)
        {
            MeshMetadata.WriteName(stream, change.NewName ?? string.Empty);
        }
        else if (change.Operation == CollectionOperation.Add)
        {
            MeshMetadata.WriteSettings(stream, change.Settings);
        }

        return stream.ToArray();
    }

    public static bool TryParseRequest(ReadOnlySpan<byte> body, [NotNullWhen(true)] out CollectionChange? change)
    {
        change = null;
        if (body.IsEmpty || body[0] > (byte)CollectionOperation.RemoveSecretCertificate)
        {
            return false;
        }

        var operation = (CollectionOperation)body[0];
        var rest = body[1..];
        if (operation is CollectionOperation.AddSecretCertificate or CollectionOperation.RemoveSecretCertificate)
        {
            if (rest.Length < sizeof(ushort) || rest.Length != sizeof(ushort) + BinaryPrimitives.ReadUInt16LittleEndian(rest))
            {
                return false;
            }

            change = new CollectionChange(operation, string.Empty, Certificate: rest[sizeof(ushort)..].ToArray());
            return true;
        }

        if (!MeshMetadata.TryReadName(ref rest, out var name))
        {
            return false;
        }

        string? newName = null;
        if (operation == CollectionOperation.Rename && !MeshMetadata.TryReadName(ref rest, out newName))
        {
            return false;
        }

        string? settings = null;
        if (operation == CollectionOperation.Add && !MeshMetadata.TryReadSettings(ref rest, out settings))
        {
            return false;
        }

        if (!rest.IsEmpty)
        {
            return false;
        }

        change = new CollectionChange(operation, name, newName, settings);
        return true;
    }

    public static byte[] SerializeResult(CollectionChangeResult result)
    {
        Span<byte> buffer = stackalloc byte[1 + sizeof(long) + WireFormat.MaxAddressSize];
        buffer[0] = (byte)result.Status;
        BinaryPrimitives.WriteInt64LittleEndian(buffer[1..], result.MetadataVersion);
        var length = 1 + sizeof(long);
        if (result.Controller is null)
        {
            return buffer[..length].ToArray();
        }

        length += WireFormat.WriteAddress(buffer[length..], result.Controller);
        return [.. buffer[..length], .. MessageBytes(result.Status, result.Message)];
    }

    public static bool TryParseResult(ReadOnlySpan<byte> body, [NotNullWhen(true)] out CollectionChangeResult? result)
    {
        result = null;
        if (body.Length < 1 + sizeof(long) || body[0] > (byte)CollectionChangeStatus.InvalidSettings)
        {
            return false;
        }

        var status = (CollectionChangeStatus)body[0];
        var version = BinaryPrimitives.ReadInt64LittleEndian(body[1..]);
        var rest = body[(1 + sizeof(long))..];
        NodeAddress? controller = null;
        if (!rest.IsEmpty && (!WireFormat.TryReadAddress(ref rest, out controller) || (!rest.IsEmpty && status != CollectionChangeStatus.InvalidSettings)))
        {
            return false;
        }

        result = new CollectionChangeResult(status, version, controller, rest.IsEmpty ? null : Encoding.UTF8.GetString(rest));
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

    public static byte[] SerializeAck(uint id, CollectionChangeStatus status, long version, string? message = null)
    {
        var reason = MessageBytes(status, message);
        var buffer = new byte[sizeof(uint) + 1 + sizeof(long) + reason.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, id);
        buffer[sizeof(uint)] = (byte)status;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(sizeof(uint) + 1), version);
        reason.CopyTo(buffer, sizeof(uint) + 1 + sizeof(long));
        return buffer;
    }

    /// <summary>Parses an ack body without its request id (the id is consumed by the routing node).</summary>
    public static bool TryParseAckBody(ReadOnlySpan<byte> body, out CollectionChangeStatus status, out long version, out string? message)
    {
        status = default;
        version = 0;
        message = null;
        if (body.Length < 1 + sizeof(long) || body[0] > (byte)CollectionChangeStatus.InvalidSettings
            || (body.Length > 1 + sizeof(long) && body[0] != (byte)CollectionChangeStatus.InvalidSettings))
        {
            return false;
        }

        status = (CollectionChangeStatus)body[0];
        version = BinaryPrimitives.ReadInt64LittleEndian(body[1..]);
        message = body.Length > 1 + sizeof(long) ? Encoding.UTF8.GetString(body[(1 + sizeof(long))..]) : null;
        return true;
    }
}
