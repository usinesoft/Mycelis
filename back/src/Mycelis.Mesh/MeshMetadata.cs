using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Mycelis.Mesh;

/// <summary>
/// Metadata shared by all nodes of the mesh: a version, the list of collections, the master of each collection (the
/// node that manages the collection's data changes) and its settings (the product's, given when it was added). Immutable: a change makes a new instance with the next version.
/// Only the controller changes it (<see cref="MeshNode.ExecuteCollectionChangeAsync"/>, and rebalancing the masters),
/// and it is replicated to every node.
/// </summary>
public sealed class MeshMetadata
{
    /// <summary>Largest collection name, in UTF-8 bytes.</summary>
    public const int MaxNameBytes = 256;

    /// <summary>Largest collection settings, in UTF-8 bytes.</summary>
    public const int MaxSettingsBytes = 4096;

    private readonly NodeAddress[] masters;
    private readonly string?[] settings;
    private readonly SecretKeyWrap[] secretKeys;

    private MeshMetadata(long version, string[] collections, NodeAddress[] masters, string?[] settings, SecretKeyWrap[] secretKeys)
    {
        Version = version;
        Collections = collections;
        this.masters = masters;
        this.settings = settings;
        this.secretKeys = secretKeys;
    }

    public static MeshMetadata Initial { get; } = new(0, [], [], [], []);

    /// <summary>
    /// The data key of secret collections, wrapped for each certificate the mesh accepts (see <see cref="MeshSecrets"/>);
    /// the first one's key is the one in use. Empty until the first secret collection is added.
    /// </summary>
    public IReadOnlyList<SecretKeyWrap> SecretKeys => secretKeys;

    /// <summary>The same metadata (same version) with <paramref name="wrap"/> added: the controller adds it to a proposal.</summary>
    internal MeshMetadata WithSecretKey(SecretKeyWrap wrap) => new(Version, [.. Collections], masters, settings, [.. secretKeys, wrap]);

    /// <summary>The next version, with <paramref name="keys"/> as its <see cref="SecretKeys"/> (a certificate added or removed).</summary>
    internal MeshMetadata WithSecretKeys(IEnumerable<SecretKeyWrap> keys) => new(Version + 1, [.. Collections], masters, settings, [.. keys]);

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
        if (string.IsNullOrEmpty(trimmed) || HasControl(trimmed) || Encoding.UTF8.GetByteCount(trimmed) > MaxNameBytes)
        {
            return null;
        }

