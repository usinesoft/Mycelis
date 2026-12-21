using System.Runtime.CompilerServices;

namespace Mycelis.Index;

/// <summary>
/// A node of a <see cref="BTree"/>, one object with its arrays inline (one memory block, no pointer to follow inside a
/// node). A node belongs to the writer whose epoch it carries: that writer changes it in place, any other one copies
/// it first. Published nodes carry an older epoch, so they never change again.
/// </summary>
internal abstract class Node(long epoch)
{
    /// <summary>Largest capacity; slots have one more for an insert before a split.</summary>
    public const int MaxCapacity = 64;

    public const int Slots = MaxCapacity + 1;

    /// <summary>The writer that owns the node; set again when a pooled node is reused.</summary>
    public long Epoch = epoch;

    /// <summary>Entries in a leaf, children in a branch.</summary>
    public int Count;

    public abstract Node Clone(long epoch);
}

[InlineArray(Node.Slots)]
internal struct KeySlots
{
    private long element;
}

[InlineArray(Node.Slots)]
internal struct DocSlots
{
    private int element;
}

[InlineArray(Node.Slots)]
internal struct ChildSlots
{
    private Node element;
}

/// <summary>A leaf: entries (key, doc) in ascending order.</summary>
internal sealed class Leaf(long epoch) : Node(epoch)
{
    public KeySlots Keys;
    public DocSlots Docs;

