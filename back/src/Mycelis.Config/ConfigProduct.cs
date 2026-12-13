using System.Text;
using System.Text.Json;
using Mycelis.Mesh;

namespace Mycelis.Config;

/// <summary>
/// The configuration store's hooks on every node: values must be JSON with well-formed references, and the
/// <see cref="ResolveOperation"/> request resolves a document (or one key) on the collection's master, reading the other
/// collections from that node's copies.
/// </summary>
public sealed class ConfigProduct : MeshProduct
{
    /// <summary>Body: empty for the whole document, or a key (UTF-8). Answer: <c>{"value": …, "versions": {collection: version}}</c>.</summary>
    public const string ResolveOperation = "resolve";

    public override string? ValidateChange(MeshNode node, string collection, DataChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        foreach (var item in change.Operations.Select(o => o.Item).OfType<DataItem>())
        {
            if (item.Indexes.Length > 1)
            {
                return $"'{item.Key}': a configuration value has at most one index (its position).";
            }

            if (ConfigDocument.CheckValue(item.Value) is { } error)
            {
                return $"'{item.Key}': {error}";
            }
        }

        return null;
    }

    public override Task<ProductReply> HandleRequestAsync(MeshNode node, ProductRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Operation != ResolveOperation)
        {
            return Task.FromResult(ProductReply.UnknownOperation);
        }

        var resolver = new ConfigResolver(node.GetSnapshot);
        var value = request.Body.Length == 0
            ? resolver.ResolveCollection(request.Collection)
            : resolver.ResolveKey(request.Collection, Encoding.UTF8.GetString(request.Body));
        if (resolver.Errors.Count > 0)
        {
            return Task.FromResult(ProductReply.Failed(string.Join(Environment.NewLine, resolver.Errors)));
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, ConfigDocument.CompactWriting))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            writer.WriteRawValue(ConfigResolver.ToJson(value, indented: false), skipInputValidation: true);
            writer.WriteStartObject("versions");
            foreach (var (collection, version) in resolver.Versions.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                writer.WriteNumber(collection, version);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Task.FromResult(ProductReply.Done(stream.ToArray()));
    }
}
