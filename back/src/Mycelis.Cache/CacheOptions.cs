namespace Mycelis.Cache;

/// <summary>The cache product's settings: section <c>Cache</c> of the server's configuration (<c>--Cache:Keys=4</c>).</summary>
public sealed class CacheOptions
{
    public const string SectionName = "Cache";

    /// <summary>
    /// Keys per item (key 0 unique) of a collection added without settings. A collection's own settings
    /// (<see cref="CacheSettings"/>) are kept in the metadata when it is added, so only the controller's value counts then.
    /// </summary>
    public int Keys { get; set; } = 3;

    /// <summary>
    /// Whether every change waits until the disk has it (survives a power loss), or only the operating system (survives
    /// a crash of the process, and is much faster). Used when the node has a data directory.
    /// </summary>
    public bool FlushToDisk { get; set; } = true;
}