    /// <summary>The first position whose entry is at least (key, doc), or <see cref="Node.Count"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int LowerBound(long key, int doc)
    {
        ReadOnlySpan<long> keys = Keys;
        int lo = 0, hi = Count;
        while (lo < hi)
        {
            var mid = (int)((uint)(lo + hi) >> 1);
            var k = keys[mid];
            if (k < key || (k == key && Docs[mid] < doc))
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    public override Node Clone(long epoch) => new Leaf(epoch).CopyFrom(this);

    public Leaf CopyFrom(Leaf source)
    {
        Count = source.Count;
        Keys = source.Keys;
        Docs = source.Docs;
        return this;
    }
}

/// <summary>
/// A branch: <see cref="Node.Count"/> children and Count - 1 separators. Separator i is a lower bound of every entry
/// of child i + 1, and above every entry of child i.
/// </summary>
internal sealed class Branch(long epoch) : Node(epoch)
{
    public KeySlots Keys;
    public DocSlots Docs;
    public ChildSlots Children;

    /// <summary>The child whose range holds (key, doc): the number of separators at most (key, doc).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ChildIndex(long key, int doc)
    {
        ReadOnlySpan<long> keys = Keys;
        int lo = 0, hi = Count - 1;
        while (lo < hi)
        {
            var mid = (int)((uint)(lo + hi) >> 1);
            var k = keys[mid];
            if (k < key || (k == key && Docs[mid] <= doc))
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    public override Node Clone(long epoch) => new Branch(epoch).CopyFrom(this);

    public Branch CopyFrom(Branch source)
    {
        Count = source.Count;
        Keys = source.Keys;
        Docs = source.Docs;
        Children = source.Children;
        return this;
    }
}

/// <summary>Receives entries in order; returns false to stop.</summary>
internal interface IEntryVisitor
{
    bool Visit(long key, int doc);
}

/// <summary>
/// An immutable snapshot of a B+tree of (key, doc) entries, ordered by key then doc. A key may hold many docs (a
/// secondary index) and an entry is there at most once. Readers need no lock: a snapshot never changes. A
/// <see cref="BTreeWriter"/> makes the next snapshot, copying only the nodes it changes.
/// </summary>
public sealed class BTree
{
    private static long lastEpoch;

    internal readonly Node Root;

    internal BTree(Node root, long count, int capacity)
    {
        Root = root;
        Count = count;
        Capacity = capacity;
    }

    /// <summary>Entries in the tree.</summary>
    public long Count { get; }

    /// <summary>Most entries in a leaf, most children in a branch.</summary>
    public int Capacity { get; }

    public static BTree Empty(int capacity = Node.MaxCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 4);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacity, Node.MaxCapacity);
        return new BTree(new Leaf(0), 0, capacity);
    }

    /// <summary>A new epoch for a writer: nodes it creates carry it, so it alone changes them in place.</summary>
    internal static long NextEpoch() => Interlocked.Increment(ref lastEpoch);

    /// <summary>
    /// Builds a tree bottom-up from entries already sorted by key then doc, without duplicates (checked). Nodes are
    /// filled to <paramref name="fill"/> of the capacity, so later inserts do not split at once.
    /// </summary>
    public static BTree Build(ReadOnlySpan<long> keys, ReadOnlySpan<int> docs, int capacity = Node.MaxCapacity, double fill = 0.9)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 4);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacity, Node.MaxCapacity);
        ArgumentOutOfRangeException.ThrowIfNotEqual(docs.Length, keys.Length, nameof(docs));
        if (fill is <= 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(fill));
        }

        var n = keys.Length;
        if (n == 0)
        {
            return Empty(capacity);
        }

        for (var i = 1; i < n; i++)
        {
            if (keys[i - 1] > keys[i] || (keys[i - 1] == keys[i] && docs[i - 1] >= docs[i]))
            {
                throw new ArgumentException($"Entries are not strictly ascending at position {i}.", nameof(keys));
            }
        }

        var perNode = Math.Max(2, (int)(capacity * fill));

        // Leaves, sizes spread evenly so the last one is not nearly empty.
        var count = (n + perNode - 1) / perNode;
        var level = new Node[count];
        var minKeys = new long[count];
        var minDocs = new int[count];
        int start = 0, size = n / count, extra = n % count;
        for (var i = 0; i < count; i++)
        {
            var length = size + (i < extra ? 1 : 0);
            var leaf = new Leaf(0) { Count = length };
            keys.Slice(start, length).CopyTo((Span<long>)leaf.Keys);
            docs.Slice(start, length).CopyTo((Span<int>)leaf.Docs);
            level[i] = leaf;
            minKeys[i] = keys[start];
            minDocs[i] = docs[start];
            start += length;
        }

        while (level.Length > 1)
        {
            var parents = (level.Length + perNode - 1) / perNode;
            var next = new Node[parents];
            var nextMinKeys = new long[parents];
            var nextMinDocs = new int[parents];
            start = 0;
            size = level.Length / parents;
            extra = level.Length % parents;
            for (var i = 0; i < parents; i++)
            {
                var length = size + (i < extra ? 1 : 0);
                var branch = new Branch(0) { Count = length };
                for (var c = 0; c < length; c++)
                {
                    branch.Children[c] = level[start + c];
                    if (c > 0)
                    {
                        branch.Keys[c - 1] = minKeys[start + c];
                        branch.Docs[c - 1] = minDocs[start + c];
                    }
                }

                next[i] = branch;
                nextMinKeys[i] = minKeys[start];
                nextMinDocs[i] = minDocs[start];
                start += length;
            }

            level = next;
            minKeys = nextMinKeys;
            minDocs = nextMinDocs;
        }

        return new BTree(level[0], n, capacity);
    }

    public bool Contains(long key, int doc) => Contains(Root, key, doc);

    /// <summary>The smallest doc under <paramref name="key"/> (the only one in a unique index).</summary>
    public bool TryGetFirst(long key, out int doc) => TryGetFirst(Root, key, out doc);

    /// <summary>Adds the docs under <paramref name="key"/> to <paramref name="docs"/>, in ascending order; returns how many.</summary>
    public int Find(long key, List<int> docs) => Range(Root, key, key, docs);

    /// <summary>Adds the docs whose key is in [<paramref name="from"/>, <paramref name="to"/>], by key then doc; returns how many.</summary>
    public int Range(long from, long to, List<int> docs) => Range(Root, from, to, docs);

    /// <summary>
    /// Adds the docs whose key is in [<paramref name="from"/>, <paramref name="to"/>] and that <paramref name="accept"/>
    /// takes (all when null), by key then doc, stopping once <paramref name="limit"/> were added (0 = no limit); returns how many.
    /// </summary>
    public int Range(long from, long to, List<int> docs, Func<int, bool>? accept, int limit)
    {
        ArgumentNullException.ThrowIfNull(docs);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        var visitor = new FilterVisitor { Docs = docs, Accept = accept, Limit = limit };
        Walk(Root, from, int.MinValue, to, int.MaxValue, ref visitor);
        return visitor.Found;
    }

    /// <summary>
    /// Visits the entries whose key is in [<paramref name="from"/>, <paramref name="to"/>], by key then doc, until
    /// <paramref name="visit"/> returns false.
    /// </summary>
    public void Walk(long from, long to, Func<long, int, bool> visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        var visitor = new DelegateVisitor { Visit = visit };
        Walk(Root, from, int.MinValue, to, int.MaxValue, ref visitor);
    }

    /// <summary>How many entries have a key in [<paramref name="from"/>, <paramref name="to"/>], counting no further than <paramref name="cap"/>.</summary>
    public long CountRange(long from, long to, long cap)
    {
        var visitor = new CountVisitor { Cap = cap };
        if (cap > 0)
        {
            Walk(Root, from, int.MinValue, to, int.MaxValue, ref visitor);
        }

        return visitor.Found;
    }

    /// <summary>Every entry in order (tests, small trees).</summary>
    public IEnumerable<(long Key, int Doc)> Entries()
    {
        var stack = new Stack<(Node Node, int Next)>();
        stack.Push((Root, 0));
        while (stack.Count > 0)
        {
            var (node, next) = stack.Pop();
            if (node is Leaf leaf)
            {
                for (var i = 0; i < leaf.Count; i++)
                {
                    yield return (leaf.Keys[i], leaf.Docs[i]);
                }
            }
            else if (next < node.Count)
            {
                stack.Push((node, next + 1));
                stack.Push((((Branch)node).Children[next], 0));
            }
        }
    }

    public BTreeStats GetStats() => BTreeStats.Of(Root, Capacity);

    internal static bool Contains(Node node, long key, int doc)
    {
        while (node is Branch branch)
        {
            node = branch.Children[branch.ChildIndex(key, doc)];
        }

        var leaf = (Leaf)node;
        var i = leaf.LowerBound(key, doc);
        return i < leaf.Count && leaf.Keys[i] == key && leaf.Docs[i] == doc;
    }

    internal static bool TryGetFirst(Node node, long key, out int doc)
    {
        var visitor = new FirstVisitor { Doc = -1 };
        Walk(node, key, int.MinValue, key, int.MaxValue, ref visitor);
        doc = visitor.Doc;
        return doc >= 0;
    }

    internal static int Range(Node node, long from, long to, List<int> docs)
    {
        var visitor = new ListVisitor { Docs = docs };
        Walk(node, from, int.MinValue, to, int.MaxValue, ref visitor);
        return visitor.Found;
    }

    /// <summary>
    /// Visits the entries in [(fromKey, fromDoc), (toKey, toDoc)] in order. Separators are lower bounds, not exact
    /// minimums (a delete does not update them), so the range may start in one child and continue in the next ones.
    /// </summary>
    internal static bool Walk<T>(Node node, long fromKey, int fromDoc, long toKey, int toDoc, ref T visitor)
        where T : struct, IEntryVisitor
    {
        if (node is Leaf leaf)
        {
            ReadOnlySpan<long> keys = leaf.Keys;
            ReadOnlySpan<int> docs = leaf.Docs;
            for (var i = leaf.LowerBound(fromKey, fromDoc); i < leaf.Count; i++)
            {
                var k = keys[i];
                if (k > toKey || (k == toKey && docs[i] > toDoc))
                {
                    return false;
                }

                if (!visitor.Visit(k, docs[i]))
                {
                    return false;
                }
            }

            return true;
        }

        var branch = (Branch)node;
        var first = branch.ChildIndex(fromKey, fromDoc);
        var last = branch.ChildIndex(toKey, toDoc);
        for (var c = first; c <= last; c++)
        {
            if (!Walk(branch.Children[c], fromKey, fromDoc, toKey, toDoc, ref visitor))
            {
                // Stopped by the visitor or past the range: later children can only hold larger entries.
                return false;
            }
        }

        return true;
    }

    private struct FirstVisitor : IEntryVisitor
    {
        public int Doc;

        public bool Visit(long key, int doc)
        {
            Doc = doc;
            return false;
        }
    }

    private struct DelegateVisitor : IEntryVisitor
    {
        public Func<long, int, bool> Visit;

        readonly bool IEntryVisitor.Visit(long key, int doc) => Visit(key, doc);
    }

    private struct CountVisitor : IEntryVisitor
    {
        public long Cap;
        public long Found;

        public bool Visit(long key, int doc) => ++Found < Cap;
    }

    private struct FilterVisitor : IEntryVisitor
    {
        public List<int> Docs;
        public Func<int, bool>? Accept;
        public int Limit;
        public int Found;

        public bool Visit(long key, int doc)
        {
            if (Accept is null || Accept(doc))
            {
                Docs.Add(doc);
                Found++;
            }

            return Limit == 0 || Found < Limit;
        }
    }

    private struct ListVisitor : IEntryVisitor
    {
        public List<int> Docs;
        public int Found;

        public bool Visit(long key, int doc)
        {
            Docs.Add(doc);
            Found++;
            return true;
        }
    }
}

