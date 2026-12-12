using System.Net;
using System.Net.Sockets;

namespace Mycelis.Mesh;

/// <summary>Converts configured host names to IP-based <see cref="NodeAddress"/> values at startup.</summary>
public static class NodeAddressResolver
{
    /// <summary>
    /// Resolves <paramref name="host"/> (an IP literal or a host name) to a node address.
    /// IPv4 addresses are preferred so that every node derives the same address, and hence the same ranks.
    /// </summary>
    public static async Task<NodeAddress> ResolveAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);

        if (IPAddress.TryParse(host, out var literal))
        {
            return new NodeAddress(literal, port);
        }

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        var chosen = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6)
            ?? throw new InvalidOperationException($"Host '{host}' did not resolve to any IP address.");

        return new NodeAddress(chosen, port);
    }
}
