using System.Net;

namespace Mycelis.Mesh.Tests;

public class NodeAddressTests
{
    [Test]
    public void Nodes_are_sorted_by_ip_then_port()
    {
        NodeAddress[] nodes =
        [
            NodeAddress.Parse("127.0.0.1:5002"),
            NodeAddress.Parse("10.0.0.1:9000"),
            NodeAddress.Parse("127.0.0.1:5001"),
        ];

        Assert.That(nodes.Order().Select(n => n.ToString()), Is.EqualTo(new[] { "10.0.0.1:9000", "127.0.0.1:5001", "127.0.0.1:5002" }));
    }

    [Test]
    public void Ip_comparison_is_numeric_not_textual()
    {
        Assert.That(NodeAddress.Parse("10.0.0.2:1"), Is.LessThan(NodeAddress.Parse("10.0.0.10:1")));
    }

    [Test]
    public void Ipv4_sorts_before_ipv6()
    {
        Assert.That(NodeAddress.Parse("255.255.255.255:1"), Is.LessThan(NodeAddress.Parse("[::1]:1")));
    }

    [TestCase("127.0.0.1:6100")]
    [TestCase("[::1]:6100")]
    [TestCase("[fe80::1]:65535")]
    public void Parse_and_ToString_round_trip(string text)
    {
        Assert.That(NodeAddress.Parse(text).ToString(), Is.EqualTo(text));
    }

    [TestCase("")]
    [TestCase("localhost:80")]
    [TestCase("127.0.0.1")]
    [TestCase("127.0.0.1:0")]
    [TestCase("127.0.0.1:70000")]
    public void TryParse_rejects_invalid_text(string text)
    {
        Assert.That(NodeAddress.TryParse(text, out _), Is.False);
    }

    [TestCase(0)]
    [TestCase(65536)]
    public void Constructor_rejects_invalid_port(int port)
    {
        Assert.That(() => new NodeAddress(IPAddress.Loopback, port), Throws.InstanceOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Ipv4_mapped_ipv6_is_normalized_to_ipv4()
    {
        var mapped = new NodeAddress(IPAddress.Loopback.MapToIPv6(), 80);

        Assert.That(mapped, Is.EqualTo(new NodeAddress(IPAddress.Loopback, 80)));
    }

    [Test]
    public void Equal_addresses_have_equal_hash_codes()
    {
        var a = NodeAddress.Parse("192.168.1.10:6100");
        var b = new NodeAddress(IPAddress.Parse("192.168.1.10"), 6100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(a, Is.EqualTo(b));
            Assert.That(a.GetHashCode(), Is.EqualTo(b.GetHashCode()));
            Assert.That(a.CompareTo(b), Is.Zero);
        }
    }
}
