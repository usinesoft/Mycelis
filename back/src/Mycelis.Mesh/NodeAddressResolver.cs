using System.Net;
using System.Net.Sockets;

namespace Mycelis.Mesh;

/// <summary>Converts configured host names to IP-based <see cref="NodeAddress"/> values at startup.</summary>
public static class NodeAddressResolver
{
    /// <summary>Resolves "host:port", "ip:port" or "[ipv6]:port".</summary>
    /// <exception cref="FormatException"><paramref name="endpoint"/> is not of that form.</exception>
    public static Task<NodeAddress> ResolveAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);

        var separator = endpoint.LastIndexOf(':');
        if (separator <= 0 || !int.TryParse(endpoint.AsSpan(separator + 1), out var port) || port is < 1 or > 65535)
        {
            throw new FormatException($"'{endpoint}' is not a valid endpoint (expected host:port).");
        }

        var host = endpoint[..separator];
        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }
        else if (host.Contains(':'))
        {
            throw new FormatException($"'{endpoint}' is not a valid endpoint: put IPv6 addresses in brackets.");
        }

        return ResolveAsync(host, port, cancellationToken);
    }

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
