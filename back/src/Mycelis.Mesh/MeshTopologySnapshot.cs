using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Mycelis.Mesh;

/// <summary>One node of a <see cref="MeshTopologySnapshot"/>.</summary>
/// <param name="Role">Last role reported by the node; null when unknown (never heard from, or disabled).</param>
/// <param name="Location">Where the node runs, as it last reported; null when not heard from yet (or not given).</param>
/// <param name="OutboundOnly">The node can only open connections: a client can reach it only from where it runs.</param>
public sealed record TopologyNode(NodeAddress Address, int Rank, NodeState State, NodeRole? Role, NodeLocation? Location = null, bool OutboundOnly = false);

/// <summary>
/// The mesh topology as seen by one node (<paramref name="Source"/>): every known node in rank order, with its
/// state and role. This is what a <see cref="MeshClient"/> reads.
/// <para>
/// Binary layout (little-endian): source address, metadata version (int64), node count (uint16), then per node in
/// rank order: address, state (1 byte), role (1 byte, 0xFF when unknown), flags (1 byte: 1 = outbound-only), location
/// (as in the heartbeat). Addresses use the heartbeat encoding.
/// </para>
/// </summary>
public sealed record MeshTopologySnapshot(NodeAddress Source, long MetadataVersion, IReadOnlyList<TopologyNode> Nodes)
{
    private const byte UnknownRole = 0xFF;
    private const byte OutboundOnlyFlag = 1;

    /// <summary>The controller as seen by <see cref="Source"/>, or null if there is none.</summary>
    public NodeAddress? Controller =>
        Nodes.FirstOrDefault(n => n.State == NodeState.Active && n.Role == NodeRole.Controller)?.Address;

    /// <summary>
    /// False when the answering node reports itself disabled (it was stopped): it hears from no peer, so its view of
    /// the others is not current.
    /// </summary>
    public bool SourceIsActive => Nodes.FirstOrDefault(n => n.Address == Source)?.State != NodeState.Disabled;

    internal byte[] Serialize()
    {
        var writer = new ArrayBufferWriter<byte>();
        WriteAddress(writer, Source);
        var header = writer.GetSpan(sizeof(long) + sizeof(ushort));
        BinaryPrimitives.WriteInt64LittleEndian(header, MetadataVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(header[sizeof(long)..], checked((ushort)Nodes.Count));
        writer.Advance(sizeof(long) + sizeof(ushort));

        foreach (var node in Nodes)
        {
            WriteAddress(writer, node.Address);
            var span = writer.GetSpan(3);
            span[0] = (byte)node.State;
            span[1] = node.Role is { } role ? (byte)role : UnknownRole;
            span[2] = node.OutboundOnly ? OutboundOnlyFlag : (byte)0;
            writer.Advance(3);
            var location = node.Location ?? NodeLocation.None;
            writer.Advance(location.Write(writer.GetSpan(location.Size)));
        }

        return writer.WrittenSpan.ToArray();
    }

    internal static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out MeshTopologySnapshot? snapshot)
    {
        snapshot = null;
        if (!WireFormat.TryReadAddress(ref data, out var source) || data.Length < sizeof(long) + sizeof(ushort))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadInt64LittleEndian(data);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[sizeof(long)..]);
        data = data[(sizeof(long) + sizeof(ushort))..];

        var nodes = new List<TopologyNode>(count);
        for (var rank = 0; rank < count; rank++)
        {
            if (!WireFormat.TryReadAddress(ref data, out var address) || data.Length < 3)
            {
                return false;
            }

            var state = (NodeState)data[0];
            NodeRole? role = data[1] == UnknownRole ? null : (NodeRole)data[1];
            if (!Enum.IsDefined(state) || (role is { } r && !Enum.IsDefined(r)))
            {
                return false;
            }

            if (data[2] > OutboundOnlyFlag)
            {
                return false;
            }

            var outboundOnly = data[2] == OutboundOnlyFlag;
            data = data[3..];
            if (!NodeLocation.TryRead(ref data, out var location))
            {
                return false;
            }

            nodes.Add(new TopologyNode(address, rank, state, role, location.IsNone ? null : location, outboundOnly));
        }

        if (!data.IsEmpty)
        {
            return false;
        }

        snapshot = new MeshTopologySnapshot(source, version, nodes);
        return true;
    }

    private static void WriteAddress(ArrayBufferWriter<byte> writer, NodeAddress address)
    {
        var span = writer.GetSpan(WireFormat.MaxAddressSize);
        writer.Advance(WireFormat.WriteAddress(span, address));
    }
}
