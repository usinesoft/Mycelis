using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Mycelis.Cache;

/// <summary>
/// The settings of one cache collection, kept in the mesh metadata (<see cref="Mycelis.Mesh.MeshMetadata.SettingsOf"/>)
/// as JSON: <c>{"keys":4}</c>, or with the keys' names <c>{"keys":["id","customer","date"]}</c> (the count is then
/// their number). Given when the collection is added; what is left out takes the controller's defaults
/// (<see cref="CacheProduct.PrepareSettings"/>), so every node creates the store alike.
/// </summary>
/// <param name="Keys">Keys per item (key 0 unique), 1 to <see cref="MaxKeys"/>.</param>
/// <param name="Names">
/// The keys' names in key order, or null: identifiers (a letter or <c>_</c>, then letters, digits or <c>_</c>, at most
/// <see cref="MaxNameLength"/> characters), distinct ignoring case. Clients use them in queries (<c>customer=42</c>).
/// Build named settings with <see cref="Named"/>, which checks them.
/// </param>
public sealed record CacheSettings(int Keys, IReadOnlyList<string>? Names = null)
{
    /// <summary>Most keys per item.</summary>
    public const int MaxKeys = 64;

    /// <summary>Longest key name.</summary>
    public const int MaxNameLength = 64;

    /// <summary>Settings with named keys: their count is the number of names.</summary>
    /// <exception cref="ArgumentException">Not 1 to <see cref="MaxKeys"/> names, an invalid name, or a name twice.</exception>
    public static CacheSettings Named(params IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (CheckNames(names) is { } problem)
        {
            throw new ArgumentException(problem, nameof(names));
        }

        return new CacheSettings(names.Count, [.. names]);
    }

    /// <summary>The index of the key named <paramref name="name"/> (case ignored), or null (also without names).</summary>
    public int? IndexOf(string name)
    {
        if (Names is null)
        {
            return null;
        }

        for (var i = 0; i < Names.Count; i++)
        {
            if (string.Equals(Names[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether these settings and <paramref name="other"/> describe the same keys: same count, and the same names
    /// (case ignored) when both have names.
    /// </summary>
    public bool SameKeys(CacheSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Keys == other.Keys
            && (Names is null || other.Names is null || Names.SequenceEqual(other.Names, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The settings as kept in the metadata: compact JSON, every setting written.</summary>
    public string ToJson() =>
        Names is null
            ? string.Create(CultureInfo.InvariantCulture, $"{{\"keys\":{Keys}}}")
            : $"{{\"keys\":[{string.Join(',', Names.Select(n => $"\"{n}\""))}]}}";

    /// <inheritdoc/>
    public bool Equals(CacheSettings? other) =>
        other is not null && Keys == other.Keys
        && (Names is null ? other.Names is null : other.Names is not null && Names.SequenceEqual(other.Names));

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Keys, Names?.Count ?? -1);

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
        var names = defaults.Names;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw new FormatException("Cache settings are a JSON object, such as {\"keys\": 3} or {\"keys\": [\"id\", \"customer\"]}.");
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                switch (name)
                {
                    case "keys" when reader.TokenType == JsonTokenType.StartArray:
                        var list = new List<string>();
                        while (reader.Read() && reader.TokenType == JsonTokenType.String)
                        {
                            list.Add(reader.GetString()!);
                        }

                        if (reader.TokenType != JsonTokenType.EndArray)
                        {
                            throw new FormatException("\"keys\" is a number or an array of key names (strings).");
                        }

                        if (CheckNames(list) is { } problem)
                        {
                            throw new FormatException(problem);
                        }

                        (keys, names) = (list.Count, list);
                        break;

                    case "keys":
                        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out keys) || keys < 1 || keys > MaxKeys)
                        {
                            throw new FormatException($"\"keys\" is a whole number from 1 to {MaxKeys}, or an array of key names.");
                        }

                        names = null;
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

        return new CacheSettings(keys, names);
    }

    /// <summary>What is wrong with these key names, or null.</summary>
    private static string? CheckNames(IReadOnlyList<string> names)
    {
        if (names.Count is < 1 or > MaxKeys)
        {
            return $"A collection has 1 to {MaxKeys} keys.";
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength || !(char.IsAsciiLetter(name[0]) || name[0] == '_')
                || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return $"Key name '{name}' is not valid: a letter or _, then letters, digits or _, at most {MaxNameLength} characters.";
            }

            if (!seen.Add(name))
            {
                return $"Key name '{name}' is there twice.";
            }
        }

        return null;
    }
}
