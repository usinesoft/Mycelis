using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace Mycelis.Mesh;

/// <summary>Little-endian binary helpers shared by the level-0 messages.</summary>
internal static class WireFormat
{
    /// <summary>Largest encoded address: length byte, 16 IPv6 bytes, port.</summary>
    public const int MaxAddressSize = 1 + 16 + sizeof(ushort);

    /// <summary>Writes length (4 or 16), address bytes and port (uint16). Returns the bytes written.</summary>
    public static int WriteAddress(Span<byte> destination, NodeAddress address)
    {
        address.Address.TryWriteBytes(destination[1..], out var length);
        destination[0] = (byte)length;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[(1 + length)..], (ushort)address.Port);
        return 1 + length + sizeof(ushort);
    }

    /// <summary>Reads an address written by <see cref="WriteAddress"/> and advances <paramref name="source"/>.</summary>
    public static bool TryReadAddress(ref ReadOnlySpan<byte> source, [NotNullWhen(true)] out NodeAddress? address)
    {
        address = null;
        if (source.IsEmpty || source[0] is not (4 or 16) || source.Length < 1 + source[0] + sizeof(ushort))
        {
            return false;
        }

        var length = source[0];
        var encoded = source[..(1 + length + sizeof(ushort))];
        if (lastAddress is { } last && encoded.SequenceEqual(lastEncoded))
        {
            // Every answer names the master: the same few addresses, read again and again.
            address = last;
            source = source[encoded.Length..];
            return true;
        }

        var ip = new IPAddress(source.Slice(1, length));
        var port = BinaryPrimitives.ReadUInt16LittleEndian(source[(1 + length)..]);
        if (port == 0)
        {
            return false;
        }

        address = new NodeAddress(ip, port);
        lastEncoded = encoded.ToArray();
        lastAddress = address;
        source = source[encoded.Length..];
        return true;
    }

    // The last address read on this thread and its encoding (NodeAddress is immutable, so it can be shared).
    [ThreadStatic]
    private static NodeAddress? lastAddress;

    [ThreadStatic]
    private static byte[]? lastEncoded;

    /// <summary>Exceptions that mean "this connection failed", as opposed to programming errors.</summary>
    public static bool IsConnectionError(Exception ex) =>
        ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidDataException
            or System.Security.Authentication.AuthenticationException;
}
