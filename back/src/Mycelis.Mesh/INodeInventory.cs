namespace Mycelis.Mesh;

/// <summary>The complete list of nodes known at the moment.</summary>
public interface INodeInventory
{
    /// <summary>Known nodes, sorted (see <see cref="NodeAddress.CompareTo"/>) and without duplicates.</summary>
    IReadOnlyList<NodeAddress> Nodes { get; }

    /// <summary>
    /// The nodes that can only open connections (<see cref="NodeEndpointOptions.OutboundOnly"/>): they connect to every
    /// other node, nobody connects to them, and two of them are never connected.
    /// </summary>
    IReadOnlySet<NodeAddress> OutboundOnly => System.Collections.Frozen.FrozenSet<NodeAddress>.Empty;

    /// <summary>Raised when <see cref="Nodes"/> changes; the mesh then recomputes ranks and connections.</summary>
    event EventHandler? Changed;
}

/// <summary>Fixed inventory, typically built from the configuration file.</summary>
public sealed class StaticNodeInventory : INodeInventory
{
    /// <param name="outboundOnly">Nodes of <paramref name="nodes"/> that can only open connections.</param>
    public StaticNodeInventory(IEnumerable<NodeAddress> nodes, IEnumerable<NodeAddress>? outboundOnly = null)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        Nodes = [.. nodes.Distinct().Order()];
        OutboundOnly = (outboundOnly ?? []).Where(Nodes.Contains).ToHashSet();
    }

    public IReadOnlyList<NodeAddress> Nodes { get; }

    public IReadOnlySet<NodeAddress> OutboundOnly { get; }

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

        var list = endpoints.ToList();
        var resolved = await Task.WhenAll(
            list.Select(e => NodeAddressResolver.ResolveAsync(e.Host, e.Port, cancellationToken))).ConfigureAwait(false);

        return new StaticNodeInventory(resolved, resolved.Where((_, i) => list[i].OutboundOnly));
    }
}
