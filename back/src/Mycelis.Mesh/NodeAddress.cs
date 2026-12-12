using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace Mycelis.Mesh;

/// <summary>
/// Identity of a mesh node: its IP address and TCP port.
/// Nodes are totally ordered by address family (IPv4 first), then address bytes, then port.
/// </summary>
public sealed record NodeAddress : IComparable<NodeAddress>
{
    public NodeAddress(IPAddress address, int port)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort);

        Address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        Port = port;
    }

    public IPAddress Address { get; }

    public int Port { get; }

    public IPEndPoint ToEndPoint() => new(Address, Port);

    public int CompareTo(NodeAddress? other)
    {
        if (other is null)
        {
            return 1;
        }

        var result = ((int)Address.AddressFamily).CompareTo((int)other.Address.AddressFamily);
        if (result != 0)
        {
            return result;
        }

        Span<byte> left = stackalloc byte[16];
        Span<byte> right = stackalloc byte[16];
        Address.TryWriteBytes(left, out var leftLength);
        other.Address.TryWriteBytes(right, out var rightLength);

        result = left[..leftLength].SequenceCompareTo(right[..rightLength]);
        if (result != 0)
        {
            return result;
        }

        result = Port.CompareTo(other.Port);
        if (result != 0 || Address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return result;
        }

        return Address.ScopeId.CompareTo(other.Address.ScopeId);
    }

    public override string ToString() => ToEndPoint().ToString();

    /// <summary>Parses "ip:port" or "[ipv6]:port". Host names are not accepted; see <see cref="NodeAddressResolver"/>.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out NodeAddress? address)
    {
        address = null;
        if (!IPEndPoint.TryParse(text ?? string.Empty, out var endPoint) || endPoint.Port == 0)
        {
            return false;
        }

        address = new NodeAddress(endPoint.Address, endPoint.Port);
        return true;
    }

    public static NodeAddress Parse(string text) =>
        TryParse(text, out var address) ? address : throw new FormatException($"'{text}' is not a valid node address (expected ip:port).");

    public static bool operator <(NodeAddress? left, NodeAddress? right) => Compare(left, right) < 0;

    public static bool operator <=(NodeAddress? left, NodeAddress? right) => Compare(left, right) <= 0;

    public static bool operator >(NodeAddress? left, NodeAddress? right) => Compare(left, right) > 0;

    public static bool operator >=(NodeAddress? left, NodeAddress? right) => Compare(left, right) >= 0;

    private static int Compare(NodeAddress? left, NodeAddress? right) => Comparer<NodeAddress>.Default.Compare(left, right);
}
