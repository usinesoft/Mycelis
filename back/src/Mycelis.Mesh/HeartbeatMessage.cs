using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Mycelis.Mesh;

/// <summary>
/// Sent periodically by every node to every peer it considers active.
/// <para>
/// Binary layout (little-endian): address length (1 byte: 4 or 16), address bytes, port (uint16),
/// metadata version (int64), role (1 byte, <see cref="NodeRole"/>).
/// </para>
/// </summary>
public sealed record HeartbeatMessage(NodeAddress Sender, long MetadataVersion, NodeRole Role)
{
    public byte[] Serialize()
    {
        Span<byte> buffer = stackalloc byte[WireFormat.MaxAddressSize + sizeof(long) + 1];
        var length = WireFormat.WriteAddress(buffer, Sender);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[length..], MetadataVersion);
        length += sizeof(long);
        buffer[length++] = (byte)Role;
        return buffer[..length].ToArray();
    }

    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out HeartbeatMessage? message)
    {
        message = null;
        if (!WireFormat.TryReadAddress(ref data, out var sender) || data.Length != sizeof(long) + 1)
        {
            return false;
        }

        var version = BinaryPrimitives.ReadInt64LittleEndian(data);
        var role = (NodeRole)data[sizeof(long)];
        if (!Enum.IsDefined(role))
        {
            return false;
        }

        message = new HeartbeatMessage(sender, version, role);
        return true;
    }
}
