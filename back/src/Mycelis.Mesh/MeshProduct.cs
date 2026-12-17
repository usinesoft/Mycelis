using System.Text;

namespace Mycelis.Mesh;

/// <summary>
/// What a product built on the mesh plugs into every node (<see cref="MeshNode"/>'s <c>product</c> argument). Both
/// hooks run on the master of the collection concerned, which is Ready (caught up), so they see its latest data.
/// <list type="bullet">
/// <item><see cref="ValidateChange"/> checks a change before the master applies it: the product can refuse what its
/// data model does not allow (the store only checks what it can hold).</item>
/// <item><see cref="HandleRequestAsync"/> answers the product's own requests (<see cref="MeshClient.RequestAsync"/>),
/// routed to the master of their collection like data reads.</item>
/// </list>
/// <see cref="PrepareSettings"/> runs on the controller instead, when a collection is added.
/// The node is given to both so they can read local data: <see cref="MeshNode.GetItems"/>,
/// <see cref="MeshNode.GetEntry"/>, <see cref="MeshNode.GetDataVersion"/>. These read this node's copy: the latest
/// for the collection concerned, possibly behind the masters for other collections.
/// </summary>
public abstract class MeshProduct
{
    /// <summary>
    /// Checks <paramref name="change"/> to <paramref name="collection"/> before it is applied, on its master, one change
    /// of the collection at a time. Returns null to accept it, or why it is refused (the caller gets
    /// <see cref="DataChangeStatus.Rejected"/> and the reason). Must not change data or wait on the mesh.
    /// </summary>
    public virtual string? ValidateChange(MeshNode node, string collection, DataChange change) => null;

    /// <summary>
    /// Checks the settings a new collection is added with (<see cref="CollectionChange.Settings"/>, null when none were
    /// given) and returns them as they are to be kept: complete, with this node's defaults filled in, so that every node
    /// creates the collection's store from the same settings whatever its own configuration. Runs on the controller,
    /// before the change is proposed. Throw <see cref="ArgumentException"/> or <see cref="FormatException"/> to refuse
    /// them: the caller gets <see cref="CollectionChangeStatus.InvalidSettings"/> and the exception's message. The
    /// default keeps them as given.
    /// </summary>
    public virtual string? PrepareSettings(MeshNode node, string collection, string? settings) => settings;

    /// <summary>
    /// Answers a product request on the master of <see cref="ProductRequest.Collection"/>. An exception becomes
    /// <see cref="ProductStatus.Failed"/> with its message. Read data with the node's local reads: calling a routed
    /// method of the node (<c>GetAllAsync</c> and so on) for the same collection is allowed but needless.
    /// </summary>
    public virtual Task<ProductReply> HandleRequestAsync(MeshNode node, ProductRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(ProductReply.UnknownOperation);
}

/// <summary>A product's request: routed to the master of <paramref name="Collection"/>, which runs the operation.</summary>
/// <param name="Operation">The product's name for what to do (not empty).</param>
/// <param name="Body">The operation's arguments, in the product's own format.</param>
public sealed record ProductRequest(string Collection, string Operation, byte[] Body);

/// <summary>Status of a product request.</summary>
public enum ProductStatus : byte
{
    /// <summary>The product answered; the body is its answer.</summary>
    Done = 0,

    /// <summary>No collection has that name.</summary>
    UnknownCollection = 1,

    /// <summary>The node the request was routed to is not (or no longer, or not ready as) the collection's master.</summary>
    NotMaster = 2,

    /// <summary>The master is not connected to the node that received the request, or did not answer in time.</summary>
    Unreachable = 3,

    /// <summary>The answer would exceed <c>MaxMessageSize</c>.</summary>
    TooLarge = 4,

    /// <summary>No product on the master, or it does not know the operation.</summary>
    UnknownOperation = 5,

    /// <summary>The product could not do it; the body is the reason (UTF-8).</summary>
    Failed = 6,
}

/// <summary>What <see cref="MeshProduct.HandleRequestAsync"/> answers.</summary>
public sealed record ProductReply(ProductStatus Status, byte[] Body)
{
    public static ProductReply UnknownOperation { get; } = new(ProductStatus.UnknownOperation, []);

    public static ProductReply Done(byte[] body) => new(ProductStatus.Done, body);

    public static ProductReply Failed(string reason) => new(ProductStatus.Failed, Encoding.UTF8.GetBytes(reason));
}

/// <param name="Version">The collection's data version on the master when the request was handled.</param>
/// <param name="Master">The collection's master as seen by the node that received the request, when known.</param>
/// <param name="Body">The product's answer, or for <see cref="ProductStatus.Failed"/> the reason.</param>
public sealed record ProductResult(ProductStatus Status, long Version, NodeAddress? Master, byte[] Body)
{
    /// <summary>The reason of a <see cref="ProductStatus.Failed"/> result, else null.</summary>
    public string? Error => Status == ProductStatus.Failed ? Encoding.UTF8.GetString(Body) : null;
}
