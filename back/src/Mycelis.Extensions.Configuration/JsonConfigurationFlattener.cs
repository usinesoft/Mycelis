using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Mycelis.Extensions.Configuration;

/// <summary>
/// Turns a JSON object into configuration keys exactly as the .NET JSON file provider does: <c>a:b</c> for nested
/// properties, <c>a:0</c> for array elements, values as text (<see cref="JsonElement.ToString"/>), JSON null as a null
/// value, an empty object as a key with a null value and an empty array as a key with an empty string (all as that
/// provider does; a test compares both).
/// </summary>
internal static class JsonConfigurationFlattener
{
    /// <exception cref="FormatException">The root is not an object, or two keys differ only by case (configuration keys ignore case).</exception>
    public static Dictionary<string, string?> Flatten(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"A configuration document must be a JSON object, not {root.ValueKind}.");
        }

        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        VisitObject(root, null, data);
        return data;
    }

    private static void VisitObject(JsonElement element, string? path, Dictionary<string, string?> data)
    {
        var empty = true;
        foreach (var property in element.EnumerateObject())
        {
            empty = false;
            Visit(property.Value, Combine(path, property.Name), data);
        }

        if (empty && path is not null)
        {
            data[path] = null;
        }
    }

    private static void VisitArray(JsonElement element, string path, Dictionary<string, string?> data)
    {
        var index = 0;
        foreach (var child in element.EnumerateArray())
        {
            Visit(child, Combine(path, index.ToString(System.Globalization.CultureInfo.InvariantCulture)), data);
            index++;
        }

        if (index == 0)
        {
            data[path] = string.Empty;
        }
    }

    private static void Visit(JsonElement element, string path, Dictionary<string, string?> data)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                VisitObject(element, path, data);
                break;
            case JsonValueKind.Array:
                VisitArray(element, path, data);
                break;
            default:
                if (!data.TryAdd(path, element.ValueKind == JsonValueKind.Null ? null : element.ToString()))
                {
                    throw new FormatException($"Configuration key '{path}' appears twice (keys ignore case).");
                }

                break;
        }
    }

    private static string Combine(string? path, string key) => path is null ? key : ConfigurationPath.Combine(path, key);
}
