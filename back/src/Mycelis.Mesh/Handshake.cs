using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Mycelis.Mesh;

/// <summary>
/// First frame on every connection to a node; it tells the node who is connecting.
/// <list type="bullet">
/// <item>Peer node: magic <c>MYC0</c> followed by the sender's listening address (UTF-8 "ip:port"). The accepting
/// side needs it because the remote port of an accepted socket is ephemeral.</item>
/// <item><see cref="MeshClient"/>: magic <c>MYCL</c> alone.</item>
/// </list>
/// </summary>
internal static class Handshake
{
    public const uint MaxSize = 128;

    private static ReadOnlySpan<byte> PeerMagic => "MYC0"u8;

    private static ReadOnlySpan<byte> ClientMagic => "MYCL"u8;

    public static byte[] Create(NodeAddress sender) => [.. PeerMagic, .. Encoding.UTF8.GetBytes(sender.ToString())];

    public static byte[] CreateClient() => ClientMagic.ToArray();

    public static bool TryParse(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out NodeAddress? sender)
    {
        sender = null;
        return payload.StartsWith(PeerMagic)
            && NodeAddress.TryParse(Encoding.UTF8.GetString(payload[PeerMagic.Length..]), out sender);
    }

    public static bool IsClient(ReadOnlySpan<byte> payload) => payload.SequenceEqual(ClientMagic);
}
