using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;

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
    private const int FixedSize = 1 + sizeof(ushort) + sizeof(long) + 1;

    public byte[] Serialize()
    {
        Span<byte> address = stackalloc byte[16];
        Sender.Address.TryWriteBytes(address, out var addressLength);

        var buffer = new byte[FixedSize + addressLength];
        var span = buffer.AsSpan();
        span[0] = (byte)addressLength;
        address[..addressLength].CopyTo(span[1..]);
        span = span[(1 + addressLength)..];
        BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)Sender.Port);
        BinaryPrimitives.WriteInt64LittleEndian(span[sizeof(ushort)..], MetadataVersion);
        span[sizeof(ushort) + sizeof(long)] = (byte)Role;
        return buffer;
    }

    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out HeartbeatMessage? message)
    {
        message = null;
        if (data.IsEmpty || data[0] is not (4 or 16) || data.Length != FixedSize + data[0])
        {
            return false;
        }

        var address = new IPAddress(data.Slice(1, data[0]));
        var rest = data[(1 + data[0])..];
        var port = BinaryPrimitives.ReadUInt16LittleEndian(rest);
        var version = BinaryPrimitives.ReadInt64LittleEndian(rest[sizeof(ushort)..]);
        var role = (NodeRole)rest[sizeof(ushort) + sizeof(long)];
        if (port == 0 || !Enum.IsDefined(role))
        {
            return false;
        }

        message = new HeartbeatMessage(new NodeAddress(address, port), version, role);
        return true;
    }
}