/// <summary>
/// Makes the next snapshot of a <see cref="BTree"/>. The first change of a node copies it (with the path to the
/// root); later changes in the same writer change that copy in place, since nobody else can see it before
/// <see cref="Commit"/>. One writer per tree at a time; a writer is used once.
/// </summary>
/// <remarks>
/// With a <see cref="NodePool"/>, copies come from the pool, and every published node the writer replaces or drops
/// goes to <c>retired</c>: the pool takes it back once no reader can still see it. Nodes the writer created and
/// dropped itself, never published, go back to the pool at once.
/// </remarks>
public sealed class BTreeWriter
{
    private readonly long epoch;
    private readonly int capacity;
    private readonly NodePool? pool;
    private readonly List<object>? retired;
    private Node root;
    private long count;
    private bool committed;

    public BTreeWriter(BTree tree)
        : this(tree, null, null)
    {
    }

    internal BTreeWriter(BTree tree, NodePool? pool, List<object>? retired)
    {
        epoch = BTree.NextEpoch();
        capacity = tree.Capacity;
        root = tree.Root;
        count = tree.Count;
        this.pool = pool;
        this.retired = retired;
    }

    public long Count => count;

    /// <summary>Nodes copied or created by this writer (cost measure).</summary>
    public long NodesCopied { get; private set; }

