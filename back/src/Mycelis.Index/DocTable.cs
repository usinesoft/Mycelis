using System.Runtime.CompilerServices;

namespace Mycelis.Index;

/// <summary>Where a document's bytes are (memory-mapped segment, offset, length) and the version that wrote it.</summary>
public readonly record struct DocLocation(int Segment, int Offset, int Length, long Version)
{
    /// <summary>A removed document: its number is given to a later new document (see <see cref="DocTableWriter"/>).</summary>
    public bool IsRemoved => Length < 0;
}

/// <summary>A block of the document table, owned by the writer whose epoch it carries (see <see cref="Node"/>).</summary>
internal abstract class DocBlock(long epoch)
{
    /// <summary>Set again when a pooled block is reused.</summary>
    public long Epoch = epoch;

    public abstract DocBlock Clone(long epoch);
}

[InlineArray(DocInner.Size)]
internal struct DocChildren
{
    private DocBlock? element;
}

/// <summary>An inner block: 64 children inline, one object.</summary>
internal sealed class DocInner(long epoch) : DocBlock(epoch)
{
    public const int Shift = 6;
    public const int Size = 1 << Shift;
    public const int Mask = Size - 1;

    public DocChildren Children;

    public override DocBlock Clone(long epoch) => new DocInner(epoch) { Children = Children };

    public DocInner CopyFrom(DocInner source)
    {
        Children = source.Children;
        return this;
    }
}

/// <summary>
/// 32 documents: one long[] with a record per document (its keys, then segment and offset, length, version), so a
/// document is one or two cache lines and the garbage collector sees no references in it.
/// </summary>
internal sealed class DocChunk : DocBlock
{
    public const int Shift = 5;
    public const int Size = 1 << Shift;
    public const int Mask = Size - 1;

    public readonly long[] Records;

    public DocChunk(long epoch, int stride) : base(epoch) => Records = new long[Size * stride];

    private DocChunk(long epoch, long[] records) : base(epoch) => Records = records;

    public override DocBlock Clone(long epoch) => new DocChunk(epoch, (long[])Records.Clone());

    public DocChunk CopyFrom(DocChunk source)
    {
        source.Records.AsSpan().CopyTo(Records);
        return this;
    }
}

/// <summary>
/// An immutable snapshot of the documents, by number (0, 1, 2…): their keys and location. A radix tree (64-way
/// inner blocks over 32-document chunks), so a change copies one chunk and the blocks above it, never the table.
/// </summary>
public sealed class DocTable
{
    internal readonly DocBlock Root;

    /// <summary>Inner levels above the chunks.</summary>
    internal readonly int Height;

    internal DocTable(int keyCount, DocBlock root, int height, int count, int live)
    {
        KeyCount = keyCount;
        Root = root;
        Height = height;
        Count = count;
        Live = live;
    }

    public int KeyCount { get; }

    /// <summary>Longs per record: the keys, then (segment, offset), length, version.</summary>
    internal int Stride => KeyCount + 3;

    /// <summary>Document numbers given out (removed ones included).</summary>
    public int Count { get; }

    /// <summary>Documents not removed.</summary>
    public int Live { get; }

    public static DocTable Empty(int keyCount) => new(keyCount, new DocChunk(0, keyCount + 3), 0, 0, 0);

    public long GetKey(int doc, int keyIndex) => Records(doc, out var at)[at + keyIndex];

    public DocLocation GetLocation(int doc)
    {
        var records = Records(doc, out var at);
        var place = records[at + KeyCount];
        return new DocLocation((int)(place >> 32), (int)place, (int)records[at + KeyCount + 1], records[at + KeyCount + 2]);
    }

    public long Bytes
    {
        get
        {
            long inner = 0, chunks = 0;
            var stack = new Stack<DocBlock>();
            stack.Push(Root);
            while (stack.Count > 0)
            {
                if (stack.Pop() is not DocInner block)
                {
                    chunks++;
                    continue;
                }

                inner++;
                foreach (var child in (ReadOnlySpan<DocBlock?>)block.Children)
                {
                    if (child is not null)
                    {
                        stack.Push(child);
                    }
                }
            }

            const int objectBytes = 16 + 8;
            const int arrayOverhead = 24;
            return (inner * (objectBytes + (8L * DocInner.Size)))
                + (chunks * (objectBytes + 8 + arrayOverhead + (8L * DocChunk.Size * Stride)));
        }
    }

