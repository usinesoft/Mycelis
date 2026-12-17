using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.InteropServices;
using Mycelis.Index;
using Mycelis.Mesh;

namespace Mycelis.Cache;

/// <summary>One entry found by <see cref="MappedValueLog.Open"/>, in log order (a later one replaces an earlier one).</summary>
/// <param name="keys">The item's keys (a put), only valid during the call; empty for a delete.</param>
/// <param name="location">Where the value is (a put).</param>
internal delegate void ReplayEntry(long key0, ReadOnlySpan<long> keys, long version, DocLocation location, bool deleted);

/// <summary>
/// The values of one generation of a <see cref="CacheStore"/> in memory-mapped files, as FrozenCache: only the indexes
/// are in memory, the values stay in the files and the OS pages them in and out. Written through file I/O, read through
/// read-only views (both see the same pages), so a value is a span over the mapped file.
/// <para>
/// Segment files (<c>000000.seg</c>, ...) of <see cref="DefaultSegmentSize"/> (larger for a larger change), created at
/// full size: header (<c>MYCV</c>, format, key count, 0), then blocks. A block = payload length (int32), checksum of the
/// payload (uint64), payload: sequence (int64, one per <see cref="Write"/>), version, base version (int64 each), entry
/// count (int32), final (byte: 0 if more blocks of the same write follow), then the entries: kind (1 put, 2 delete),
/// version (int64), then for a put the keys (int64 each) and the value (int32 length, bytes), for a delete key 0. Each
/// block is followed by an int32 0 (end of the log), overwritten by the next block; -1 instead means "next segment".
/// </para>
/// <para>
/// A write is saved (and flushed to disk, with <c>flushToDisk</c>) before it returns. <see cref="Open"/> replays the
/// writes whose blocks are all whole and checked, and stops at the first that is not (a write cut short by a crash):
/// the log goes on from there, later segments are deleted. Damage elsewhere also ends the log there: what follows is
/// lost, and comes back from the peers.
/// </para>
/// <para>
/// Segments freed by the compaction (<see cref="ValueLog.Free"/>) leave gaps in the numbering: "next segment" leads to
/// the next existing one.
/// </para>
/// </summary>
internal sealed unsafe class MappedValueLog : ValueLog
{
    public const int DefaultSegmentSize = 1 << 28;
    public const string Extension = ".seg";

    private const int HeaderSize = 16;
    private const int Format = 1;
    private const int BlockHeader = 12;
    private const int PayloadHeader = 29;
    private const int MaxBlockPayload = 1 << 26;
    private const byte PutKind = 1;
    private const byte DeleteKind = 2;

    // What a delete counts for in SegmentBytes (its entry is 17 bytes).
    private const int DeleteBytes = 16;

    private readonly string directory;
    private readonly int keyCount;
    private readonly int segmentSize;
    private readonly bool flushToDisk;
    private readonly List<int> numbers = [];
    private Segment?[] segments = [];
    private long[] written = [];
    private int position;
    private long sequence;
    private long bytes;
    private long reserved;

    private MappedValueLog(string directory, int keyCount, int segmentSize, bool flushToDisk)
    {
        this.directory = directory;
        this.keyCount = keyCount;
        this.segmentSize = segmentSize;
        this.flushToDisk = flushToDisk;
    }

    public override long Bytes => bytes;

    public override long Reserved => reserved;

    public override int SegmentSize => segmentSize;

    public override IReadOnlyList<int> Segments => numbers;

    public string Directory => directory;

    public override long SegmentBytes(int segment) => segment < written.Length ? written[segment] : 0;

    /// <summary>An empty log in <paramref name="directory"/>, which must hold no segment.</summary>
    public static MappedValueLog Create(string directory, int keyCount, int segmentSize, bool flushToDisk)
    {
        System.IO.Directory.CreateDirectory(directory);
        return new MappedValueLog(directory, keyCount, segmentSize, flushToDisk);
    }

