using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Mycelis.Mesh;

/// <summary>
/// First frame on every connection to a node; it tells the node who is connecting.
/// <list type="bullet">
/// <item>Peer node: magic <c>MYC0</c> followed by the sender's listening address (UTF-8 "ip:port"). The accepting
/// side needs it because the remote port of an accepted socket is ephemeral.</item>
/// <item><see cref="MeshClient"/>: magic <c>MYCM</c> alone (multiplexed: every frame carries a request id after its
/// kind byte, the answer carries the same id, and several requests may be in flight). The older <c>MYCL</c> (one
/// request at a time, no ids) is still served.</item>
/// </list>
/// </summary>
internal static class Handshake
{
    public const uint MaxSize = 128;

    private static ReadOnlySpan<byte> PeerMagic => "MYC0"u8;

    private static ReadOnlySpan<byte> ClientMagic => "MYCL"u8;

    private static ReadOnlySpan<byte> MultiplexedClientMagic => "MYCM"u8;

    public static byte[] Create(NodeAddress sender) => [.. PeerMagic, .. Encoding.UTF8.GetBytes(sender.ToString())];

    public static byte[] CreateClient() => MultiplexedClientMagic.ToArray();

    /// <summary>The handshake of a client that sends one request at a time, without request ids.</summary>
    public static byte[] CreateSequentialClient() => ClientMagic.ToArray();

    public static bool TryParse(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out NodeAddress? sender)
    {
        sender = null;
        return payload.StartsWith(PeerMagic)
            && NodeAddress.TryParse(Encoding.UTF8.GetString(payload[PeerMagic.Length..]), out sender);
    }

    /// <summary>Whether the payload is a client handshake, and whether that client sends request ids.</summary>
    public static bool IsClient(ReadOnlySpan<byte> payload, out bool multiplexed)
    {
        multiplexed = payload.SequenceEqual(MultiplexedClientMagic);
        return multiplexed || payload.SequenceEqual(ClientMagic);
    }
}
