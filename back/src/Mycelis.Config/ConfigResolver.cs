using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mycelis.Mesh;

namespace Mycelis.Config;

/// <summary>
/// Resolves the references of configuration values (<see cref="ConfigTemplate"/>), across collections, recursively.
/// Each collection is read once, as one snapshot, so a resolution sees every collection at a single version
/// (<see cref="Versions"/>). A reference may go through another reference (<c>{{ a.b.c }}</c> where <c>a.b</c> is
/// itself <c>{{ x.y }}</c>). Problems (unknown collection, key or path, a reference to itself) are collected in
/// <see cref="Errors"/> and the value concerned becomes null, so one resolution reports them all.
/// </summary>
/// <param name="source">A collection's items and version, or null if there is no such collection.</param>
public sealed class ConfigResolver(Func<string, CollectionSnapshot?> source)
{
    private readonly Dictionary<string, (long Version, Dictionary<string, DataEntry> Items)?> collections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode?> resolved = new(StringComparer.Ordinal);
    private readonly HashSet<string> inProgress = new(StringComparer.Ordinal);
    private readonly List<string> errors = [];

    /// <summary>Every problem found, as "location: problem".</summary>
    public IReadOnlyList<string> Errors => errors;

    /// <summary>The version of every collection read.</summary>
    public IReadOnlyDictionary<string, long> Versions =>
        collections.Where(c => c.Value is not null).ToDictionary(c => c.Key, c => c.Value!.Value.Version, StringComparer.Ordinal);

    /// <summary>The whole document of <paramref name="collection"/>, resolved, in document order; null if there is no such collection.</summary>
    public JsonObject? ResolveCollection(string collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        if (Load(collection) is not { } items)
        {
            errors.Add($"{collection}: no such collection");
            return null;
        }

        var document = new JsonObject();
        foreach (var entry in ConfigDocument.Ordered(items.Values))
        {
            var path = ReferencePath.Of(collection, entry.Key);
            document[entry.Key] = Lookup(path, path.Text);
        }

        return document;
    }

