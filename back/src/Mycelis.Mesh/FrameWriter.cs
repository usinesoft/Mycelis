using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace Mycelis.Mesh;

/// <summary>
/// Writes the frames of a multiplexed client connection (size, kind, request id, body), from any thread. The caller
/// that finds nothing being written writes its frame at once, followed by every frame queued meanwhile, in as few
/// writes as possible: under load many small frames go out in one system call, and a lone caller waits for nothing.
/// </summary>
internal sealed class FrameWriter(Stream stream, Action<Exception> onFailure)
{
    /// <summary>The request id after the kind byte.</summary>
    public const int IdSize = sizeof(uint);

    /// <summary>Size, kind and request id.</summary>
    public const int HeaderSize = MessageFraming.HeaderSize + 1 + IdSize;

    // Bodies up to this size are copied into the buffer; larger ones are written from where they are.
    private const int CopyLimit = 64 * 1024;

    // A buffer this full is written before more frames are added.
    private const int WriteLimit = 256 * 1024;

    private readonly ConcurrentQueue<Frame> queue = new();
    private byte[] buffer = new byte[16 * 1024];
    private int writing;
    private int held;
    private volatile Exception? failure;

    private readonly record struct Frame(MessageKind Kind, uint Id, ReadOnlyMemory<byte> Body);

    /// <summary>
    /// Queues a frame, and writes it with the others queued if nothing is being written. The body must not change until
    /// the frame is written. Completes once written, or at once if another caller is writing.
    /// </summary>
    /// <exception cref="IOException">The connection failed (then every later frame is refused too).</exception>
    public ValueTask SendAsync(MessageKind kind, uint id, ReadOnlyMemory<byte> body)
    {
        if (failure is { } failed)
        {
            return ValueTask.FromException(new IOException($"The connection failed: {failed.Message}", failed));
        }

        queue.Enqueue(new Frame(kind, id, body));
        return Volatile.Read(ref held) == 0 && Interlocked.CompareExchange(ref writing, 1, 0) == 0 ? DrainAsync() : ValueTask.CompletedTask;
    }

    /// <summary>
    /// Holds the frames sent from now on in the queue until <see cref="ReleaseAsync"/>, which writes them together: a
    /// node holds while it runs the requests that came together, so their answers go out in one write.
    /// </summary>
    public void Hold() => Interlocked.Increment(ref held);

    /// <summary>Ends a <see cref="Hold"/> and writes what was queued meanwhile (unless a write is under way, which takes it).</summary>
    public ValueTask ReleaseAsync() =>
        Interlocked.Decrement(ref held) == 0 && !queue.IsEmpty && Interlocked.CompareExchange(ref writing, 1, 0) == 0
            ? DrainAsync()
            : ValueTask.CompletedTask;

    private async ValueTask DrainAsync()
    {
        try
        {
            while (true)
            {
                var length = 0;
                while (length < WriteLimit && queue.TryDequeue(out var frame))
                {
                    if (frame.Body.Length > CopyLimit)
                    {
                        if (length > 0)
                        {
                            await stream.WriteAsync(buffer.AsMemory(0, length)).ConfigureAwait(false);
                            length = 0;
                        }

                        WriteHeader(buffer, frame);
                        await stream.WriteAsync(buffer.AsMemory(0, HeaderSize)).ConfigureAwait(false);
                        await stream.WriteAsync(frame.Body).ConfigureAwait(false);
                        continue;
                    }

                    var end = length + HeaderSize + frame.Body.Length;
                    if (end > buffer.Length)
                    {
                        Array.Resize(ref buffer, Math.Max(end, buffer.Length * 2));
                    }

                    WriteHeader(buffer.AsSpan(length), frame);
                    frame.Body.Span.CopyTo(buffer.AsSpan(length + HeaderSize));
                    length = end;
                }

                if (length > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, length)).ConfigureAwait(false);
                    continue;
                }

                // Nothing left: let the next caller write, unless a frame came in after the queue was found empty
                // and its caller saw this one still writing (a frame queued under a hold waits for the release).
                Volatile.Write(ref writing, 0);
                if (queue.IsEmpty || Volatile.Read(ref held) > 0 || Interlocked.CompareExchange(ref writing, 1, 0) != 0)
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            // Writing stays taken: nothing more goes out on this connection.
            failure = ex;
            queue.Clear();
            onFailure(ex);
            throw new IOException($"The connection failed: {ex.Message}", ex);
        }
    }

    private static void WriteHeader(Span<byte> destination, Frame frame)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)(1 + IdSize + frame.Body.Length));
        destination[MessageFraming.HeaderSize] = (byte)frame.Kind;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[(MessageFraming.HeaderSize + 1)..], frame.Id);
    }
}