    public bool Contains(long key, int doc) => BTree.Contains(root, key, doc);

    public bool TryGetFirst(long key, out int doc) => BTree.TryGetFirst(root, key, out doc);

    public int Find(long key, List<int> docs) => BTree.Range(root, key, key, docs);

    /// <summary>Adds the entry; false if it was there already (nothing copied).</summary>
    public bool Insert(long key, int doc)
    {
        ThrowIfCommitted();
        var updated = Insert(root, key, doc, out var right, out var splitKey, out var splitDoc);
        if (updated is null)
        {
            return false;
        }

        if (right is not null)
        {
            var top = NewBranch();
            top.Count = 2;
            top.Children[0] = updated;
            top.Children[1] = right;
            top.Keys[0] = splitKey;
            top.Docs[0] = splitDoc;
            updated = top;
        }

        root = updated;
        count++;
        return true;
    }

    /// <summary>Removes the entry; false if it was not there (nothing copied).</summary>
    public bool Delete(long key, int doc)
    {
        ThrowIfCommitted();
        var updated = Delete(root, key, doc);
        if (updated is null)
        {
            return false;
        }

        while (updated is Branch { Count: 1 } single)
        {
            updated = single.Children[0];
            Drop(single);
        }

        if (updated is Branch { Count: 0 } empty)
        {
            Drop(empty);
            updated = NewLeaf();
        }

        root = updated;
        count--;
        return true;
    }

    /// <summary>The new snapshot. The writer can not be used afterwards: its nodes are now published.</summary>
    public BTree Commit()
    {
        ThrowIfCommitted();
        committed = true;
        return new BTree(root, count, capacity);
    }

    private void ThrowIfCommitted() => ObjectDisposedException.ThrowIf(committed, this);

    /// <summary>Copies count slots (source and destination may be the same node and overlap).</summary>
    private static void Copy<T>(Span<T> source, int sourceIndex, Span<T> destination, int destinationIndex, int count) =>
        source.Slice(sourceIndex, count).CopyTo(destination[destinationIndex..]);

