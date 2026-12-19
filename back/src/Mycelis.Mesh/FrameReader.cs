using System.Buffers.Binary;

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

    /// <summary>The next frame's payload, or null at the end of the stream between frames.</summary>
    /// <exception cref="EndOfStreamException">The stream ended inside a frame.</exception>
    /// <exception cref="InvalidDataException">The frame is larger than <paramref name="maxMessageSize"/>.</exception>
    public async ValueTask<byte[]?> ReadAsync(uint maxMessageSize, CancellationToken cancellationToken = default)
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
        var payload = size == 0 ? [] : new byte[size];
        var copied = Math.Min((int)size, end - start);
        buffer.AsSpan(start, copied).CopyTo(payload);
        start += copied;
        if (copied < payload.Length)
        {
            // Larger than what is buffered: the rest straight into the payload.
            await stream.ReadExactlyAsync(payload.AsMemory(copied), cancellationToken).ConfigureAwait(false);
        }

        return payload;
    }

    /// <summary>
    /// The next frame's payload if it is wholly buffered (it is then consumed), without reading the stream: the requests
    /// that came together are taken together.
    /// </summary>
    /// <exception cref="InvalidDataException">The frame is larger than <paramref name="maxMessageSize"/>.</exception>
    public bool TryReadBuffered(uint maxMessageSize, out byte[] frame)
    {
        frame = [];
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
        frame = buffer.AsSpan(start, (int)size).ToArray();
        start += (int)size;
        return true;
    }

    /// <summary>Makes at least <paramref name="count"/> bytes available; false at the end of the stream with none.</summary>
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
