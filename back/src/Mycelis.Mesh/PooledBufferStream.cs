using System.Buffers;

namespace Mycelis.Mesh;

/// <summary>
/// A write-only stream over a buffer rented from <see cref="ArrayPool{T}.Shared"/>, for building messages: it grows
/// by renting a larger buffer and returning the smaller one, so a large message leaves no garbage behind but its final
/// copy (<see cref="ToArray"/>), or none when it is sent from <see cref="WrittenMemory"/> before <see cref="Dispose"/>.
/// A <see cref="MemoryStream"/> leaves every buffer it outgrew, each on the large object heap past 85 KB, where filling
/// the budget triggers full collections.
/// </summary>
internal sealed class PooledBufferStream(int initialCapacity = 256) : Stream
{
    private byte[]? buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
    private int length;

    /// <summary>What was written. Valid until <see cref="Dispose"/>: the buffer then goes back to the pool.</summary>
    public ReadOnlyMemory<byte> WrittenMemory => Buffer.AsMemory(0, length);

    private byte[] Buffer => buffer ?? throw new ObjectDisposedException(nameof(PooledBufferStream));

    /// <summary>A copy of what was written, sized exactly.</summary>
    public byte[] ToArray() => Buffer.AsSpan(0, length).ToArray();

    /// <summary>Room for at least <paramref name="size"/> bytes at the end; <see cref="Advance"/> then counts them as written.</summary>
    public Span<byte> GetSpan(int size)
    {
        Reserve(size);
        return Buffer.AsSpan(length, size);
    }

    public void Advance(int count) => length += count;

    public override void Write(ReadOnlySpan<byte> source)
    {
        source.CopyTo(GetSpan(source.Length));
        length += source.Length;
    }

    public override void Write(byte[] source, int offset, int count) => Write(source.AsSpan(offset, count));

    public override void WriteByte(byte value)
    {
        Reserve(1);
        Buffer[length++] = value;
    }

    private void Reserve(int size)
    {
        var current = Buffer;
        if (current.Length - length >= size)
        {
            return;
        }

        var needed = (long)length + size;
        var grown = ArrayPool<byte>.Shared.Rent((int)Math.Min(Array.MaxLength, Math.Max(needed, current.Length * 2L)));
        current.AsSpan(0, length).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(current);
        buffer = grown;
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref buffer, null) is { } rented)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        base.Dispose(disposing);
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => length;

    public override long Position
    {
        get => length;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