    private Leaf NewLeaf()
    {
        NodesCopied++;
        return pool?.TakeLeaf(epoch) ?? new Leaf(epoch);
    }

    private Branch NewBranch()
    {
        NodesCopied++;
        return pool?.TakeBranch(epoch) ?? new Branch(epoch);
    }

    private T Mutable<T>(T node) where T : Node
    {
        if (node.Epoch == epoch)
        {
            return node;
        }

        NodesCopied++;
        retired?.Add(node);
        if (pool is null)
        {
            return (T)node.Clone(epoch);
        }

        return node is Leaf leaf
            ? (T)(Node)pool.TakeLeaf(epoch).CopyFrom(leaf)
            : (T)(Node)pool.TakeBranch(epoch).CopyFrom(Unsafe.As<Branch>(node));
    }

    /// <summary>A node no longer in the tree: back to the pool if only this writer ever saw it, else retired.</summary>
    private void Drop(Node node)
    {
        if (node.Epoch == epoch)
        {
            pool?.Return(node);
        }
        else
        {
            retired?.Add(node);
        }
    }

    private Node? Insert(Node node, long key, int doc, out Node? right, out long splitKey, out int splitDoc)
    {
        right = null;
        splitKey = 0;
        splitDoc = 0;

        if (node is Leaf leaf)
        {
            var i = leaf.LowerBound(key, doc);
            if (i < leaf.Count && leaf.Keys[i] == key && leaf.Docs[i] == doc)
            {
                return null;
            }

            var m = Mutable(leaf);
            var tail = m.Count - i;
            Copy<long>(m.Keys, i, m.Keys, i + 1, tail);
            Copy<int>(m.Docs, i, m.Docs, i + 1, tail);
            m.Keys[i] = key;
            m.Docs[i] = doc;
            m.Count++;

            if (m.Count > capacity)
            {
                var r = NewLeaf();
                var left = m.Count / 2;
                r.Count = m.Count - left;
                Copy<long>(m.Keys, left, r.Keys, 0, r.Count);
                Copy<int>(m.Docs, left, r.Docs, 0, r.Count);
                m.Count = left;
                right = r;
                splitKey = r.Keys[0];
                splitDoc = r.Docs[0];
            }

            return m;
        }

        var branch = (Branch)node;
        var c = branch.ChildIndex(key, doc);
        var child = Insert(branch.Children[c], key, doc, out var childRight, out var childKey, out var childDoc);
        if (child is null)
        {
            return null;
        }

        var mb = Mutable(branch);
        mb.Children[c] = child;
        if (childRight is null)
        {
            return mb;
        }

        // The new child goes at c + 1, its separator at c.
        var separators = mb.Count - 1;
        Copy<long>(mb.Keys, c, mb.Keys, c + 1, separators - c);
        Copy<int>(mb.Docs, c, mb.Docs, c + 1, separators - c);
        mb.Keys[c] = childKey;
        mb.Docs[c] = childDoc;
        Copy<Node>(mb.Children, c + 1, mb.Children, c + 2, mb.Count - c - 1);
        mb.Children[c + 1] = childRight;
        mb.Count++;

        if (mb.Count > capacity)
        {
            var rb = NewBranch();
            var leftChildren = mb.Count / 2;
            rb.Count = mb.Count - leftChildren;
            splitKey = mb.Keys[leftChildren - 1];
            splitDoc = mb.Docs[leftChildren - 1];
            Copy<long>(mb.Keys, leftChildren, rb.Keys, 0, rb.Count - 1);
            Copy<int>(mb.Docs, leftChildren, rb.Docs, 0, rb.Count - 1);
            Copy<Node>(mb.Children, leftChildren, rb.Children, 0, rb.Count);
            ((Span<Node>)mb.Children).Slice(leftChildren, rb.Count).Clear();
            mb.Count = leftChildren;
            right = rb;
        }

        return mb;
    }