    /// <summary>
    /// The version of <paramref name="collection"/> and of every collection its values refer to, directly or through
    /// the values of those collections; collections that do not exist are left out. A superset of what resolving the
    /// collection reads (every value of a referenced collection counts, not only the referenced ones), and far cheaper:
    /// if none of these versions changed, neither did the resolution.
    /// </summary>
    public static IReadOnlyDictionary<string, long> DependencyVersions(Func<string, CollectionSnapshot?> source, string collection)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(collection);
        var versions = new Dictionary<string, long>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal) { collection };
        var pending = new Queue<string>([collection]);
        while (pending.TryDequeue(out var name))
        {
            if (source(name) is not { } snapshot)
            {
                continue;
            }

            versions[name] = snapshot.Version;
            foreach (var item in snapshot.Items.Select(e => e.Item).OfType<DataItem>())
            {
                foreach (var referenced in ReferencedCollections(item.Value))
                {
                    if (seen.Add(referenced))
                    {
                        pending.Enqueue(referenced);
                    }
                }
            }
        }

        return versions;
    }

    /// <summary>The collections the references in a stored value name; an invalid value or reference names none.</summary>
    private static List<string> ReferencedCollections(byte[] json)
    {
        List<string> names = [];
        try
        {
            using var document = JsonDocument.Parse(json);
            Visit(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            // Stored values passed validation; anything else references nothing we could follow.
        }

        return names;

        void Visit(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        Visit(property.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var child in element.EnumerateArray())
                    {
                        Visit(child);
                    }

                    break;
                case JsonValueKind.String when ConfigTemplate.Parse(element.GetString()!) is { } parts:
                    names.AddRange(parts.Select(p => p.Reference?.Collection).OfType<string>());
                    break;
            }
        }
    }

    /// <summary>The value of <paramref name="key"/> in <paramref name="collection"/>, resolved.</summary>
    public JsonNode? ResolveKey(string collection, string key)
    {
        var path = ReferencePath.Of(collection, key);
        return Lookup(path, path.Text);
    }

    private Dictionary<string, DataEntry>? Load(string collection)
    {
        if (!collections.TryGetValue(collection, out var loaded))
        {
            loaded = source(collection) is { } snapshot
                ? (snapshot.Version, snapshot.Items.Where(e => !e.IsDeleted).ToDictionary(e => e.Key, StringComparer.Ordinal))
                : null;
            collections[collection] = loaded;
        }

        return loaded?.Items;
    }

    /// <summary>The resolved value at <paramref name="path"/>, referenced from <paramref name="from"/>.</summary>
    private JsonNode? Lookup(ReferencePath path, string from)
    {
        if (resolved.TryGetValue(path.Text, out var done))
        {
            return done?.DeepClone();
        }

        if (!inProgress.Add(path.Text))
        {
            errors.Add($"{from}: '{path}' refers back to itself");
            return null;
        }

        try
        {
            if (Load(path.Collection) is not { } items)
            {
                errors.Add($"{from}: no collection '{path.Collection}'");
                return null;
            }

            if (!items.TryGetValue(path.Key, out var entry))
            {
                errors.Add($"{from}: '{path.Collection}' has no key '{path.Key}'");
                return null;
            }

            var node = JsonNode.Parse(entry.Item!.Value);
            for (var i = 2; i < path.Segments.Count; i++)
            {
                node = Expand(node, path.Text);
                var segment = path.Segments[i];
                JsonNode? child = null;
                var found = segment.Name is { } name
                    ? node is JsonObject obj && obj.TryGetPropertyValue(name, out child)
                    : node is JsonArray array && segment.Index < array.Count && (child = array[segment.Index]) is var _;
                if (!found)
                {
                    errors.Add($"{from}: '{path}' does not exist");
                    return null;
                }

                node = child;
            }

            var value = Resolve(node?.DeepClone(), path.Text);
            resolved[path.Text] = value;
            return value?.DeepClone();
        }
        finally
        {
            inProgress.Remove(path.Text);
        }
    }

    /// <summary>On the way down a path: a string that is exactly a reference stands for the referenced value.</summary>
    private JsonNode? Expand(JsonNode? node, string at) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String
            && Parts(value.GetValue<string>(), at) is { } parts && ConfigTemplate.WholeReference(parts) is { } reference
            ? Lookup(reference, at)
            : node;

    /// <summary>A copy of <paramref name="node"/> (found at <paramref name="at"/>) with every reference replaced.</summary>
    private JsonNode? Resolve(JsonNode? node, string at)
    {
        switch (node)
        {
            case JsonObject obj:
                var resolvedObject = new JsonObject();
                foreach (var (name, child) in obj)
                {
                    resolvedObject[name] = Resolve(child, $"{at}.{name}");
                }

                return resolvedObject;

            case JsonArray array:
                var resolvedArray = new JsonArray();
                for (var i = 0; i < array.Count; i++)
                {
                    resolvedArray.Add(Resolve(array[i], $"{at}[{i}]"));
                }

                return resolvedArray;

            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>();
                if (Parts(text, at) is not { } parts)
                {
                    return JsonValue.Create(text);
                }

                if (ConfigTemplate.WholeReference(parts) is { } whole)
                {
                    return Lookup(whole, at);
                }

                var result = new StringBuilder();
                foreach (var part in parts)
                {
                    result.Append(part.Reference is null ? part.Literal : Text(Lookup(part.Reference, at)));
                }

                return JsonValue.Create(result.ToString());

            default:
                return node?.DeepClone();
        }
    }

    private IReadOnlyList<TemplatePart>? Parts(string text, string at)
    {
        try
        {
            return ConfigTemplate.Parse(text);
        }
        catch (FormatException e)
        {
            errors.Add($"{at}: {e.Message}");
            return null;
        }
    }

    /// <summary>A value inside a string: a string as is, null as nothing, anything else as compact JSON.</summary>
    private static string Text(JsonNode? node) =>
        node switch
        {
            null => "",
            JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
            _ => Encoding.UTF8.GetString(ToJson(node, indented: false)),
        };

    internal static byte[] ToJson(JsonNode? node, bool indented)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, indented ? ConfigDocument.Indented : ConfigDocument.CompactWriting))
        {
            if (node is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                node.WriteTo(writer);
            }
        }

        return stream.ToArray();
    }
}
