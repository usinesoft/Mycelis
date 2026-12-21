using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Mycelis.Mesh;

/// <summary>
/// Sent periodically by every node to every peer it considers active.
/// <para>
/// Binary layout (little-endian): address length (1 byte: 4 or 16), address bytes, port (uint16),
/// metadata version (int64), role (1 byte, <see cref="NodeRole"/>), the node the sender follows: 0 for none,
/// or an address in the same encoding as the sender's, then the sender's <see cref="NodeLocation"/> (datacenter and
/// rack, each a length byte and UTF-8 bytes; absent is read as none), then, when the sender masters collections it is
/// ready for, their <see cref="CollectionMark"/>s: count (uint16), then per collection its index in the sender's
/// metadata (uint32), its version (int64) and the start of the sender's lineage segment (int64); absent is read as none.
/// </para>
/// </summary>
/// <param name="Leader">The node the sender sees in position to be controller (itself included); its vote.</param>
/// <param name="Location">Where the sender runs (<see cref="MeshOptions.Datacenter"/>, <see cref="MeshOptions.Rack"/>).</param>
/// <param name="Collections">
/// The collections the sender is master of and Ready for (at most <see cref="MaxCollections"/>), by index in its
/// metadata of version <see cref="MetadataVersion"/>: replicas that missed a change or a notice catch up.
/// </param>
public sealed record HeartbeatMessage(
    NodeAddress Sender, long MetadataVersion, NodeRole Role, NodeAddress? Leader = null, NodeLocation? Location = null, IReadOnlyList<CollectionMark>? Collections = null)
{
    /// <summary>Most collection marks in one heartbeat (20 bytes each); a node that masters more rotates them.</summary>
    public const int MaxCollections = 256;

    private const int MarkSize = sizeof(uint) + 2 * sizeof(long);

    public bool Equals(HeartbeatMessage? other) =>
        other is not null && Sender == other.Sender && MetadataVersion == other.MetadataVersion && Role == other.Role
        && Leader == other.Leader && Location == other.Location
        && (Collections ?? []).SequenceEqual(other.Collections ?? []);

    public override int GetHashCode() => HashCode.Combine(Sender, MetadataVersion, Role, Leader, Location, Collections?.Count ?? 0);

    public byte[] Serialize()
    {
        var location = Location ?? NodeLocation.None;
        var marks = Collections ?? [];
        if (marks.Count > MaxCollections)
        {
            throw new ArgumentException($"A heartbeat carries at most {MaxCollections} collections.");
        }

        var buffer = new byte[2 * WireFormat.MaxAddressSize + sizeof(long) + 1 + location.Size + sizeof(ushort) + marks.Count * MarkSize].AsSpan();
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
        if (marks.Count > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buffer[length..], (ushort)marks.Count);
            length += sizeof(ushort);
            foreach (var mark in marks)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buffer[length..], mark.Index);
                BinaryPrimitives.WriteInt64LittleEndian(buffer[(length + sizeof(uint))..], mark.Version);
                BinaryPrimitives.WriteInt64LittleEndian(buffer[(length + sizeof(uint) + sizeof(long))..], mark.SegmentStart);
                length += MarkSize;
            }
        }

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

        CollectionMark[]? marks = null;
        if (!data.IsEmpty)
        {
            if (data.Length < sizeof(ushort))
            {
                return false;
            }

            var count = BinaryPrimitives.ReadUInt16LittleEndian(data);
            data = data[sizeof(ushort)..];
            if (count == 0 || count > MaxCollections || data.Length != count * MarkSize)
            {
                return false;
            }

            marks = new CollectionMark[count];
            for (var i = 0; i < count; i++, data = data[MarkSize..])
            {
                marks[i] = new CollectionMark(
                    BinaryPrimitives.ReadUInt32LittleEndian(data),
                    BinaryPrimitives.ReadInt64LittleEndian(data[sizeof(uint)..]),
                    BinaryPrimitives.ReadInt64LittleEndian(data[(sizeof(uint) + sizeof(long))..]));
            }
        }

        message = new HeartbeatMessage(sender, version, role, leader, location.IsNone ? null : location, marks);
        return true;
    }
}

/// <summary>
/// A collection's state on its master, in a heartbeat: <paramref name="Index"/> = its position in the master's metadata,
/// <paramref name="Version"/> its data version, <paramref name="SegmentStart"/> the first version of the master's own
/// lineage segment (the last one).
/// </summary>
public readonly record struct CollectionMark(uint Index, long Version, long SegmentStart);
