using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Mycelis.Mesh;

/// <summary>
/// First frame sent by the connecting side: magic bytes followed by the sender's listening address (UTF-8 "ip:port").
/// It lets the accepting side know which node an incoming connection belongs to.
/// </summary>
internal static class Handshake
{
    public const uint MaxSize = 128;

    private static ReadOnlySpan<byte> Magic => "MYC0"u8;

    public static byte[] Create(NodeAddress sender) => [.. Magic, .. Encoding.UTF8.GetBytes(sender.ToString())];

    public static bool TryParse(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out NodeAddress? sender)
    {
        sender = null;
        return payload.StartsWith(Magic)
            && NodeAddress.TryParse(Encoding.UTF8.GetString(payload[Magic.Length..]), out sender);
    }
}
