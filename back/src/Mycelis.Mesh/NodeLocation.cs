using System.Text;

namespace Mycelis.Mesh;

/// <summary>
/// Where a node runs, or where a client would like its node to run: a datacenter and a rack, both optional. Names are
/// trimmed (empty means none), compared ignoring case, and at most <see cref="MaxNameBytes"/> UTF-8 bytes.
/// </summary>
public sealed record NodeLocation
{
    /// <summary>Longest datacenter or rack name, in UTF-8 bytes (one length byte on the wire).</summary>
    public const int MaxNameBytes = 255;

    /// <exception cref="ArgumentException">A name is longer than <see cref="MaxNameBytes"/> or holds a control character.</exception>
    public NodeLocation(string? datacenter, string? rack)
    {
        Datacenter = Normalize(datacenter, nameof(datacenter));
        Rack = Normalize(rack, nameof(rack));
    }

    /// <summary>No datacenter and no rack.</summary>
    public static NodeLocation None { get; } = new(null, null);

    public string? Datacenter { get; }

    public string? Rack { get; }

    public bool IsNone => Datacenter is null && Rack is null;

    /// <summary>
    /// How close a node at <paramref name="node"/> is to <paramref name="wanted"/>: 2 for the same datacenter, plus 1 for
    /// the same rack (in the same datacenter, when one is wanted). Only names that <paramref name="wanted"/> gives count,
    /// so a client that gives none finds every node equally close (0).
    /// </summary>
    public static int Closeness(NodeLocation wanted, NodeLocation? node)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        if (node is null)
        {
            return 0;
        }

        var sameDatacenter = wanted.Datacenter is not null && Same(wanted.Datacenter, node.Datacenter);
        var sameRack = wanted.Rack is not null && Same(wanted.Rack, node.Rack) && (wanted.Datacenter is null || sameDatacenter);
        return (sameDatacenter ? 2 : 0) + (sameRack ? 1 : 0);
    }

    public bool Equals(NodeLocation? other) =>
        other is not null && Same(Datacenter, other.Datacenter) && Same(Rack, other.Rack);

    public override int GetHashCode() => HashCode.Combine(
        Datacenter is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(Datacenter),
        Rack is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(Rack));

    /// <summary><c>datacenter/rack</c>, with <c>-</c> for a missing name; <c>-</c> alone for none.</summary>
    public override string ToString() => IsNone ? "-" : $"{Datacenter ?? "-"}/{Rack ?? "-"}";

    /// <summary>Datacenter then rack, each as a length byte (0 for none) and UTF-8 bytes. Returns the bytes written.</summary>
    internal int Write(Span<byte> destination)
    {
        var length = WriteName(destination, Datacenter);
        return length + WriteName(destination[length..], Rack);
    }

    /// <summary>Bytes <see cref="Write"/> needs.</summary>
    internal int Size => 2 + (Datacenter is null ? 0 : Encoding.UTF8.GetByteCount(Datacenter)) + (Rack is null ? 0 : Encoding.UTF8.GetByteCount(Rack));

    /// <summary>Reads a location written by <see cref="Write"/> and advances <paramref name="source"/>.</summary>
    internal static bool TryRead(ref ReadOnlySpan<byte> source, out NodeLocation location)
    {
        location = None;
        if (!TryReadName(ref source, out var datacenter) || !TryReadName(ref source, out var rack))
        {
            return false;
        }

        try
        {
            location = datacenter is null && rack is null ? None : new NodeLocation(datacenter, rack);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static int WriteName(Span<byte> destination, string? name)
    {
        var length = name is null ? 0 : Encoding.UTF8.GetBytes(name, destination[1..]);
        destination[0] = (byte)length;
        return 1 + length;
    }

    private static bool TryReadName(ref ReadOnlySpan<byte> source, out string? name)
    {
        name = null;
        if (source.IsEmpty || source.Length < 1 + source[0])
        {
            return false;
        }

        if (source[0] > 0)
        {
            name = Encoding.UTF8.GetString(source.Slice(1, source[0]));
        }

        source = source[(1 + source[0])..];
        return true;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? Normalize(string? name, string parameter)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (Encoding.UTF8.GetByteCount(trimmed) > MaxNameBytes || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException($"'{trimmed}' is not a valid name: at most {MaxNameBytes} UTF-8 bytes, no control characters.", parameter);
        }

        return trimmed;
    }
}
