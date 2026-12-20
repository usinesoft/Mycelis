using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Mycelis.Mesh;

/// <summary>
/// Reads size-prefixed frames through its own buffer: many small frames come in one system call, and
/// <see cref="TryReadBuffered"/> takes the frames already here without reading, so a node runs the requests that came
/// together as one batch.
/// </summary>
internal sealed class FrameReader(Stream stream, int bufferSize = 64 * 1024)
{
    private readonly byte[] buffer = new byte[bufferSize];
    private int start;
    private int end;

    /// <summary>
    /// The next frame's payload, or null at the end of the stream between frames. A large one is in a pooled buffer:
    /// the caller returns it (<see cref="RentedFrame.Return"/>).
    /// </summary>
    /// <exception cref="EndOfStreamException">The stream ended inside a frame.</exception>
    /// <exception cref="InvalidDataException">The frame is larger than <paramref name="maxMessageSize"/>.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<RentedFrame?> ReadAsync(uint maxMessageSize, CancellationToken cancellationToken = default)
    {
        if (!await FillAsync(MessageFraming.HeaderSize, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(start));
        if (size > maxMessageSize || size > Array.MaxLength)
        {
            throw new InvalidDataException($"Message size {size} exceeds the limit of {maxMessageSize} bytes.");
        }

        start += MessageFraming.HeaderSize;
        var payload = RentedFrame.Allocate((int)size);
        try
        {
            var copied = Math.Min((int)size, end - start);
            buffer.AsSpan(start, copied).CopyTo(payload.Span);
            start += copied;
            if (copied < payload.Length)
            {
                // Larger than what is buffered: the rest straight into the payload.
                await stream.ReadExactlyAsync(payload.Memory[copied..], cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            payload.Return();
            throw;
        }

        return payload;
    }

    /// <summary>
    /// The next frame of a multiplexed connection, split: its kind byte, its request id, and the rest of the payload in an
    /// array of its own (one copy, where <see cref="ReadAsync"/> and a slice make two); null at the end of the stream
    /// between frames.
    /// </summary>
    /// <exception cref="EndOfStreamException">The stream ended inside a frame.</exception>
    /// <exception cref="InvalidDataException">The frame is larger than <paramref name="maxMessageSize"/>, or has no request id.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<(byte Kind, uint Id, byte[] Body)?> ReadTaggedAsync(uint maxMessageSize, CancellationToken cancellationToken = default)
    {
        const int tag = 1 + sizeof(uint);
        if (!await FillAsync(MessageFraming.HeaderSize, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(start));
        if (size > maxMessageSize || size > Array.MaxLength)
        {
            throw new InvalidDataException($"Message size {size} exceeds the limit of {maxMessageSize} bytes.");
        }

        if (size < tag)
        {
            throw new InvalidDataException("A frame without a request id.");
        }

        if (!await FillAsync(MessageFraming.HeaderSize + tag, cancellationToken).ConfigureAwait(false))
        {
            throw new EndOfStreamException("The stream ended inside a message.");
        }

        start += MessageFraming.HeaderSize;
        var kind = buffer[start];
        var id = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(start + 1));
        start += tag;
        var body = size == tag ? [] : new byte[size - tag];
        var copied = Math.Min(body.Length, end - start);
        buffer.AsSpan(start, copied).CopyTo(body);
        start += copied;
        if (copied < body.Length)
        {
            await stream.ReadExactlyAsync(body.AsMemory(copied), cancellationToken).ConfigureAwait(false);
        }

        return (kind, id, body);
    }

    /// <summary>
    /// The next frame's payload if it is wholly buffered (it is then consumed), without reading the stream: the requests
    /// that came together are taken together.
    /// </summary>
    /// <exception cref="InvalidDataException">The frame is larger than <paramref name="maxMessageSize"/>.</exception>
    public bool TryReadBuffered(uint maxMessageSize, out RentedFrame frame)
    {
        frame = default;
        if (end - start < MessageFraming.HeaderSize)
        {
            return false;
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(start));
        if (size > maxMessageSize || size > Array.MaxLength)
        {
            throw new InvalidDataException($"Message size {size} exceeds the limit of {maxMessageSize} bytes.");
        }

        if (end - start - MessageFraming.HeaderSize < size)
        {
            return false;
        }

        start += MessageFraming.HeaderSize;
        frame = RentedFrame.Own(buffer.AsSpan(start, (int)size).ToArray()); // Buffered, so under the buffer's 64 KiB: never pooled.
        start += (int)size;
        return true;
    }

    /// <summary>
    /// The next frame of a multiplexed connection, split as <see cref="ReadTaggedAsync"/> does, if it is wholly buffered
    /// (it is then consumed), without reading the stream.
    /// </summary>
    /// <exception cref="InvalidDataException">The frame is larger than <paramref name="maxMessageSize"/>, or has no request id.</exception>
    public bool TryReadTaggedBuffered(uint maxMessageSize, out (byte Kind, uint Id, byte[] Body) frame)
    {
        const int tag = 1 + sizeof(uint);
        frame = default;
        if (end - start < MessageFraming.HeaderSize)
        {
            return false;
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(start));
        if (size > maxMessageSize || size > Array.MaxLength)
        {
            throw new InvalidDataException($"Message size {size} exceeds the limit of {maxMessageSize} bytes.");
        }

        if (size < tag)
        {
            throw new InvalidDataException("A frame without a request id.");
        }

        if (end - start - MessageFraming.HeaderSize < size)
        {
            return false;
        }

        start += MessageFraming.HeaderSize;
        frame = (buffer[start], BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(start + 1)), buffer.AsSpan(start + tag, (int)size - tag).ToArray());
        start += (int)size;
        return true;
    }

    /// <summary>Makes at least <paramref name="count"/> bytes available; false at the end of the stream with none.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> FillAsync(int count, CancellationToken cancellationToken)
    {
        if (end - start >= count)
        {
            return true;
        }

        if (start > 0)
        {
            buffer.AsSpan(start, end - start).CopyTo(buffer);
            end -= start;
            start = 0;
        }

        while (end < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(end), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return end == 0 ? false : throw new EndOfStreamException("The stream ended inside a message header.");
            }

            end += read;
        }

        return true;
    }
}