    /// <summary>
    /// Opens the log in <paramref name="directory"/>: calls <paramref name="replay"/> for every entry of every whole
    /// write, in order, and gives the version and base version of the last one (0 if none).
    /// </summary>
    /// <exception cref="InvalidDataException">The segments were written for another key count, or a checked block is malformed.</exception>
    public static MappedValueLog Open(
        string directory, int keyCount, int segmentSize, bool flushToDisk, ReplayEntry replay, out long version, out long baseVersion)
    {
        System.IO.Directory.CreateDirectory(directory);
        var log = new MappedValueLog(directory, keyCount, segmentSize, flushToDisk);
        version = 0;
        baseVersion = 0;
        try
        {
            log.Replay(replay, ref version, ref baseVersion);
        }
        catch
        {
            log.Dispose();
            throw;
        }

        return log;
    }

    public override DocLocation[] Write(long version, long baseVersion, IReadOnlyList<DataEntry> entries)
    {
        ObjectDisposedException.ThrowIf(segments is null, this);
        var locations = new DocLocation[entries.Count];
        var write = ++sequence;
        var start = 0;
        do
        {
            // One block per write as long as it fits MaxBlockPayload (any change from the network does).
            var end = start;
            long size = PayloadHeader;
            while (end < entries.Count)
            {
                var entrySize = EntrySize(entries[end]);
                if (end > start && size + entrySize > MaxBlockPayload)
                {
                    break;
                }

                size += entrySize;
                end++;
            }

            if (size > int.MaxValue - BlockHeader - HeaderSize - 4)
            {
                throw new IOException("A value is too large for a segment.");
            }

            WriteBlock(write, version, baseVersion, entries, start, end, (int)size, end == entries.Count, locations);
            start = end;
        }
        while (start < entries.Count);

        return locations;
    }

    public override ReadOnlySpan<byte> Read(DocLocation location) =>
        Volatile.Read(ref segments)[location.Segment]!.Span(location.Offset, location.Length);

    public override bool Scan(int segment, ref int position, long budget, List<LogEntry> entries)
    {
        var file = segments[segment] ?? throw new InvalidOperationException($"Segment {segment} is not in use.");
        if (segment == Writing)
        {
            throw new InvalidOperationException("The segment being written can not be scanned.");
        }

        var at = Math.Max(position, HeaderSize);
        var start = at;
        var keys = new long[keyCount];
        List<long> scratch = [];
        long ignored = 0;
        try
        {
            while (at - start < budget)
            {
                // A closed segment ends with "next segment" (-1); 0 or a block that does not fit: its end too.
                var length = at + 4L <= file.Length ? file.ReadInt32(at) : -1;
                if (length <= 0 || at + (long)BlockHeader + length + 4 > file.Length)
                {
                    return true;
                }

                ReadBlock(segment, at + BlockHeader, file.Span(at + BlockHeader, length), keys, entries, scratch, ref ignored);
                scratch.Clear();
                at += BlockHeader + length;
            }

            return false;
        }
        finally
        {
            position = at;
        }
    }

    public override void Free(int segment)
    {
        if (segment == Writing || segment >= segments.Length || segments[segment] is not { } file)
        {
            throw new InvalidOperationException($"Segment {segment} can not be freed.");
        }

        segments[segment] = null;
        numbers.Remove(segment);
        reserved -= file.Length;
        bytes -= written[segment];
        written[segment] = 0;
        file.Dispose();
        File.Delete(PathOf(segment));
    }

    protected override void Dispose(bool disposing)
    {
        var all = Interlocked.Exchange(ref segments, null!);
        if (all is null)
        {
            return;
        }

        foreach (var segment in all)
        {
            segment?.Dispose();
        }
    }

    private int EntrySize(DataEntry entry) =>
        entry.Item is { } item ? 9 + (8 * keyCount) + 4 + item.Value.Length : 9 + 8;