    /// <summary>Bits of a document number below inner level <paramref name="level"/> (1 = just above the chunks).</summary>
    internal static int LevelShift(int level) => DocChunk.Shift + (DocInner.Shift * (level - 1));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long[] Records(int doc, out int at)
    {
        if ((uint)doc >= (uint)Count)
        {
            throw new ArgumentOutOfRangeException(nameof(doc));
        }

        var block = Root;
        for (var level = Height; level > 0; level--)
        {
            block = Unsafe.As<DocInner>(block).Children[(doc >> LevelShift(level)) & DocInner.Mask]!;
        }

        at = (doc & DocChunk.Mask) * Stride;
        return Unsafe.As<DocChunk>(block).Records;
    }
}

/// <summary>
/// Makes the next snapshot of a <see cref="DocTable"/>, copying a chunk and the blocks above it on their first change.
/// With a free list (the numbers of removed documents, owned by the collection), a new document takes a removed one's
/// number: a reader of an older table still sees that table's own record, since the chunk is copied before it changes.
/// The numbers removed by this writer are reused only after its commit.
/// </summary>
public sealed class DocTableWriter
{
    private readonly long epoch;
    private readonly NodePool? pool;
    private readonly List<object>? retired;
    private readonly List<int>? free;
    private readonly List<int> freed = [];
    private int taken;
    private readonly int keyCount;
    private readonly int stride;
    private DocBlock root;
    private int height;
    private int count;
    private int live;
    private bool committed;

    public DocTableWriter(DocTable table)
        : this(table, null, null)
    {
    }

    /// <summary>
    /// With a pool, new blocks come from it, and the published blocks this writer replaces go to
    /// <paramref name="retired"/> (to be reused once no reader can see them).
    /// </summary>
    /// <param name="free">The numbers of removed documents, reusable (last first); updated at <see cref="Commit"/>.</param>
    internal DocTableWriter(DocTable table, NodePool? pool, List<object>? retired, List<int>? free = null)
    {
        this.pool = pool;
        this.retired = retired;
        this.free = free;
        epoch = BTree.NextEpoch();
        keyCount = table.KeyCount;
        stride = table.Stride;
        root = table.Root;
        height = table.Height;
        count = table.Count;
        live = table.Live;
    }

    public int Count => count;

    public int Live => live;

    /// <summary>Blocks copied or created by this writer (cost measure).</summary>
    public long BlocksCopied { get; private set; }

    public long GetKey(int doc, int keyIndex)
    {
        CheckDoc(doc);
        return Chunk(doc, write: false)[((doc & DocChunk.Mask) * stride) + keyIndex];
    }

    public bool IsRemoved(int doc)
    {
        CheckDoc(doc);
        return Chunk(doc, write: false)[((doc & DocChunk.Mask) * stride) + keyCount + 1] < 0;
    }

    public DocLocation GetLocation(int doc)
    {
        CheckDoc(doc);
        var records = Chunk(doc, write: false);
        var at = ((doc & DocChunk.Mask) * stride) + keyCount;
        return new DocLocation((int)(records[at] >> 32), (int)records[at], (int)records[at + 1], records[at + 2]);
    }

    /// <summary>Stores a new document, under a removed document's number if one is free; returns its number.</summary>
    public int Add(ReadOnlySpan<long> keys, DocLocation location)
    {
        ObjectDisposedException.ThrowIf(committed, this);
        int doc;
        if (free is not null && taken < free.Count)
        {
            doc = free[free.Count - 1 - taken];
            taken++;
        }
        else
        {
            doc = count++;
        }

        live++;
        Write(doc, keys, location);
        return doc;
    }

    /// <summary>Replaces the keys and location of a document.</summary>
    public void Set(int doc, ReadOnlySpan<long> keys, DocLocation location)
    {
        CheckDoc(doc);
        Write(doc, keys, location);
    }

