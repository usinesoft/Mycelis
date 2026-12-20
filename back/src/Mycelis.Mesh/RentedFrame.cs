using System.Buffers;

namespace Mycelis.Mesh;

/// <summary>
/// A received frame's payload. One of <see cref="PoolThreshold"/> bytes or more lives in a buffer rented from
/// <see cref="ArrayPool{T}.Shared"/> (it would otherwise be a new array on the large object heap per frame, whose
/// budget triggers full collections: a client's put batch, a replicated change); smaller ones are plain arrays.
/// The reader of the frame calls <see cref="Return"/> once, when nothing reads it any more: what is kept from it must
/// be copied (the parsers copy everything they keep).
/// </summary>
internal readonly struct RentedFrame
{
    /// <summary>Payloads this large are pooled: from 64 KiB, below the large object heap's 85,000 bytes.</summary>
    public const int PoolThreshold = 64 * 1024;

    private readonly byte[] array;

    private RentedFrame(byte[] array, int length, bool pooled)
    {
        this.array = array;
        Length = length;
        IsPooled = pooled;
    }

    public int Length { get; }

    /// <summary>Whether the buffer goes back to the pool at <see cref="Return"/> (else it is the frame's own array).</summary>
    public bool IsPooled { get; }

    public Span<byte> Span => array.AsSpan(0, Length);

    public Memory<byte> Memory => array.AsMemory(0, Length);

    /// <summary>A buffer for a payload of <paramref name="length"/> bytes: pooled when large.</summary>
    public static RentedFrame Allocate(int length) =>
        length >= PoolThreshold ? new(ArrayPool<byte>.Shared.Rent(length), length, true) : new(length == 0 ? [] : new byte[length], length, false);

    /// <summary>A frame in an array of its own (never pooled).</summary>
    public static RentedFrame Own(byte[] array) => new(array, array.Length, false);

    /// <summary>
    /// The payload as memory a caller may keep: the frame's own array, or a copy of a pooled one (a pooled buffer is
    /// reused after <see cref="Return"/>).
    /// </summary>
    public ReadOnlyMemory<byte> Detach(int start) => IsPooled ? Span[start..].ToArray() : array.AsMemory(start, Length - start);

    /// <summary>Gives a pooled buffer back; call it once, when the frame is no longer read.</summary>
    public void Return()
    {
        if (IsPooled)
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }
}