    private Node? Delete(Node node, long key, int doc)
    {
        if (node is Leaf leaf)
        {
            var i = leaf.LowerBound(key, doc);
            if (i >= leaf.Count || leaf.Keys[i] != key || leaf.Docs[i] != doc)
            {
                return null;
            }

            var m = Mutable(leaf);
            var tail = m.Count - i - 1;
            Copy<long>(m.Keys, i + 1, m.Keys, i, tail);
            Copy<int>(m.Docs, i + 1, m.Docs, i, tail);
            m.Count--;
            return m;
        }

        var branch = (Branch)node;
        var c = branch.ChildIndex(key, doc);
        var child = Delete(branch.Children[c], key, doc);
        if (child is null)
        {
            return null;
        }

        var mb = Mutable(branch);
        mb.Children[c] = child;
        if (child.Count == 0)
        {
            RemoveChild(mb, c);
            Drop(child);
        }
        else if (child.Count < capacity / 4 && mb.Count > 1)
        {
            TryMerge(mb, c);
        }

        return mb;
    }

    /// <summary>Removes child c and the separator that bounded it (the next one for the first child).</summary>
    private static void RemoveChild(Branch branch, int c)
    {
        var separator = c > 0 ? c - 1 : 0;
        var separators = branch.Count - 1;
        if (separators > 0)
        {
            Copy<long>(branch.Keys, separator + 1, branch.Keys, separator, separators - separator - 1);
            Copy<int>(branch.Docs, separator + 1, branch.Docs, separator, separators - separator - 1);
        }

        Copy<Node>(branch.Children, c + 1, branch.Children, c, branch.Count - c - 1);
        branch.Count--;
        branch.Children[branch.Count] = null!;
    }

    /// <summary>Merges the small child c with a neighbour when both fit in three quarters of a node.</summary>
    private void TryMerge(Branch parent, int c)
    {
        var left = c > 0 ? c - 1 : c;
        var right = left + 1;
        var l = parent.Children[left];
        var r = parent.Children[right];
        if (l.Count + r.Count > capacity * 3 / 4)
        {
            return;
        }

        if (l is Leaf ll)
        {
            var rl = (Leaf)r;
            var m = Mutable(ll);
            Copy<long>(rl.Keys, 0, m.Keys, m.Count, rl.Count);
            Copy<int>(rl.Docs, 0, m.Docs, m.Count, rl.Count);
            m.Count += rl.Count;
            parent.Children[left] = m;
        }
        else
        {
            var rb = (Branch)r;
            var m = Mutable((Branch)l);
            // The parent's separator comes down between the two halves.
            m.Keys[m.Count - 1] = parent.Keys[left];
            m.Docs[m.Count - 1] = parent.Docs[left];
            Copy<long>(rb.Keys, 0, m.Keys, m.Count, rb.Count - 1);
            Copy<int>(rb.Docs, 0, m.Docs, m.Count, rb.Count - 1);
            Copy<Node>(rb.Children, 0, m.Children, m.Count, rb.Count);
            m.Count += rb.Count;
            parent.Children[left] = m;
        }

        RemoveChild(parent, right);
        Drop(r);
    }
}

/// <summary>Shape and approximate managed size of a tree.</summary>
public readonly record struct BTreeStats(int Height, long Leaves, long Branches, long Entries, double LeafFill, long Bytes)
{
    // Object header + method table (16), array header + length (24, rounded) on 64-bit.
    private const int ObjectOverhead = 16;

    internal static BTreeStats Of(Node root, int capacity)
    {
        long leaves = 0, branches = 0, entries = 0;
        var height = 1;
        var stack = new Stack<(Node Node, int Depth)>();
        stack.Push((root, 1));
        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            height = Math.Max(height, depth);
            if (node is Leaf leaf)
            {
                leaves++;
                entries += leaf.Count;
            }
            else
            {
                branches++;
                var branch = (Branch)node;
                for (var i = 0; i < branch.Count; i++)
                {
                    stack.Push((branch.Children[i], depth + 1));
                }
            }
        }

        // One object per node, arrays inline (sized for the largest capacity).
        long leafBytes = ObjectOverhead + 16 + (12L * Node.Slots);
        long branchBytes = ObjectOverhead + 16 + (20L * Node.Slots);
        var fill = leaves == 0 ? 0 : (double)entries / (leaves * capacity);
        return new BTreeStats(height, leaves, branches, entries, fill, leaves * leafBytes + branches * branchBytes);
    }
}
