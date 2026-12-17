using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Mycelis.Cache;

/// <summary>
/// The settings of one cache collection, kept in the mesh metadata (<see cref="Mycelis.Mesh.MeshMetadata.SettingsOf"/>)
/// as JSON: <c>{"keys":4}</c>. Given when the collection is added; what is left out takes the controller's defaults
/// (<see cref="CacheProduct.PrepareSettings"/>), so every node creates the store alike.
/// </summary>
/// <param name="Keys">Keys per item (key 0 unique), 1 to <see cref="MaxKeys"/>.</param>
public sealed record CacheSettings(int Keys)
{
    /// <summary>Most keys per item.</summary>
    public const int MaxKeys = 64;

    /// <summary>The settings as kept in the metadata: compact JSON, every setting written.</summary>
    public string ToJson() => string.Create(CultureInfo.InvariantCulture, $"{{\"keys\":{Keys}}}");

    /// <summary>
    /// Reads <paramref name="json"/> (null or blank: no settings given); what is missing comes from
    /// <paramref name="defaults"/>.
    /// </summary>
    /// <exception cref="FormatException">Not a JSON object, an unknown setting, or a value out of range.</exception>
    public static CacheSettings Parse(string? json, CacheSettings defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        if (string.IsNullOrWhiteSpace(json))
        {
            return defaults;
        }

        var keys = defaults.Keys;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw new FormatException("Cache settings are a JSON object, such as {\"keys\": 3}.");
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                switch (name)
                {
                    case "keys":
                        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out keys) || keys < 1 || keys > MaxKeys)
                        {
                            throw new FormatException($"\"keys\" is a whole number from 1 to {MaxKeys}.");
                        }

                        break;

                    default:
                        throw new FormatException($"Unknown cache setting \"{name}\" (known: keys).");
                }
            }

            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            {
                throw new FormatException("Cache settings are one JSON object.");
            }
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Cache settings are not valid JSON: {ex.Message}", ex);
        }

        return new CacheSettings(keys);
    }
}
