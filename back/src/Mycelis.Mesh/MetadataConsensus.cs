using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Mycelis.Mesh;

/// <summary>
/// A controller's ballot in the metadata agreement: a term, then the controller's address, so two controllers never
/// share one. Ordered by term, then address. A controller takes a term above every one it has seen.
/// </summary>
public sealed record MetadataBallot(long Term, NodeAddress Node) : IComparable<MetadataBallot>
{
    public int CompareTo(MetadataBallot? other) =>
        other is null ? 1 : Term != other.Term ? Term.CompareTo(other.Term) : Node.CompareTo(other.Node);

    public static bool operator <(MetadataBallot? left, MetadataBallot? right) => Compare(left, right) < 0;

    public static bool operator >(MetadataBallot? left, MetadataBallot? right) => Compare(left, right) > 0;

    public static bool operator <=(MetadataBallot? left, MetadataBallot? right) => Compare(left, right) <= 0;

    public static bool operator >=(MetadataBallot? left, MetadataBallot? right) => Compare(left, right) >= 0;

    private static int Compare(MetadataBallot? left, MetadataBallot? right) =>
        left is null ? (right is null ? 0 : -1) : left.CompareTo(right);

    public override string ToString() => $"{Term}/{Node}";
}

/// <summary>
/// A node's state in the metadata agreement, saved before it answers (see <see cref="MeshStorage.SaveConsensus"/>):
/// the highest ballot it promised (it accepts no proposal under a lower one), and the last proposal it accepted with
/// its ballot. A new controller asks a majority for these before its first change, and finishes the most advanced
/// accepted proposal: a change a majority accepted is never lost nor replaced by another one of the same version.
/// </summary>
public sealed record MetadataConsensus(MetadataBallot? Promised, MetadataBallot? AcceptedBallot, MeshMetadata? Accepted)
{
    public static MetadataConsensus Empty { get; } = new(null, null, null);
}

/// <summary>
/// Wire format of the agreement's frames (little-endian; a ballot is a flag byte, 0 for none, else 1 + term (int64) +
/// address as in <see cref="WireFormat"/>):
/// <list type="bullet">
/// <item>prepare, controller to peer: request id (uint32), ballot;</item>
/// <item>promise, peer to controller: request id, promised (1 byte, 1 = yes), the peer's promised ballot, its metadata
/// version (int64), its accepted ballot, then if there is one the accepted metadata (the rest of the frame);</item>
/// <item>proposal, controller to peer: request id, ballot, then the metadata (the rest of the frame); its ack is the
/// request id + 1 if accepted, 0 if refused.</item>
/// </list>
/// </summary>
internal static class ConsensusMessages
{
    private const int MaxBallotSize = 1 + sizeof(long) + WireFormat.MaxAddressSize;

    public static byte[] Prepare(uint id, MetadataBallot ballot)
    {
        Span<byte> buffer = stackalloc byte[sizeof(uint) + MaxBallotSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, id);
        var length = sizeof(uint) + WriteBallot(buffer[sizeof(uint)..], ballot);
        return buffer[..length].ToArray();
    }

    public static bool TryParsePrepare(ReadOnlySpan<byte> body, out uint id, [NotNullWhen(true)] out MetadataBallot? ballot)
    {
        ballot = null;
        id = body.Length >= sizeof(uint) ? BinaryPrimitives.ReadUInt32LittleEndian(body) : 0;
        var rest = body.Length >= sizeof(uint) ? body[sizeof(uint)..] : [];
        return TryReadBallot(ref rest, out ballot) && ballot is not null && rest.IsEmpty;
    }

    public static byte[] Promise(uint id, bool promised, MetadataConsensus consensus, long metadataVersion)
    {
        var accepted = consensus.Accepted?.Serialize() ?? [];
        var buffer = new byte[sizeof(uint) + 1 + MaxBallotSize + sizeof(long) + MaxBallotSize + accepted.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, id);
        var length = sizeof(uint);
        buffer[length++] = promised ? (byte)1 : (byte)0;
        length += WriteBallot(buffer.AsSpan(length), consensus.Promised);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(length), metadataVersion);
        length += sizeof(long);
        length += WriteBallot(buffer.AsSpan(length), consensus.Accepted is null ? null : consensus.AcceptedBallot);
        accepted.CopyTo(buffer, length);
        return buffer[..(length + accepted.Length)];
    }

    /// <summary>Parses a promise without its request id (the id is consumed by the waiting request).</summary>
    public static bool TryParsePromise(
        ReadOnlySpan<byte> body, out bool promised, out MetadataConsensus consensus, out long metadataVersion)
    {
        promised = false;
        consensus = MetadataConsensus.Empty;
        metadataVersion = 0;
        if (body.IsEmpty)
        {
            return false;
        }

        promised = body[0] == 1;
        var rest = body[1..];
        if (!TryReadBallot(ref rest, out var promisedBallot) || rest.Length < sizeof(long))
        {
            return false;
        }

        metadataVersion = BinaryPrimitives.ReadInt64LittleEndian(rest);
        rest = rest[sizeof(long)..];
        if (!TryReadBallot(ref rest, out var acceptedBallot))
        {
            return false;
        }

        MeshMetadata? accepted = null;
        if (acceptedBallot is not null ? !MeshMetadata.TryParse(rest, out accepted) : !rest.IsEmpty)
        {
            return false;
        }

        consensus = new MetadataConsensus(promisedBallot, acceptedBallot, accepted);
        return true;
    }

    public static byte[] Proposal(uint id, MetadataBallot ballot, byte[] metadata)
    {
        var buffer = new byte[sizeof(uint) + MaxBallotSize + metadata.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, id);
        var length = sizeof(uint) + WriteBallot(buffer.AsSpan(sizeof(uint)), ballot);
        metadata.CopyTo(buffer, length);
        return buffer[..(length + metadata.Length)];
    }

    public static bool TryParseProposal(
        ReadOnlySpan<byte> body, out uint id, [NotNullWhen(true)] out MetadataBallot? ballot, [NotNullWhen(true)] out MeshMetadata? metadata)
    {
        ballot = null;
        metadata = null;
        id = body.Length >= sizeof(uint) ? BinaryPrimitives.ReadUInt32LittleEndian(body) : 0;
        var rest = body.Length >= sizeof(uint) ? body[sizeof(uint)..] : [];
        return TryReadBallot(ref rest, out ballot) && ballot is not null && MeshMetadata.TryParse(rest, out metadata);
    }

    private static int WriteBallot(Span<byte> buffer, MetadataBallot? ballot)
    {
        if (ballot is null)
        {
            buffer[0] = 0;
            return 1;
        }

        buffer[0] = 1;
        BinaryPrimitives.WriteInt64LittleEndian(buffer[1..], ballot.Term);
        return 1 + sizeof(long) + WireFormat.WriteAddress(buffer[(1 + sizeof(long))..], ballot.Node);
    }

    private static bool TryReadBallot(ref ReadOnlySpan<byte> body, out MetadataBallot? ballot)
    {
        ballot = null;
        if (body.IsEmpty || body[0] > 1)
        {
            return false;
        }

        if (body[0] == 0)
        {
            body = body[1..];
            return true;
        }

        if (body.Length < 1 + sizeof(long))
        {
            return false;
        }

        var term = BinaryPrimitives.ReadInt64LittleEndian(body[1..]);
        var rest = body[(1 + sizeof(long))..];
        if (!WireFormat.TryReadAddress(ref rest, out var node))
        {
            return false;
        }

        body = rest;
        ballot = new MetadataBallot(term, node);
        return true;
    }
}