        return trimmed;
    }

    private static bool HasControl(string text)
    {
        // A loop, not LINQ: called for every request (no enumerator to allocate).
        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    public bool Contains(string name) => Collections.Contains(name, StringComparer.Ordinal);

    /// <summary>The master of collection <paramref name="name"/>, or null if there is no such collection.</summary>
    public NodeAddress? MasterOf(string name)
    {
        var index = IndexOf(name);
        return index < 0 ? null : masters[index];
    }

    /// <summary>
    /// The settings collection <paramref name="name"/> was added with, as its product completed them, or null if it
    /// has none or there is no such collection. They never change: a rename keeps them.
    /// </summary>
    public string? SettingsOf(string name)
    {
        var index = IndexOf(name);
        return index < 0 ? null : settings[index];
    }

    /// <summary>Whether <paramref name="settings"/> can be stored: null, or at most <see cref="MaxSettingsBytes"/> UTF-8 bytes.</summary>
    public static bool IsValidSettings(string? settings) => settings is null || Encoding.UTF8.GetByteCount(settings) <= MaxSettingsBytes;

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
    public MeshMetadata? Rebalance(IReadOnlyList<NodeAddress> nodes) => Rebalance(nodes, null);

    /// <summary>
    /// Spreads the masters as <see cref="Rebalance(IReadOnlyList{NodeAddress})"/>, but a collection only goes to a node
    /// that already holds its data, per <paramref name="copies"/> (a node's copy of a collection, null if unknown):
    /// <list type="bullet">
    /// <item>A collection whose master is not active goes to the node with the most advanced copy (one with a lineage;
    /// the least loaded on a tie), or to the least loaded node if no copy has a lineage (nothing was ever written).</item>
    /// <item>A balancing move goes only to a node whose copy follows the current master (same last lineage segment) and
    /// is at most <paramref name="maxLag"/> versions behind it; other moves wait until the copy is synchronized.</item>
    /// </list>
    /// So a new or wiped node never becomes master of data it does not hold, and the new master's take-over only fetches
    /// the last changes. Null <paramref name="copies"/> = no condition.
    /// </summary>
    public MeshMetadata? Rebalance(IReadOnlyList<NodeAddress> nodes, Func<string, NodeAddress, CopyState?>? copies, long maxLag = 1000)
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
                next[i] = MostAdvanced(Collections[i]) ?? LeastLoaded(load, nodes);
                load[next[i]]++;
                changed = true;
            }
        }

        while (NextMove() is var (index, target))
        {
            load[next[index]]--;
            load[target]++;
            next[index] = target;
            changed = true;
        }

        return changed ? new MeshMetadata(Version + 1, [.. Collections], next, settings, secretKeys) : null;

        NodeAddress? MostAdvanced(string collection)
        {
            if (copies is null)
            {
                return null;
            }

            NodeAddress? best = null;
            var bestVersion = -1L;
            foreach (var node in nodes)
            {
                if (copies(collection, node) is { Last: not null } copy
                    && (copy.Version > bestVersion || (copy.Version == bestVersion && load[node] < load[best!])))
                {
                    best = node;
                    bestVersion = copy.Version;
                }
            }

            return best;
        }

        // The most loaded node (highest rank on a tie) hands its latest collection to the least loaded one (lowest rank),
        // or, with conditions, the first such pair whose target is synchronized.
        (int Index, NodeAddress Target)? NextMove()
        {
            var givers = nodes.Reverse().OrderByDescending(n => load[n]).ToList();
            var targets = nodes.OrderBy(n => load[n]).ToList();
            foreach (var giver in givers)
            {
                foreach (var target in targets)
                {
                    if (load[giver] - load[target] <= 1)
                    {
                        break;
                    }

                    for (var i = next.Length - 1; i >= 0; i--)
                    {
                        if (next[i] == giver && Synchronized(Collections[i], giver, target))
                        {
                            return (i, target);
                        }
                    }
                }

                if (copies is null)
                {
                    break;
                }
            }

            return null;
        }

        bool Synchronized(string collection, NodeAddress master, NodeAddress target)
        {
            if (copies is null)
            {
                return true;
            }

            return copies(collection, master) is { Last: { } last } current
                && copies(collection, target) is { } copy
                && copy.Last == last
                && copy.Version >= current.Version - maxLag;
        }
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
        if (change.IsCertificateChange)
        {
            throw new ArgumentException("A certificate change is made by the controller's node, with its certificate (MeshNode).", nameof(change));
        }

        var name = NormalizeName(change.Name);
        if (name is null)
        {
            return CollectionChangeStatus.InvalidName;
        }

        // Names starting with $ belong to the mesh: only the access list may be added, and it stays as it is.
        if (MeshAccess.IsReserved(name) && (change.Operation != CollectionOperation.Add || name != MeshAccess.Collection))
        {
            return CollectionChangeStatus.InvalidName;
        }

        string[] next;
        NodeAddress[] nextMasters = masters;
        string?[] nextSettings = settings;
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

                if (!IsValidSettings(change.Settings))
                {
                    return CollectionChangeStatus.InvalidSettings;
                }

                next = [.. Collections, name];
                nextMasters = [.. masters, LeastLoaded(LoadOf(masters, nodes), nodes)];
                nextSettings = [.. settings, MeshAccess.IsReserved(name) ? null : change.Settings];
                break;

            case CollectionOperation.Remove:
                if (!Contains(name))
                {
                    return CollectionChangeStatus.NotFound;
                }

                var removed = IndexOf(name);
                next = [.. Collections.Where((_, i) => i != removed)];
                nextMasters = [.. masters.Where((_, i) => i != removed)];
                nextSettings = [.. settings.Where((_, i) => i != removed)];
                break;

            case CollectionOperation.Rename:
                var newName = NormalizeName(change.NewName);

                // A secret collection stays one (its values are encrypted), a transient one stays transient (it is not
                // on disk), and a plain one stays plain.
                if (newName is null || MeshAccess.IsReserved(newName) || MeshSecrets.IsSecret(newName) != MeshSecrets.IsSecret(name)
                    || TransientCollections.IsTransient(newName) != TransientCollections.IsTransient(name))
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

        updated = new MeshMetadata(Version + 1, next, nextMasters, nextSettings, secretKeys);
        return CollectionChangeStatus.Done;
    }

    /// <summary>
    /// Layout (little-endian): version (int64), count (int32), then per collection its name (see <see cref="WriteName"/>),
    /// its master (address length, address bytes, port) and its settings (0 for none, or 1, UTF-8 length (uint16), bytes);
    /// then, if there are any, the wrapped keys of secret collections: count (uint16), then per key its id, the
    /// certificate's SHA-256 and the wrapped key (length (uint16), bytes).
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
            WriteSettings(stream, settings[i]);
        }

        if (secretKeys.Length > 0)
        {
            Span<byte> number = stackalloc byte[sizeof(ushort)];
            BinaryPrimitives.WriteUInt16LittleEndian(number, (ushort)secretKeys.Length);
            stream.Write(number);
            foreach (var wrap in secretKeys)
            {
                stream.Write(wrap.KeyId);
                stream.Write(wrap.Certificate);
                BinaryPrimitives.WriteUInt16LittleEndian(number, (ushort)wrap.Wrapped.Length);
                stream.Write(number);
                stream.Write(wrap.Wrapped);
            }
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
        var settings = new string?[count];
        for (var i = 0; i < count; i++)
        {
            if (!TryReadName(ref rest, out var name) || NormalizeName(name) != name || !WireFormat.TryReadAddress(ref rest, out var master)
                || !TryReadSettings(ref rest, out settings[i]))
            {
                return false;
            }

            names[i] = name;
            masters[i] = master;
        }

        List<SecretKeyWrap> keys = [];
        if (!rest.IsEmpty)
        {
            if (rest.Length < sizeof(ushort))
            {
                return false;
            }

            var keyCount = BinaryPrimitives.ReadUInt16LittleEndian(rest);
            rest = rest[sizeof(ushort)..];
            for (var i = 0; i < keyCount; i++)
            {
                const int fixedSize = SecretKeyWrap.KeyIdSize + SecretKeyWrap.CertificateSize + sizeof(ushort);
                if (rest.Length < fixedSize)
                {
                    return false;
                }

                var length = BinaryPrimitives.ReadUInt16LittleEndian(rest[(fixedSize - sizeof(ushort))..]);
                if (length == 0 || rest.Length < fixedSize + length)
                {
                    return false;
                }

                keys.Add(new SecretKeyWrap(
                    rest[..SecretKeyWrap.KeyIdSize].ToArray(), rest.Slice(SecretKeyWrap.KeyIdSize, SecretKeyWrap.CertificateSize).ToArray(),
                    rest.Slice(fixedSize, length).ToArray()));
                rest = rest[(fixedSize + length)..];
            }
        }

        if (!rest.IsEmpty || names.Distinct(StringComparer.Ordinal).Count() != count)
        {
            return false;
        }

        metadata = new MeshMetadata(version, names, masters, settings, [.. keys]);
        return true;
    }

    /// <summary>
    /// Metadata read back from storage: null if a name is invalid or appears twice, or the version is negative.
    /// </summary>
    internal static MeshMetadata? TryCreate(
        long version, IReadOnlyList<(string Name, NodeAddress Master, string? Settings)> collections, IReadOnlyList<SecretKeyWrap>? secretKeys = null)
    {
        ArgumentNullException.ThrowIfNull(collections);
        secretKeys ??= [];
        if (version < 0 || secretKeys.Any(k => !k.IsValid)
            || collections.Any(c => c.Master is null || NormalizeName(c.Name) != c.Name || !IsValidSettings(c.Settings))
            || collections.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != collections.Count)
        {
            return null;
        }

        return new MeshMetadata(
            version, [.. collections.Select(c => c.Name)], [.. collections.Select(c => c.Master)], [.. collections.Select(c => c.Settings)], [.. secretKeys]);
    }

    /// <summary>Settings on the wire: 0 for none, or 1, UTF-8 byte length (uint16), then the bytes.</summary>
    internal static void WriteSettings(Stream stream, string? settings)
    {
        if (settings is null)
        {
            stream.WriteByte(0);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(settings);
        if (bytes.Length > MaxSettingsBytes)
        {
            throw new ArgumentException($"Collection settings are limited to {MaxSettingsBytes} UTF-8 bytes.", nameof(settings));
        }

        Span<byte> header = stackalloc byte[1 + sizeof(ushort)];
        header[0] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(header[1..], (ushort)bytes.Length);
        stream.Write(header);
        stream.Write(bytes);
    }

    internal static bool TryReadSettings(ref ReadOnlySpan<byte> source, out string? settings)
    {
        settings = null;
        if (source.IsEmpty || source[0] > 1)
        {
            return false;
        }

        if (source[0] == 0)
        {
            source = source[1..];
            return true;
        }

        if (source.Length < 1 + sizeof(ushort))
        {
            return false;
        }

        var length = BinaryPrimitives.ReadUInt16LittleEndian(source[1..]);
        if (length > MaxSettingsBytes || source.Length < 1 + sizeof(ushort) + length)
        {
            return false;
        }

        settings = Encoding.UTF8.GetString(source.Slice(1 + sizeof(ushort), length));
        source = source[(1 + sizeof(ushort) + length)..];
        return true;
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

/// <summary>
/// A node's copy of a collection, as the controller sees it when it moves masters: its version, and the last segment of
/// its lineage (the master its latest data came from), null when it has none (never synchronized).
/// </summary>
public readonly record struct CopyState(long Version, LineageSegment? Last);
