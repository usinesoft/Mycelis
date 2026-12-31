using System.Buffers;
using System.Buffers.Binary;

namespace Mycelis.Mesh;

/// <summary>
/// Level-0 wire format: a message is a little-endian uint32 payload size followed by the payload bytes.
/// </summary>
public static class MessageFraming
{
    public const int HeaderSize = sizeof(uint);

    /// <summary>
    /// High bit of the kind byte on frames between nodes: the sender was active when it sent the frame, so the frame
    /// proves it alive like a heartbeat (<see cref="HeartbeatMonitor.OnFrame"/>). Never set on client connections.
    /// </summary>
    internal const byte LiveFlag = 0x80;

    // Below this size header and payload are coalesced into one write (one TCP segment when possible).
    private const int CoalesceThreshold = 64 * 1024;

    public static ValueTask WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        WriteCoreAsync(stream, null, default, payload, cancellationToken);

    /// <summary>Writes a frame whose payload is <paramref name="kind"/> followed by <paramref name="body"/>.</summary>
    internal static ValueTask WriteAsync(Stream stream, MessageKind kind, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) =>
        WriteCoreAsync(stream, (byte)kind, default, body, cancellationToken);

    /// <summary>As <see cref="WriteAsync(Stream, MessageKind, ReadOnlyMemory{byte}, CancellationToken)"/>, with <see cref="LiveFlag"/> if <paramref name="live"/>.</summary>
    internal static ValueTask WriteAsync(Stream stream, MessageKind kind, bool live, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) =>
        WriteCoreAsync(stream, (byte)((byte)kind | (live ? LiveFlag : 0)), default, body, cancellationToken);

    /// <summary>
    /// As <see cref="WriteAsync(Stream, MessageKind, bool, ReadOnlyMemory{byte}, CancellationToken)"/>, with a body
    /// made of <paramref name="prefix"/> (small, such as a request id) then <paramref name="body"/>: one body can go to
    /// several peers, each with its own prefix, without a copy per peer.
    /// </summary>
    internal static ValueTask WriteAsync(
        Stream stream, MessageKind kind, bool live, ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) =>
        WriteCoreAsync(stream, (byte)((byte)kind | (live ? LiveFlag : 0)), prefix, body, cancellationToken);

