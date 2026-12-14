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

    /// <summary>
    /// Body empty. Answer: <c>{"versions": {collection: version}}</c>, the versions of the collection and of every
    /// collection its references reach (<see cref="ConfigResolver.DependencyVersions"/>): a cheap way to poll for changes.
    /// </summary>
    public const string VersionsOperation = "versions";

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
        if (request.Operation == VersionsOperation)
        {
            return Task.FromResult(ProductReply.Done(SerializeVersions(null, ConfigResolver.DependencyVersions(node.GetSnapshot, request.Collection))));
        }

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

        return Task.FromResult(ProductReply.Done(SerializeVersions(ConfigResolver.ToJson(value, indented: false), resolver.Versions)));
    }

    /// <summary><c>{"value": …, "versions": {…}}</c>, without "value" when <paramref name="value"/> is null.</summary>
    private static byte[] SerializeVersions(byte[]? value, IReadOnlyDictionary<string, long> versions)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, ConfigDocument.CompactWriting))
        {
            writer.WriteStartObject();
            if (value is not null)
            {
                writer.WritePropertyName("value");
                writer.WriteRawValue(value, skipInputValidation: true);
            }

            writer.WriteStartObject("versions");
            foreach (var (collection, version) in versions.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                writer.WriteNumber(collection, version);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }
}
