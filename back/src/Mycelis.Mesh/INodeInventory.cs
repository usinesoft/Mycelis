namespace Mycelis.Mesh;

/// <summary>The complete list of nodes known at the moment.</summary>
public interface INodeInventory
{
    /// <summary>Known nodes, sorted (see <see cref="NodeAddress.CompareTo"/>) and without duplicates.</summary>
    IReadOnlyList<NodeAddress> Nodes { get; }

    /// <summary>Raised when <see cref="Nodes"/> changes; the mesh then recomputes ranks and connections.</summary>
    event EventHandler? Changed;
}

/// <summary>Fixed inventory, typically built from the configuration file.</summary>
public sealed class StaticNodeInventory : INodeInventory
{
    public StaticNodeInventory(IEnumerable<NodeAddress> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        Nodes = [.. nodes.Distinct().Order()];
    }

    public IReadOnlyList<NodeAddress> Nodes { get; }

    // A static inventory never changes.
    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public static async Task<StaticNodeInventory> ResolveAsync(
        IEnumerable<NodeEndpointOptions> endpoints,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var resolved = await Task.WhenAll(
            endpoints.Select(e => NodeAddressResolver.ResolveAsync(e.Host, e.Port, cancellationToken))).ConfigureAwait(false);

        return new StaticNodeInventory(resolved);
    }
}