    /// <summary>
    /// Reads one message. Returns <c>null</c> when the stream ends cleanly on a message boundary.
    /// </summary>
    /// <exception cref="EndOfStreamException">The stream ended in the middle of a message.</exception>
    /// <exception cref="InvalidDataException">The announced size exceeds <paramref name="maxMessageSize"/>.</exception>
    public static async ValueTask<byte[]?> ReadAsync(Stream stream, uint maxMessageSize, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var header = new byte[HeaderSize];
        var read = await stream.ReadAtLeastAsync(header, HeaderSize, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < HeaderSize)
        {
            throw new EndOfStreamException("The stream ended inside a message header.");
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (size > maxMessageSize || size > Array.MaxLength)
        {
            throw new InvalidDataException($"Message size {size} exceeds the limit of {maxMessageSize} bytes.");
        }

        if (size == 0)
        {
            return [];
        }

        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    /// <summary>
    /// As <see cref="ReadAsync"/>, with the header read into <paramref name="header"/> (one per connection, at least
    /// <see cref="HeaderSize"/> bytes) and a large payload in a pooled buffer, which the caller returns.
    /// </summary>
    internal static async ValueTask<RentedFrame?> ReadRentedAsync(Stream stream, byte[] header, uint maxMessageSize, CancellationToken cancellationToken)
    {
        var read = await stream.ReadAtLeastAsync(header.AsMemory(0, HeaderSize), HeaderSize, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < HeaderSize)
        {
            throw new EndOfStreamException("The stream ended inside a message header.");
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (size > maxMessageSize || size > Array.MaxLength)
        {
            throw new InvalidDataException($"Message size {size} exceeds the limit of {maxMessageSize} bytes.");
        }

        var payload = RentedFrame.Allocate((int)size);
        try
        {
            await stream.ReadExactlyAsync(payload.Memory, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            payload.Return();
            throw;
        }

        return payload;
    }

    private static async ValueTask WriteCoreAsync(
        Stream stream, byte? kind, ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        // The header part: size, kind, prefix.
        var headerLength = (kind.HasValue ? HeaderSize + 1 : HeaderSize) + prefix.Length;
        var size = (uint)(body.Length + headerLength - HeaderSize);

        if (body.Length <= CoalesceThreshold)
        {
            var total = headerLength + body.Length;
            var buffer = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                WriteHeader(buffer, size, kind, prefix.Span);
                body.Span.CopyTo(buffer.AsSpan(headerLength));
                await stream.WriteAsync(buffer.AsMemory(0, total), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        else
        {
            var header = new byte[headerLength];
            WriteHeader(header, size, kind, prefix.Span);
            await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void WriteHeader(Span<byte> buffer, uint size, byte? kind, ReadOnlySpan<byte> prefix)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, size);
        var at = HeaderSize;
        if (kind.HasValue)
        {
            buffer[at++] = kind.Value;
        }

        prefix.CopyTo(buffer[at..]);
    }
}

/// <summary>First payload byte of every frame after the handshake.</summary>
internal enum MessageKind : byte
{
    /// <summary>Application payload between nodes (<see cref="MeshNode.SendAsync"/>).</summary>
    Data = 0,

    /// <summary><see cref="HeartbeatMessage"/> between nodes.</summary>
    Heartbeat = 1,

    /// <summary>Client to node, empty body: asks for the node's <see cref="MeshTopologySnapshot"/>.</summary>
    TopologyRequest = 2,

    /// <summary>Node to client: a serialized <see cref="MeshTopologySnapshot"/>.</summary>
    TopologyResponse = 3,

    /// <summary>Client to node: a <see cref="NodeCommand"/> for the node of a given rank.</summary>
    NodeCommandRequest = 4,

    /// <summary>Node to client: the <see cref="NodeCommandResult"/>.</summary>
    NodeCommandResponse = 5,

    /// <summary>Node to peer: a client's command routed to the peer it targets.</summary>
    NodeCommandForward = 6,

    /// <summary>Peer to node: the outcome of a forwarded command.</summary>
    NodeCommandAck = 7,

    /// <summary>Client to node: a <see cref="CollectionChange"/>.</summary>
    CollectionChangeRequest = 8,

    /// <summary>Node to client: the <see cref="CollectionChangeResult"/>.</summary>
    CollectionChangeResponse = 9,

    /// <summary>Node to controller: a client's collection change routed to the controller.</summary>
    CollectionChangeForward = 10,

    /// <summary>Controller to node: the outcome of a forwarded collection change.</summary>
    CollectionChangeAck = 11,

    /// <summary>Client or peer to node, empty body: asks for the node's <see cref="MeshMetadata"/>.</summary>
    MetadataRequest = 12,

    /// <summary>A serialized <see cref="MeshMetadata"/>: the answer to a request, or the controller's push after a change.</summary>
    Metadata = 13,

    /// <summary>Controller to peer: request id (uint32) + its ballot + the proposed <see cref="MeshMetadata"/>, not applied yet.</summary>
    MetadataProposal = 14,

    /// <summary>Peer to controller: request id + 1 if the proposal was accepted, 0 if refused.</summary>
    MetadataProposalAck = 15,

    /// <summary>Peer to peer: request id; asks for the peer's metadata and data status, to read them (not to adopt them).</summary>
    PeerContentRequest = 16,

    /// <summary>Peer to peer: request id + the answering node's <see cref="NodeContent"/> (see <see cref="DataMessages"/>).</summary>
    PeerContentResponse = 17,

    /// <summary>Client to node: put a data item in a collection (see <see cref="DataMessages"/>).</summary>
    DataPutRequest = 18,

    /// <summary>Node to client: the <see cref="DataChangeResult"/> of a put.</summary>
    DataPutResponse = 19,

    /// <summary>Node to the collection's master: request id + a client's put.</summary>
    DataPutForward = 20,

    /// <summary>Master to node: request id + status + version.</summary>
    DataPutAck = 21,

    /// <summary>Master to peers: one applied change, with the version it made.</summary>
    DataReplicate = 22,

    /// <summary>Peer to peer: request id + collection + the requester's version; asks for a full copy of the data.</summary>
    DataSyncRequest = 23,

    /// <summary>Peer to peer: request id + collection + version + every item.</summary>
    DataSnapshot = 24,

    /// <summary>Master to a peer it sees active again: collection + its data version, so a replica that is behind syncs.</summary>
    DataVersionNotice = 25,

    /// <summary>Client to node: a <see cref="DataQuery"/> on a collection (see <see cref="DataMessages"/>).</summary>
    DataQueryRequest = 26,

    /// <summary>Node to client: the <see cref="DataQueryResult"/>, items included, in one frame.</summary>
    DataQueryResponse = 27,

    /// <summary>Node to the collection's master: request id + a client's query.</summary>
    DataQueryForward = 28,

    /// <summary>Master to node: request id + status + version + items.</summary>
    DataQueryAck = 29,

    /// <summary>Replica to master: request id + 1 if it holds the replicated change, 0 if it refused it (it catches up).</summary>
    DataReplicateAck = 30,

    /// <summary>
    /// Client to node: a <see cref="Mesh.ProductRequest"/> (collection, operation, read preference, minimum version,
    /// body), handled by the collection's master, or by this node for a read from a replica.
    /// </summary>
    ProductRequest = 31,

    /// <summary>Node to client: the <see cref="ProductResult"/> (status, version, master, body).</summary>
    ProductResponse = 32,

    /// <summary>Node to the collection's master: request id + a product request.</summary>
    ProductForward = 33,

    /// <summary>Master to node: request id + status + version + body.</summary>
    ProductAck = 34,

    /// <summary>
    /// Node to client, instead of an answer, before it closes the connection: request id 0 + why (UTF-8), such as a
    /// client without TLS on a mesh that uses it.
    /// </summary>
    Refused = 35,

    /// <summary>
    /// Node to client, instead of the answer: the client's token does not allow the request (<see cref="MeshAccess"/>).
    /// Its request id (multiplexed clients), then the reason in UTF-8.
    /// </summary>
    Forbidden = 36,

    /// <summary>Controller to peer, before its first change: request id + its ballot (see <see cref="ConsensusMessages"/>).</summary>
    MetadataPrepare = 37,

    /// <summary>Peer to controller: request id + whether it promised, its promised ballot, metadata version and last accepted proposal.</summary>
    MetadataPromise = 38,
}
