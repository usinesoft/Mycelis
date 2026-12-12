using System.Buffers;
using System.Buffers.Binary;

namespace Mycelis.Mesh;

/// <summary>
/// Level-0 wire format: a message is a little-endian uint32 payload size followed by the payload bytes.
/// </summary>
public static class MessageFraming
{
    public const int HeaderSize = sizeof(uint);

    // Below this size header and payload are coalesced into one write (one TCP segment when possible).
    private const int CoalesceThreshold = 64 * 1024;

    public static ValueTask WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        WriteCoreAsync(stream, null, payload, cancellationToken);

    /// <summary>Writes a frame whose payload is <paramref name="kind"/> followed by <paramref name="body"/>.</summary>
    internal static ValueTask WriteAsync(Stream stream, MessageKind kind, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) =>
        WriteCoreAsync(stream, (byte)kind, body, cancellationToken);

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

    private static async ValueTask WriteCoreAsync(Stream stream, byte? kind, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var headerLength = kind.HasValue ? HeaderSize + 1 : HeaderSize;
        var size = (uint)(body.Length + headerLength - HeaderSize);

        if (body.Length <= CoalesceThreshold)
        {
            var total = headerLength + body.Length;
            var buffer = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                WriteHeader(buffer, size, kind);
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
            WriteHeader(header, size, kind);
            await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void WriteHeader(Span<byte> buffer, uint size, byte? kind)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, size);
        if (kind.HasValue)
        {
            buffer[HeaderSize] = kind.Value;
        }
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
}
