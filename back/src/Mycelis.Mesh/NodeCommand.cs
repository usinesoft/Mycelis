using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Mycelis.Mesh;

/// <summary>An administrative command a client sends to one node of the mesh.</summary>
public enum NodeCommand : byte
{
    /// <summary>Make the node inactive (<see cref="MeshNode.Deactivate"/>).</summary>
    Stop = 0,

    /// <summary>Make the node active again (<see cref="MeshNode.Activate"/>).</summary>
    Start = 1,
}

public enum NodeCommandStatus : byte
{
    /// <summary>The target node applied the command.</summary>
    Done = 0,

    /// <summary>The target node was already in the requested state.</summary>
    Unchanged = 1,

    /// <summary>No node has the requested rank.</summary>
    UnknownNode = 2,

    /// <summary>The target is not connected to the node that received the command, or did not answer in time.</summary>
    Unreachable = 3,
}

/// <param name="Node">The target node; null when <see cref="NodeCommandStatus.UnknownNode"/>.</param>
public sealed record NodeCommandResult(NodeCommandStatus Status, NodeAddress? Node);

/// <summary>
/// Wire format of the node-command frames (little-endian):
/// <list type="bullet">
/// <item>request, client to node: command (1 byte), target rank (int32);</item>
/// <item>response, node to client: status (1 byte), then the target address unless the node is unknown;</item>
/// <item>forward, node to peer: request id (uint32), command (1 byte);</item>
/// <item>ack, peer to node: request id (uint32), status (1 byte).</item>
/// </list>
/// </summary>
internal static class NodeCommandMessages
{
    public static byte[] SerializeRequest(NodeCommand command, int rank)
    {
        var buffer = new byte[1 + sizeof(int)];
        buffer[0] = (byte)command;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1), rank);
        return buffer;
    }

    public static bool TryParseRequest(ReadOnlySpan<byte> body, out NodeCommand command, out int rank)
    {
        command = default;
        rank = -1;
        if (body.Length != 1 + sizeof(int) || !IsCommand(body[0]))
        {
            return false;
        }

        command = (NodeCommand)body[0];
        rank = BinaryPrimitives.ReadInt32LittleEndian(body[1..]);
        return true;
    }

    public static byte[] SerializeResult(NodeCommandResult result)
    {
        Span<byte> buffer = stackalloc byte[1 + WireFormat.MaxAddressSize];
        buffer[0] = (byte)result.Status;
        var length = 1 + (result.Node is null ? 0 : WireFormat.WriteAddress(buffer[1..], result.Node));
        return buffer[..length].ToArray();
    }

    public static bool TryParseResult(ReadOnlySpan<byte> body, [NotNullWhen(true)] out NodeCommandResult? result)
    {
        result = null;
        if (body.IsEmpty || !IsStatus(body[0]))
        {
            return false;
        }

        var status = (NodeCommandStatus)body[0];
        var rest = body[1..];
        if (rest.IsEmpty)
        {
            result = new NodeCommandResult(status, null);
            return true;
        }

        if (!WireFormat.TryReadAddress(ref rest, out var node) || !rest.IsEmpty)
        {
            return false;
        }

        result = new NodeCommandResult(status, node);
        return true;
    }

    public static byte[] SerializeForward(uint id, NodeCommand command)
    {
        var buffer = new byte[sizeof(uint) + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, id);
        buffer[sizeof(uint)] = (byte)command;
        return buffer;
    }

    public static bool TryParseForward(ReadOnlySpan<byte> body, out uint id, out NodeCommand command)
    {
        id = 0;
        command = default;
        if (body.Length != sizeof(uint) + 1 || !IsCommand(body[sizeof(uint)]))
        {
            return false;
        }

        id = BinaryPrimitives.ReadUInt32LittleEndian(body);
        command = (NodeCommand)body[sizeof(uint)];
        return true;
    }

    public static byte[] SerializeAck(uint id, NodeCommandStatus status)
    {
        var buffer = new byte[sizeof(uint) + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, id);
        buffer[sizeof(uint)] = (byte)status;
        return buffer;
    }

    public static bool TryParseAck(ReadOnlySpan<byte> body, out uint id, out NodeCommandStatus status)
    {
        id = 0;
        status = default;
        if (body.Length != sizeof(uint) + 1 || !IsStatus(body[sizeof(uint)]))
        {
            return false;
        }

        id = BinaryPrimitives.ReadUInt32LittleEndian(body);
        status = (NodeCommandStatus)body[sizeof(uint)];
        return true;
    }

    private static bool IsCommand(byte value) => value <= (byte)NodeCommand.Start;

    private static bool IsStatus(byte value) => value <= (byte)NodeCommandStatus.Unreachable;
}