    /// <summary>Moves a document's bytes: replaces its location, keys unchanged.</summary>
    public void SetLocation(int doc, DocLocation location)
    {
        ObjectDisposedException.ThrowIf(committed, this);
        CheckDoc(doc);
        ArgumentOutOfRangeException.ThrowIfNegative(location.Length, nameof(location));
        var records = Chunk(doc, write: true);
        var at = ((doc & DocChunk.Mask) * stride) + keyCount;
        if (records[at + 1] < 0)
        {
            throw new InvalidOperationException($"Document {doc} is removed.");
        }

        records[at] = ((long)location.Segment << 32) | (uint)location.Offset;
        records[at + 1] = location.Length;
        records[at + 2] = location.Version;
    }

    /// <summary>Marks a document removed (keys kept).</summary>
    public void Remove(int doc, long version)
    {
        CheckDoc(doc);
        var records = Chunk(doc, write: true);
        var at = ((doc & DocChunk.Mask) * stride) + keyCount;
        if (records[at + 1] >= 0)
        {
            live--;
            freed.Add(doc);
        }

        records[at + 1] = -1;
        records[at + 2] = version;
    }

    public DocTable Commit()
    {
        ObjectDisposedException.ThrowIf(committed, this);
        committed = true;
        if (free is not null)
        {
            free.RemoveRange(free.Count - taken, taken);
            free.AddRange(freed);
        }

        return new DocTable(keyCount, root, height, count, live);
    }

    private void Write(int doc, ReadOnlySpan<long> keys, DocLocation location)
    {
        ObjectDisposedException.ThrowIf(committed, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(keys.Length, keyCount, nameof(keys));
        var records = Chunk(doc, write: true);
        var at = (doc & DocChunk.Mask) * stride;
        keys.CopyTo(records.AsSpan(at, keyCount));
        records[at + keyCount] = ((long)location.Segment << 32) | (uint)location.Offset;
        records[at + keyCount + 1] = location.Length;
        records[at + keyCount + 2] = location.Version;
    }

    /// <summary>The records holding <paramref name="doc"/>; for a write, every block on its path is this writer's.</summary>
    private long[] Chunk(int doc, bool write)
    {
        if (write)
        {
            // Grow: the old root becomes child 0 of a new one.
            while (doc >> DocTable.LevelShift(height + 1) != 0)
            {
                var top = (DocInner)New(chunk: false);
                top.Children[0] = root;
                root = top;
                height++;
            }

            root = Own(root);
        }

        var block = root;
        for (var level = height; level > 0; level--)
        {
            var inner = Unsafe.As<DocInner>(block);
            var i = (doc >> DocTable.LevelShift(level)) & DocInner.Mask;
            var child = inner.Children[i];
            if (write)
            {
                child = child is null ? New(level == 1) : Own(child);
                inner.Children[i] = child;
            }

            block = child!;
        }

        return Unsafe.As<DocChunk>(block).Records;
    }

    private DocBlock Own(DocBlock block)
    {
        if (block.Epoch == epoch)
        {
            return block;
        }

        BlocksCopied++;
        retired?.Add(block);
        if (pool is null)
        {
            return block.Clone(epoch);
        }

        return block is DocChunk chunk
            ? pool.TakeChunk(epoch).CopyFrom(chunk)
            : pool.TakeInner(epoch).CopyFrom(Unsafe.As<DocInner>(block));
    }

    private DocBlock New(bool chunk)
    {
        BlocksCopied++;
        if (pool is null)
        {
            return chunk ? new DocChunk(epoch, stride) : new DocInner(epoch);
        }

        if (!chunk)
        {
            return pool.TakeInner(epoch);
        }

        // A reused chunk holds old records: documents past the count are never read, but start clean.
        var fresh = pool.TakeChunk(epoch);
        Array.Clear(fresh.Records);
        return fresh;
    }

    private void CheckDoc(int doc)
    {
        if ((uint)doc >= (uint)count)
        {
            throw new ArgumentOutOfRangeException(nameof(doc));
        }
    }
}
