namespace Mycelis.Index;

/// <summary>
/// Nodes and blocks ready for reuse, and the ones retired by commits that readers may still see. Used by the single
/// writer only (no locking). A batch retired by the commit of version R holds nodes reachable from views older than
/// R and not from R: it goes back to the pool once every active reader reads version R or later.
/// </summary>
internal sealed class NodePool(int stride)
{
    private readonly Stack<Leaf> leaves = new();
    private readonly Stack<Branch> branches = new();
    private readonly Stack<DocInner> inners = new();
    private readonly Stack<DocChunk> chunks = new();
    private readonly Queue<(long Version, List<object> Nodes)> retired = new();
    private readonly Stack<List<object>> lists = new();

    /// <summary>Nodes and blocks taken from the pool.</summary>
    public long Reused { get; private set; }

    /// <summary>Nodes and blocks allocated because the pool was empty.</summary>
    public long Allocated { get; private set; }

    /// <summary>Nodes and blocks waiting in retired batches.</summary>
    public long Waiting { get; private set; }

    public int Free => leaves.Count + branches.Count + inners.Count + chunks.Count;

    public List<object> RentList() => lists.TryPop(out var list) ? list : [];

    /// <summary>Hands over the nodes a commit of <paramref name="version"/> replaced.</summary>
    public void Retire(long version, List<object> nodes)
    {
        if (nodes.Count == 0)
        {
            lists.Push(nodes);
            return;
        }

        Waiting += nodes.Count;
        retired.Enqueue((version, nodes));
    }

    /// <summary>A transaction abandoned: its retired nodes are still in the published tree.</summary>
    public void Discard(List<object> nodes)
    {
        nodes.Clear();
        lists.Push(nodes);
    }

    /// <summary>Reuses the batches no active reader can see: every reader is at <paramref name="oldestRead"/> or later.</summary>
    public void Reclaim(long oldestRead)
    {
        while (retired.TryPeek(out var batch) && batch.Version <= oldestRead)
        {
            retired.Dequeue();
            Waiting -= batch.Nodes.Count;
            foreach (var node in batch.Nodes)
            {
                Return(node);
            }

            batch.Nodes.Clear();
            lists.Push(batch.Nodes);
        }
    }

    /// <summary>Back to the pool; references are cleared so a pooled node keeps nothing alive.</summary>
    public void Return(object node)
    {
        switch (node)
        {
            case Leaf leaf:
                leaves.Push(leaf);
                break;
            case Branch branch:
                ((Span<Node>)branch.Children).Clear();
                branches.Push(branch);
                break;
            case DocInner inner:
                ((Span<DocBlock?>)inner.Children).Clear();
                inners.Push(inner);
                break;
            case DocChunk chunk:
                chunks.Push(chunk);
                break;
        }
    }

    public Leaf TakeLeaf(long epoch)
    {
        if (!leaves.TryPop(out var leaf))
        {
            Allocated++;
            return new Leaf(epoch);
        }

        Reused++;
        leaf.Epoch = epoch;
        leaf.Count = 0;
        return leaf;
    }

    public Branch TakeBranch(long epoch)
    {
        if (!branches.TryPop(out var branch))
        {
            Allocated++;
            return new Branch(epoch);
        }

        Reused++;
        branch.Epoch = epoch;
        branch.Count = 0;
        return branch;
    }

    public DocInner TakeInner(long epoch)
    {
        if (!inners.TryPop(out var inner))
        {
            Allocated++;
            return new DocInner(epoch);
        }

        Reused++;
        inner.Epoch = epoch;
        return inner;
    }

    public DocChunk TakeChunk(long epoch)
    {
        if (!chunks.TryPop(out var chunk))
        {
            Allocated++;
            return new DocChunk(epoch, stride);
        }

        Reused++;
        chunk.Epoch = epoch;
        return chunk;
    }
}

/// <summary>
/// One slot per reader in progress, holding the version it reads, on its own cache lines. A reader claims a free
/// slot with one compare-and-swap; the writer reads them all to find the oldest version still read.
/// </summary>
internal sealed class ReaderSlots
{
    private const long Free = -1;

    // 128 bytes apart: no false sharing, also with adjacent-line prefetch.
    private const int Spacing = 16;

    private readonly long[] slots;

    public ReaderSlots(int count)
    {
        Count = count;
        slots = new long[count * Spacing];
        for (var i = 0; i < count; i++)
        {
            slots[i * Spacing] = Free;
        }
    }

    public int Count { get; }

    /// <summary>Claims a free slot announcing <paramref name="version"/> (a full fence); spins if all are taken.</summary>
    public int Enter(long version)
    {
        var start = (int)((uint)Environment.CurrentManagedThreadId * 2654435761u % (uint)Count);
        var spin = new SpinWait();
        while (true)
        {
            for (var n = 0; n < Count; n++)
            {
                var slot = start + n < Count ? start + n : start + n - Count;
                ref var value = ref slots[slot * Spacing];
                if (Volatile.Read(ref value) == Free && Interlocked.CompareExchange(ref value, version, Free) == Free)
                {
                    return slot;
                }
            }

            spin.SpinOnce();
        }
    }

    /// <summary>Announces a newer version in a slot already held (a full fence).</summary>
    public void Update(int slot, long version) => Interlocked.Exchange(ref slots[slot * Spacing], version);

    public void Exit(int slot) => Volatile.Write(ref slots[slot * Spacing], Free);

    /// <summary>The oldest version announced, or <see cref="long.MaxValue"/> when no reader is in progress.</summary>
    public long OldestRead()
    {
        // The publication of the last version must be visible to readers before the slots are read (store-load).
        Interlocked.MemoryBarrier();
        var oldest = long.MaxValue;
        for (var i = 0; i < Count; i++)
        {
            var value = Volatile.Read(ref slots[i * Spacing]);
            if (value != Free && value < oldest)
            {
                oldest = value;
            }
        }

        return oldest;
    }
}

/// <summary>
/// A view held by a reader: its nodes are not reused until the lease is disposed. Dispose it exactly once, and do
/// not use the view afterwards (its nodes may then be reused by later commits).
/// </summary>
public readonly struct ReadLease : IDisposable
{
    private readonly ReaderSlots slots;
    private readonly int slot;

    internal ReadLease(ReaderSlots slots, int slot, CollectionView view)
    {
        this.slots = slots;
        this.slot = slot;
        View = view;
    }

    public CollectionView View { get; }

    public void Dispose() => slots?.Exit(slot);
}
