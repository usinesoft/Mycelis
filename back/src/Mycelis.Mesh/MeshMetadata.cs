using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Mycelis.Mesh;

/// <summary>
/// Metadata shared by all nodes of the mesh: a version, the list of collections and the master of each collection (the
/// node that manages the collection's data changes). Immutable: a change makes a new instance with the next version.
/// Only the controller changes it (<see cref="MeshNode.ExecuteCollectionChangeAsync"/>, and rebalancing the masters),
/// and it is replicated to every node.
/// </summary>
public sealed class MeshMetadata
{
    /// <summary>Largest collection name, in UTF-8 bytes.</summary>
    public const int MaxNameBytes = 256;

    private readonly NodeAddress[] masters;

    private MeshMetadata(long version, string[] collections, NodeAddress[] masters)
    {
        Version = version;
        Collections = collections;
        this.masters = masters;
    }

    public static MeshMetadata Initial { get; } = new(0, [], []);

    public long Version { get; }

    /// <summary>Collection names, unique (case-sensitive), in creation order; a rename keeps the position.</summary>
    public IReadOnlyList<string> Collections { get; }

    /// <summary>
    /// Trims <paramref name="name"/> and checks it: not empty, no control characters, at most
    /// <see cref="MaxNameBytes"/> UTF-8 bytes. Returns null if it is not a valid collection name.
    /// </summary>
    public static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Any(char.IsControl) || Encoding.UTF8.GetByteCount(trimmed) > MaxNameBytes)
        {
            return null;
        }

        return trimmed;
    }

    public bool Contains(string name) => Collections.Contains(name, StringComparer.Ordinal);

    /// <summary>The master of collection <paramref name="name"/>, or null if there is no such collection.</summary>
    public NodeAddress? MasterOf(string name)
    {
        var index = IndexOf(name);
        return index < 0 ? null : masters[index];
    }

    /// <summary>The collections <paramref name="node"/> is master of, in creation order.</summary>
    public IReadOnlyList<string> CollectionsOf(NodeAddress node) =>
        [.. Collections.Where((_, i) => masters[i] == node)];

    private int IndexOf(string name)
    {
        for (var i = 0; i < Collections.Count; i++)
        {
            if (string.Equals(Collections[i], name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Spreads the masters evenly over <paramref name="nodes"/> (the active nodes, in rank order). A collection whose
    /// master is not among them gets the least loaded node; then, while two nodes differ by more than one collection,
    /// the most loaded one hands its latest collection to the least loaded one. Ties go to the lowest rank for taking,
    /// to the highest rank for giving. Returns the next version, or null if nothing has to move.
    /// </summary>
    public MeshMetadata? Rebalance(IReadOnlyList<NodeAddress> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (nodes.Count == 0)
        {
            return null;
        }

        var next = (NodeAddress[])masters.Clone();
        var load = LoadOf(next, nodes);
        var changed = false;

        for (var i = 0; i < next.Length; i++)
        {
            if (!load.ContainsKey(next[i]))
            {
                next[i] = LeastLoaded(load, nodes);
                load[next[i]]++;
                changed = true;
            }
        }

        while (true)
        {
            var least = LeastLoaded(load, nodes);
            var most = nodes.Reverse().MaxBy(n => load[n])!;
            if (load[most] - load[least] <= 1)
            {
                break;
            }

            var index = Array.LastIndexOf(next, most);
            next[index] = least;
            load[most]--;
            load[least]++;
            changed = true;
        }

        return changed ? new MeshMetadata(Version + 1, [.. Collections], next) : null;
    }

    private static Dictionary<NodeAddress, int> LoadOf(NodeAddress[] masters, IReadOnlyList<NodeAddress> nodes)
    {
        var load = nodes.Distinct().ToDictionary(n => n, _ => 0);
        foreach (var master in masters)
        {
            if (load.ContainsKey(master))
            {
                load[master]++;
            }
        }

        return load;
    }

    // MinBy keeps the first of equals: the lowest rank.
    private static NodeAddress LeastLoaded(Dictionary<NodeAddress, int> load, IReadOnlyList<NodeAddress> nodes) =>
        nodes.MinBy(n => load[n])!;

    /// <summary>
    /// Applies <paramref name="change"/>. On success <paramref name="updated"/> has the next version. A new collection
    /// gets as master the least loaded of <paramref name="nodes"/> (the active nodes, in rank order; lowest rank on a
    /// tie); a renamed one keeps its master.
    /// </summary>
    public CollectionChangeStatus TryApply(CollectionChange change, IReadOnlyList<NodeAddress> nodes, [NotNullWhen(true)] out MeshMetadata? updated)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(nodes);
        updated = null;

        var name = NormalizeName(change.Name);
        if (name is null)
        {
            return CollectionChangeStatus.InvalidName;
        }

        string[] next;
        NodeAddress[] nextMasters = masters;
        switch (change.Operation)
        {
            case CollectionOperation.Add:
                if (Contains(name))
                {
                    return CollectionChangeStatus.AlreadyExists;
                }

                if (nodes.Count == 0)
                {
                    throw new ArgumentException("A new collection needs at least one node to be its master.", nameof(nodes));
                }

                next = [.. Collections, name];
                nextMasters = [.. masters, LeastLoaded(LoadOf(masters, nodes), nodes)];
                break;

            case CollectionOperation.Remove:
                if (!Contains(name))
                {
                    return CollectionChangeStatus.NotFound;
                }

                var removed = IndexOf(name);
                next = [.. Collections.Where((_, i) => i != removed)];
                nextMasters = [.. masters.Where((_, i) => i != removed)];
                break;

            case CollectionOperation.Rename:
                var newName = NormalizeName(change.NewName);
                if (newName is null)
                {
                    return CollectionChangeStatus.InvalidName;
                }

                if (!Contains(name))
                {
                    return CollectionChangeStatus.NotFound;
                }

                if (Contains(newName))
                {
                    return CollectionChangeStatus.AlreadyExists;
                }

                next = [.. Collections.Select(c => c == name ? newName : c)];
                break;

            default:
                return CollectionChangeStatus.InvalidName;
        }

        updated = new MeshMetadata(Version + 1, next, nextMasters);
        return CollectionChangeStatus.Done;
    }

    /// <summary>
    /// Layout (little-endian): version (int64), count (int32), then per collection its name (see <see cref="WriteName"/>)
    /// and its master (address length, address bytes, port).
    /// </summary>
    internal byte[] Serialize()
    {
        using var stream = new MemoryStream();
        Span<byte> header = stackalloc byte[sizeof(long) + sizeof(int)];
        BinaryPrimitives.WriteInt64LittleEndian(header, Version);
        BinaryPrimitives.WriteInt32LittleEndian(header[sizeof(long)..], Collections.Count);
        stream.Write(header);
        Span<byte> address = stackalloc byte[WireFormat.MaxAddressSize];
        for (var i = 0; i < Collections.Count; i++)
        {
            WriteName(stream, Collections[i]);
            stream.Write(address[..WireFormat.WriteAddress(address, masters[i])]);
        }

        return stream.ToArray();
    }

    internal static bool TryParse(ReadOnlySpan<byte> body, [NotNullWhen(true)] out MeshMetadata? metadata)
    {
        metadata = null;
        if (body.Length < sizeof(long) + sizeof(int))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadInt64LittleEndian(body);
        var count = BinaryPrimitives.ReadInt32LittleEndian(body[sizeof(long)..]);
        var rest = body[(sizeof(long) + sizeof(int))..];
        if (version < 0 || count < 0 || count > rest.Length / sizeof(ushort))
        {
            return false;
        }

        var names = new string[count];
        var masters = new NodeAddress[count];
        for (var i = 0; i < count; i++)
        {
            if (!TryReadName(ref rest, out var name) || NormalizeName(name) != name || !WireFormat.TryReadAddress(ref rest, out var master))
            {
                return false;
            }

            names[i] = name;
            masters[i] = master;
        }

        if (!rest.IsEmpty || names.Distinct(StringComparer.Ordinal).Count() != count)
        {
            return false;
        }

        metadata = new MeshMetadata(version, names, masters);
        return true;
    }

    /// <summary>
    /// Metadata read back from storage: null if a name is invalid or appears twice, or the version is negative.
    /// </summary>
    internal static MeshMetadata? TryCreate(long version, IReadOnlyList<(string Name, NodeAddress Master)> collections)
    {
        ArgumentNullException.ThrowIfNull(collections);
        if (version < 0
            || collections.Any(c => c.Master is null || NormalizeName(c.Name) != c.Name)
            || collections.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != collections.Count)
        {
            return null;
        }

        return new MeshMetadata(version, [.. collections.Select(c => c.Name)], [.. collections.Select(c => c.Master)]);
    }

    /// <summary>A name on the wire: UTF-8 byte length (uint16), then the bytes.</summary>
    internal static void WriteName(Stream stream, string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length > MaxNameBytes)
        {
            throw new ArgumentException($"Collection names are limited to {MaxNameBytes} UTF-8 bytes.", nameof(name));
        }

        Span<byte> length = stackalloc byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(length, (ushort)bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
    }

    internal static bool TryReadName(ref ReadOnlySpan<byte> source, [NotNullWhen(true)] out string? name)
    {
        name = null;
        if (source.Length < sizeof(ushort))
        {
            return false;
        }

        var length = BinaryPrimitives.ReadUInt16LittleEndian(source);
        if (length > MaxNameBytes || source.Length < sizeof(ushort) + length)
        {
            return false;
        }

        name = Encoding.UTF8.GetString(source.Slice(sizeof(ushort), length));
        source = source[(sizeof(ushort) + length)..];
        return true;
    }
}
