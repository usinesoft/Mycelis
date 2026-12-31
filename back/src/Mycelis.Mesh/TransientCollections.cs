namespace Mycelis.Mesh;

/// <summary>
/// Transient collections: a collection whose name starts with <see cref="Prefix"/> is replicated like any other but
/// never written to disk. A node that restarts gets its copy back from its peers; when the whole mesh stops, the
/// collection comes back empty (it stays in the metadata). Its versions are never reused: each node saves only a
/// reservation, the version its copy may reach before it saves the next one (every <see cref="VersionReservation"/>
/// versions), and a master that finds no copy left after a restart starts above the highest reservation it learns.
/// </summary>
/// <remarks>
/// The product's store factory must give such a collection a store that keeps nothing on disk (the cache gives it
/// values in memory); the node never restores one from files.
/// </remarks>
public static class TransientCollections
{
    public const char Prefix = '@';

    /// <summary>How far ahead of its version a node reserves the versions of a transient collection when it saves.</summary>
    public const long VersionReservation = 1_000_000;

    /// <summary>Whether <paramref name="collection"/> is transient: its name starts with <see cref="Prefix"/>.</summary>
    public static bool IsTransient(string collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        return collection.StartsWith(Prefix);
    }
}
