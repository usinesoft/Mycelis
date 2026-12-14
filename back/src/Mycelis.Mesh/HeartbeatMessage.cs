using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Mycelis.Mesh;

/// <summary>
/// Sent periodically by every node to every peer it considers active.
/// <para>
/// Binary layout (little-endian): address length (1 byte: 4 or 16), address bytes, port (uint16),
/// metadata version (int64), role (1 byte, <see cref="NodeRole"/>), the node the sender follows: 0 for none,
/// or an address in the same encoding as the sender's, then the sender's <see cref="NodeLocation"/> (datacenter and
/// rack, each a length byte and UTF-8 bytes; absent is read as none).
/// </para>
/// </summary>
/// <param name="Leader">The node the sender sees in position to be controller (itself included); its vote.</param>
/// <param name="Location">Where the sender runs (<see cref="MeshOptions.Datacenter"/>, <see cref="MeshOptions.Rack"/>).</param>
public sealed record HeartbeatMessage(NodeAddress Sender, long MetadataVersion, NodeRole Role, NodeAddress? Leader = null, NodeLocation? Location = null)
{
    public byte[] Serialize()
    {
        var location = Location ?? NodeLocation.None;
        var buffer = new byte[2 * WireFormat.MaxAddressSize + sizeof(long) + 1 + location.Size].AsSpan();
        var length = WireFormat.WriteAddress(buffer, Sender);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[length..], MetadataVersion);
        length += sizeof(long);
        buffer[length++] = (byte)Role;
        if (Leader is null)
        {
            buffer[length++] = 0;
        }
        else
        {
            length += WireFormat.WriteAddress(buffer[length..], Leader);
        }

        length += location.Write(buffer[length..]);
        return buffer[..length].ToArray();
    }

    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out HeartbeatMessage? message)
    {
        message = null;
        if (!WireFormat.TryReadAddress(ref data, out var sender) || data.Length < sizeof(long) + 2)
        {
            return false;
        }

        var version = BinaryPrimitives.ReadInt64LittleEndian(data);
        var role = (NodeRole)data[sizeof(long)];
        data = data[(sizeof(long) + 1)..];
        if (!Enum.IsDefined(role))
        {
            return false;
        }

        NodeAddress? leader = null;
        if (data is [0, ..])
        {
            data = data[1..];
        }
        else if (!WireFormat.TryReadAddress(ref data, out leader))
        {
            return false;
        }

        var location = NodeLocation.None;
        if (!data.IsEmpty && !NodeLocation.TryRead(ref data, out location))
        {
            return false;
        }

        if (!data.IsEmpty)
        {
            return false;
        }

        message = new HeartbeatMessage(sender, version, role, leader, location.IsNone ? null : location);
        return true;
    }
}
