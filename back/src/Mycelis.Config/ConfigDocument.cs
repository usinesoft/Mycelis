using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Mycelis.Mesh;

namespace Mycelis.Config;

/// <summary>
/// A collection as a JSON document. The document is an object; each of its top-level properties is one data item:
/// key = property name, value = the property's value as compact JSON (UTF-8), <c>Indexes[0]</c> = its position in the
/// document. Items without a position (set one by one) come after, in the order they were added (their version).
/// </summary>
public static class ConfigDocument
{
    /// <summary>How the product writes JSON: quotes and non-ASCII letters stay readable (not \u0022).</summary>
    internal static readonly JsonWriterOptions CompactWriting = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static readonly JsonWriterOptions Indented = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = true };

    private static readonly JsonDocumentOptions Strict = new() { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false };

    /// <summary>The items of a document, for a feed.</summary>
    /// <exception cref="FormatException">Not a JSON object, a property name given twice, or an invalid reference.</exception>
    public static IReadOnlyList<DataItem> Split(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = Parse(Encoding.UTF8.GetBytes(json));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"A configuration document is a JSON object, not {document.RootElement.ValueKind}.");
        }

        Check(document.RootElement, "");
        return [.. document.RootElement.EnumerateObject().Select((property, i) => new DataItem(property.Name, [i], Compact(property.Value)))];
    }

    /// <summary>The document made of <paramref name="entries"/> (in document order), indented, ending with a new line.</summary>
    public static string Join(IEnumerable<DataEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Indented))
        {
            writer.WriteStartObject();
            foreach (var entry in Ordered(entries))
            {
                writer.WritePropertyName(entry.Key);
                using var value = JsonDocument.Parse(entry.Item!.Value);
                value.RootElement.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + Environment.NewLine;
    }

    /// <summary>Items (not delete markers) in document order: by position, then the ones without one by version, then key.</summary>
    public static IReadOnlyList<DataEntry> Ordered(IEnumerable<DataEntry> entries) =>
        [.. entries.Where(e => !e.IsDeleted)
            .OrderBy(e => e.Item!.Indexes.Length > 0 ? e.Item.Indexes[0] : long.MaxValue)
            .ThenBy(e => e.Version)
            .ThenBy(e => e.Key, StringComparer.Ordinal)];

    /// <summary>A stored value (compact JSON) indented, for people.</summary>
    public static string Indent(ReadOnlySpan<byte> value)
    {
        using var document = JsonDocument.Parse(value.ToArray());
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Indented))
        {
            document.RootElement.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>A JSON value as compact UTF-8.</summary>
    public static byte[] Compact(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, CompactWriting))
        {
            value.WriteTo(writer);
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Parses a value typed by a person: JSON if it is valid JSON; otherwise, unless it looks like JSON (starts with
    /// <c>{</c> but not <c>{{</c>, <c>[</c> or <c>"</c>), the text as a JSON string. Returns the compact JSON.
    /// </summary>
    /// <exception cref="FormatException">It looks like JSON but is not valid, or holds an invalid reference.</exception>
    public static byte[] ParseValue(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] json;
        try
        {
            using var document = Parse(Encoding.UTF8.GetBytes(text));
            json = Compact(document.RootElement);
        }
        catch (FormatException) when (!LooksLikeJson(text.TrimStart()))
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, CompactWriting))
            {
                writer.WriteStringValue(text);
            }

            json = stream.ToArray();
        }

        return CheckValue(json) is { } error ? throw new FormatException(error) : json;
    }

    // A reference ({{ … }}) starts with '{' but is text.
    private static bool LooksLikeJson(string text) =>
        text is ['[' or '"', ..] || (text is ['{', ..] && !text.StartsWith("{{", StringComparison.Ordinal));

    /// <summary>
    /// Why <paramref name="value"/> can not be stored as a configuration value, or null: it must be one JSON value, with
    /// no property name twice in an object and valid references in its strings.
    /// </summary>
    public static string? CheckValue(ReadOnlySpan<byte> value)
    {
        try
        {
            using var document = Parse(value.ToArray());
            Check(document.RootElement, "");
            return null;
        }
        catch (FormatException e)
        {
            return e.Message;
        }
    }

    private static JsonDocument Parse(byte[] json)
    {
        try
        {
            return JsonDocument.Parse(json, Strict);
        }
        catch (JsonException e)
        {
            throw new FormatException($"Not valid JSON: {e.Message}", e);
        }
    }

    private static void Check(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                HashSet<string> names = new(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    var at = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
                    if (!names.Add(property.Name))
                    {
                        throw new FormatException($"'{at}' is given twice.");
                    }

                    Check(property.Value, at);
                }

                break;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Check(item, $"{path}[{index++}]");
                }

                break;

            case JsonValueKind.String:
                try
                {
                    ConfigTemplate.Parse(element.GetString()!);
                }
                catch (FormatException e)
                {
                    throw new FormatException(path.Length == 0 ? e.Message : $"'{path}': {e.Message}", e);
                }

                break;
        }
    }
}