    private void WriteBlock(
        long write, long version, long baseVersion, IReadOnlyList<DataEntry> entries, int start, int end, int payloadSize, bool final, DocLocation[] locations)
    {
        var total = BlockHeader + payloadSize + 4;
        EnsureRoom(total);
        var segment = Writing;
        var buffer = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            var block = buffer.AsSpan(0, total);
            var payload = block.Slice(BlockHeader, payloadSize);
            BinaryPrimitives.WriteInt64LittleEndian(payload, write);
            BinaryPrimitives.WriteInt64LittleEndian(payload[8..], version);
            BinaryPrimitives.WriteInt64LittleEndian(payload[16..], baseVersion);
            BinaryPrimitives.WriteInt32LittleEndian(payload[24..], end - start);
            payload[28] = final ? (byte)1 : (byte)0;
            var p = PayloadHeader;
            long written = 0;
            for (var i = start; i < end; i++)
            {
                var entry = entries[i];
                payload[p] = entry.Item is null ? DeleteKind : PutKind;
                BinaryPrimitives.WriteInt64LittleEndian(payload[(p + 1)..], entry.Version);
                p += 9;
                if (entry.Item is { } item)
                {
                    foreach (var key in item.Indexes)
                    {
                        BinaryPrimitives.WriteInt64LittleEndian(payload[p..], key);
                        p += 8;
                    }

                    BinaryPrimitives.WriteInt32LittleEndian(payload[p..], item.Value.Length);
                    p += 4;
                    item.Value.CopyTo(payload[p..]);
                    locations[i] = new DocLocation(segment, position + BlockHeader + p, item.Value.Length, entry.Version);
                    p += item.Value.Length;
                    written += item.Value.Length;
                }
                else
                {
                    BinaryPrimitives.WriteInt64LittleEndian(payload[p..], long.Parse(entry.Key, CultureInfo.InvariantCulture));
                    p += 8;
                    written += DeleteBytes;
                }
            }

            BinaryPrimitives.WriteInt32LittleEndian(block, payloadSize);
            BinaryPrimitives.WriteUInt64LittleEndian(block[4..], Checksum(payload));
            BinaryPrimitives.WriteInt32LittleEndian(block[(BlockHeader + payloadSize)..], 0);
            segments[segment]!.Write(block, position, flushToDisk);
            position += BlockHeader + payloadSize;
            bytes += written;
            this.written[segment] += written;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Makes room for <paramref name="total"/> bytes at <see cref="position"/>, in a new segment if needed.</summary>
    private void EnsureRoom(int total)
    {
        var last = Writing;
        if (last >= 0 && position + (long)total <= segments[last]!.Length)
        {
            return;
        }

        if (last >= 0)
        {
            // Every block leaves room for its end mark, so the "next segment" mark fits.
            Span<byte> next = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(next, -1);
            segments[last]!.Write(next, position, flushToDisk);
        }

        var number = last + 1;
        var segment = Segment.Create(PathOf(number), Math.Max(segmentSize, HeaderSize + total), keyCount, flushToDisk);
        Add(number, segment);
        position = HeaderSize;
    }

    private void Add(int number, Segment segment)
    {
        var current = segments;
        if (number >= current.Length)
        {
            var grown = new Segment?[Math.Max(4, (number + 1) * 2)];
            current.AsSpan().CopyTo(grown);
            current = grown;
            Array.Resize(ref written, grown.Length);
        }

        current[number] = segment;
        Volatile.Write(ref segments, current);
        numbers.Add(number);
        reserved += segment.Length;
    }

    /// <summary>Drops a segment past the end of the log (at <see cref="Open"/>).</summary>
    private void Drop(int number)
    {
        var segment = segments[number]!;
        segments[number] = null;
        numbers.Remove(number);
        reserved -= segment.Length;
        bytes -= written[number];
        written[number] = 0;
        segment.Dispose();
    }

    private string PathOf(int segment) => Path.Combine(directory, segment.ToString("D6", CultureInfo.InvariantCulture) + Extension);

    private void Replay(ReplayEntry replay, ref long version, ref long baseVersion)
    {
        // The segment files in log order; gaps are segments freed by the compaction.
        var files = System.IO.Directory.EnumerateFiles(directory, "*" + Extension)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Where(name => name.Length == 6 && name.All(char.IsAsciiDigit))
            .Select(name => int.Parse(name, CultureInfo.InvariantCulture))
            .Order()
            .ToList();

        // The entries of a write whose last block is not read yet (their keys one after the other in pendingKeys).
        List<LogEntry> pending = [];
        List<long> pendingKeys = [];
        var pendingBytes = 0L;
        long pendingWrite = 0;
        var pendingStart = (Segment: -1, Position: HeaderSize);
        var keys = new long[keyCount];
        var stop = (Segment: -1, Position: HeaderSize);
        for (var i = 0; i < files.Count; i++)
        {
            var n = files[i];
            var segment = Segment.Open(PathOf(n), keyCount);
            if (segment is null)
            {
                // Created, but its header never reached the disk: the log ends where it said "next segment".
                break;
            }

            Add(n, segment);
            var at = HeaderSize;
            stop = (n, at);
            var next = false;
            while (at + 4L <= segment.Length)
            {
                var length = segment.ReadInt32(at);
                if (length == -1 && i + 1 < files.Count)
                {
                    next = true;
                    break;
                }

                if (length <= 0 || at + (long)BlockHeader + length + 4 > segment.Length)
                {
                    break;
                }

                var payload = segment.Span(at + BlockHeader, length);
                if (Checksum(payload) != segment.ReadUInt64(at + 4))
                {
                    break;
                }

                var write = BinaryPrimitives.ReadInt64LittleEndian(payload);
                if (pending.Count > 0 && write != pendingWrite)
                {
                    // The blocks of a write that never ended (it failed): dropped.
                    pending.Clear();
                    pendingKeys.Clear();
                    pendingBytes = 0;
                }

                if (pending.Count == 0)
                {
                    pendingStart = (n, at);
                }

                pendingWrite = write;
                sequence = Math.Max(sequence, write);
                var final = ReadBlock(n, at + BlockHeader, payload, keys, pending, pendingKeys, ref pendingBytes);
                at += BlockHeader + length;
                stop = (n, at);
                if (final)
                {
                    var allKeys = CollectionsMarshal.AsSpan(pendingKeys);
                    var keyOffset = 0;
                    foreach (var entry in pending)
                    {
                        var entryKeys = entry.Deleted ? [] : allKeys.Slice(keyOffset, keyCount);
                        keyOffset += entry.Deleted ? 0 : keyCount;
                        replay(entry.Key0, entryKeys, entry.Version, entry.Location, entry.Deleted);
                        if (entry.Deleted)
                        {
                            written[pendingStart.Segment] += DeleteBytes;
                            bytes += DeleteBytes;
                        }
                        else
                        {
                            written[entry.Location.Segment] += entry.Location.Length;
                            bytes += entry.Location.Length;
                        }
                    }

                    pending.Clear();
                    pendingKeys.Clear();
                    pendingBytes = 0;
                    version = BinaryPrimitives.ReadInt64LittleEndian(payload[8..]);
                    baseVersion = BinaryPrimitives.ReadInt64LittleEndian(payload[16..]);
                }
            }

            if (!next)
            {
                break;
            }
        }

        if (pending.Count > 0)
        {
            // A write cut short: the log goes on from its first block.
            stop = pendingStart;
        }

        // Drop the segments after the end, and mark the end (over what a cut-short write left).
        while (numbers.Count > 0 && numbers[^1] > stop.Segment)
        {
            Drop(numbers[^1]);
        }

        if (numbers.Count > 0)
        {
            position = stop.Position;
            Span<byte> end = stackalloc byte[4];
            segments[Writing]!.Write(end, position, flushToDisk: true);
        }

        foreach (var n in files.Where(n => n > stop.Segment))
        {
            File.Delete(PathOf(n));
        }
    }

    /// <summary>Reads the entries of a checked block into <paramref name="pending"/>; returns whether it ends its write.</summary>
    private bool ReadBlock(
        int segment,
        int payloadOffset,
        ReadOnlySpan<byte> payload,
        long[] keys,
        List<LogEntry> pending,
        List<long> pendingKeys,
        ref long pendingBytes)
    {
        if (payload.Length < PayloadHeader)
        {
            throw new InvalidDataException($"{directory}: a block is too short.");
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(payload[24..]);
        var final = payload[28] == 1;
        var p = PayloadHeader;
        for (var i = 0; i < count; i++)
        {
            if (p + 9 > payload.Length)
            {
                throw new InvalidDataException($"{directory}: a block is malformed.");
            }

            var kind = payload[p];
            var entryVersion = BinaryPrimitives.ReadInt64LittleEndian(payload[(p + 1)..]);
            p += 9;
            if (kind == PutKind)
            {
                if (p + (8 * keyCount) + 4 > payload.Length)
                {
                    throw new InvalidDataException($"{directory}: a block is malformed.");
                }

                for (var k = 0; k < keyCount; k++)
                {
                    keys[k] = BinaryPrimitives.ReadInt64LittleEndian(payload[(p + (8 * k))..]);
                }

                p += 8 * keyCount;
                var length = BinaryPrimitives.ReadInt32LittleEndian(payload[p..]);
                p += 4;
                if (length < 0 || p + length > payload.Length)
                {
                    throw new InvalidDataException($"{directory}: a block is malformed.");
                }

                pending.Add(new LogEntry(keys[0], entryVersion, new DocLocation(segment, payloadOffset + p, length, entryVersion), false));
                pendingKeys.AddRange(keys);
                pendingBytes += length;
                p += length;
            }
            else if (kind == DeleteKind && p + 8 <= payload.Length)
            {
                pending.Add(new LogEntry(BinaryPrimitives.ReadInt64LittleEndian(payload[p..]), entryVersion, default, true));
                p += 8;
            }
            else
            {
                throw new InvalidDataException($"{directory}: a block is malformed.");
            }
        }

        return final;
    }

    /// <summary>A 64-bit checksum of a block's payload: enough to tell a block cut short or damaged from a whole one.</summary>
    internal static ulong Checksum(ReadOnlySpan<byte> data)
    {
        var hash = 0x9E3779B97F4A7C15UL ^ (ulong)data.Length;
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (var word in words)
        {
            hash = BitOperations.RotateLeft((hash ^ word) * 0xFF51AFD7ED558CCDUL, 31);
        }

        foreach (var b in data[(words.Length * 8)..])
        {
            hash = (hash ^ b) * 0x100000001B3UL;
        }

        return hash ^ (hash >> 33);
    }

    /// <summary>One segment file: written through its handle, read through a read-only view of the whole file.</summary>
    private sealed class Segment : IDisposable
    {
        private readonly FileStream stream;
        private readonly MemoryMappedFile map;
        private readonly MemoryMappedViewAccessor view;
        private readonly byte* pointer;
        private int disposed;

        private Segment(FileStream stream)
        {
            this.stream = stream;
            Length = stream.Length;
            map = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
            try
            {
                view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                byte* start = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
                pointer = start + view.PointerOffset;
            }
            catch
            {
                view?.Dispose();
                map.Dispose();
                throw;
            }
        }

        public long Length { get; }

        public static Segment Create(string path, long size, int keyCount, bool flushToDisk)
        {
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 0);
            try
            {
                stream.SetLength(size);
                Span<byte> header = stackalloc byte[HeaderSize];
                header.Clear();
                "MYCV"u8.CopyTo(header);
                BinaryPrimitives.WriteInt32LittleEndian(header[4..], Format);
                BinaryPrimitives.WriteInt32LittleEndian(header[8..], keyCount);
                RandomAccess.Write(stream.SafeFileHandle, header, 0);
                if (flushToDisk)
                {
                    stream.Flush(flushToDisk: true);
                }

                return new Segment(stream);
            }
            catch
            {
                stream.Dispose();
                File.Delete(path);
                throw;
            }
        }

        /// <summary>Opens a segment; null if its header is missing (created, never written).</summary>
        /// <exception cref="InvalidDataException">Not a segment, or written for another key count.</exception>
        public static Segment? Open(string path, int keyCount)
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 0);
            try
            {
                Span<byte> header = stackalloc byte[HeaderSize];
                if (stream.Length < HeaderSize + 4 || RandomAccess.Read(stream.SafeFileHandle, header, 0) < HeaderSize || header.IndexOfAnyExcept((byte)0) < 0)
                {
                    stream.Dispose();
                    return null;
                }

                if (!header[..4].SequenceEqual("MYCV"u8) || BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != Format)
                {
                    throw new InvalidDataException($"{path} is not a value segment.");
                }

                if (BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != keyCount)
                {
                    throw new InvalidDataException($"{path} holds items of {BinaryPrimitives.ReadInt32LittleEndian(header[8..])} keys, not {keyCount}.");
                }

                return new Segment(stream);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public ReadOnlySpan<byte> Span(int offset, int length) => new(pointer + offset, length);

        public int ReadInt32(int offset) => BinaryPrimitives.ReadInt32LittleEndian(Span(offset, 4));

        public ulong ReadUInt64(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(Span(offset, 8));

        public void Write(ReadOnlySpan<byte> data, long offset, bool flushToDisk)
        {
            RandomAccess.Write(stream.SafeFileHandle, data, offset);
            if (flushToDisk)
            {
                stream.Flush(flushToDisk: true);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            view.SafeMemoryMappedViewHandle.ReleasePointer();
            view.Dispose();
            map.Dispose();
            stream.Dispose();
        }
    }
}
