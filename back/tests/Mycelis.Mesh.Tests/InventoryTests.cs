using System.Net;

namespace Mycelis.Mesh.Tests;

public class InventoryTests
{
    [Test]
    public async Task Ip_literal_is_used_as_is()
    {
        var address = await NodeAddressResolver.ResolveAsync("192.168.0.7", 6100);

        Assert.That(address, Is.EqualTo(NodeAddress.Parse("192.168.0.7:6100")));
    }

    [Test]
    public async Task Host_name_is_resolved_to_ipv4_when_available()
    {
        var address = await NodeAddressResolver.ResolveAsync("localhost", 6100);

        Assert.That(address.Address, Is.EqualTo(IPAddress.Loopback));
    }

    [Test]
    public async Task Static_inventory_is_resolved_sorted_and_distinct()
    {
        var inventory = await StaticNodeInventory.ResolveAsync(
        [
            new NodeEndpointOptions { Host = "127.0.0.1", Port = 6102 },
            new NodeEndpointOptions { Host = "localhost", Port = 6100 },
            new NodeEndpointOptions { Host = "127.0.0.1", Port = 6100 },
        ]);

        Assert.That(inventory.Nodes.Select(n => n.ToString()), Is.EqualTo(new[] { "127.0.0.1:6100", "127.0.0.1:6102" }));
    }

    [Test]
    public void Handshake_round_trips()
    {
        var sender = NodeAddress.Parse("[::1]:6100");

        Assert.That(Handshake.TryParse(Handshake.Create(sender), out var parsed) ? parsed : null, Is.EqualTo(sender));
    }

    [Test]
    public void Handshake_without_magic_is_rejected()
    {
        Assert.That(Handshake.TryParse("127.0.0.1:6100"u8, out _), Is.False);
    }
}
