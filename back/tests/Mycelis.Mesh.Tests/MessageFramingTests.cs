namespace Mycelis.Mesh.Tests;

public class MessageFramingTests
{
    private const uint MaxSize = 1024 * 1024;

    [Test]
    public async Task Size_header_is_little_endian_uint32()
    {
        using var stream = new MemoryStream();

        await MessageFraming.WriteAsync(stream, new byte[258]);

        Assert.That(stream.ToArray()[..4], Is.EqualTo(new byte[] { 0x02, 0x01, 0x00, 0x00 }));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(64 * 1024)]
    [TestCase(64 * 1024 + 1)]
    [TestCase(512 * 1024)]
    public async Task Message_round_trips(int size)
    {
        byte[] payload = [.. Enumerable.Range(0, size).Select(i => (byte)i)];
        using var stream = new MemoryStream();

        await MessageFraming.WriteAsync(stream, payload);
        stream.Position = 0;
        var read = await MessageFraming.ReadAsync(stream, MaxSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stream, Has.Length.EqualTo(MessageFraming.HeaderSize + size));
            Assert.That(read, Is.EqualTo(payload));
        }
    }

    [Test]
    public async Task Consecutive_messages_are_read_in_order_then_null_at_end()
    {
        using var stream = new MemoryStream();
        await MessageFraming.WriteAsync(stream, "first"u8.ToArray());
        await MessageFraming.WriteAsync(stream, "second"u8.ToArray());
        stream.Position = 0;

        var first = await MessageFraming.ReadAsync(stream, MaxSize);
        var second = await MessageFraming.ReadAsync(stream, MaxSize);
        var end = await MessageFraming.ReadAsync(stream, MaxSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo("first"u8.ToArray()));
            Assert.That(second, Is.EqualTo("second"u8.ToArray()));
            Assert.That(end, Is.Null);
        }
    }

    [Test]
    public void Truncated_header_throws()
    {
        using var stream = new MemoryStream([0x05, 0x00]);

        Assert.That(async () => await MessageFraming.ReadAsync(stream, MaxSize), Throws.InstanceOf<EndOfStreamException>());
    }

    [Test]
    public void Truncated_payload_throws()
    {
        using var stream = new MemoryStream([0x05, 0x00, 0x00, 0x00, 0x01, 0x02]);

        Assert.That(async () => await MessageFraming.ReadAsync(stream, MaxSize), Throws.InstanceOf<EndOfStreamException>());
    }

    [Test]
    public void Oversized_message_is_rejected_before_allocation()
    {
        using var stream = new MemoryStream([0xFF, 0xFF, 0xFF, 0xFF]);

        Assert.That(async () => await MessageFraming.ReadAsync(stream, MaxSize), Throws.InstanceOf<InvalidDataException>());
    }
}
