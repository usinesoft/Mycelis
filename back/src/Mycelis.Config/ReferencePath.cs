using System.Globalization;
using System.Text;

namespace Mycelis.Config;

/// <summary>One step of a reference path: a property name, or an array index (<see cref="Name"/> null).</summary>
public readonly record struct PathSegment(string? Name, int Index)
{
    public static PathSegment Property(string name) => new(name, -1);

    public static PathSegment Element(int index) => new(null, index);
}

/// <summary>
/// The target of a reference, written as in Jinja: <c>collection.key.property[0]</c>. The first segment names the
/// collection, the second the key (a top-level property of the collection's document), the others go down into the
/// value. A segment that is not a simple name (spaces, dots, brackets, braces, quotes) is written in brackets and
/// quotes: <c>['my orders'].key</c>. A number in brackets is an array index.
/// </summary>
public sealed class ReferencePath
{
    private ReferencePath(IReadOnlyList<PathSegment> segments)
    {
        Segments = segments;
        Text = Format(segments);
    }

    /// <summary>Every segment: the collection, the key, then the steps into the value.</summary>
    public IReadOnlyList<PathSegment> Segments { get; }

    public string Collection => Segments[0].Name!;

    public string Key => Segments[1].Name!;

    /// <summary>The path in its canonical form.</summary>
    public string Text { get; }

    public override string ToString() => Text;

    /// <summary>A path to <paramref name="collection"/>.<paramref name="key"/>, then <paramref name="rest"/>.</summary>
    public static ReferencePath Of(string collection, string key, params IEnumerable<PathSegment> rest) =>
        new([PathSegment.Property(collection), PathSegment.Property(key), .. rest]);

    /// <exception cref="FormatException">Not a valid path, or fewer than a collection and a key.</exception>
    public static ReferencePath Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<PathSegment> segments = [];
        var i = 0;
        segments.Add(text.StartsWith('[') ? Bracket(text, ref i) : Name(text, ref i));
        while (i < text.Length)
        {
            if (text[i] == '.')
            {
                i++;
                segments.Add(Name(text, ref i));
            }
            else if (text[i] == '[')
            {
                segments.Add(Bracket(text, ref i));
            }
            else
            {
                throw new FormatException($"Unexpected '{text[i]}' in reference '{text}'.");
            }
        }

        if (segments.Count < 2 || segments[0].Name is null || segments[1].Name is null)
        {
            throw new FormatException($"Reference '{text}' must name a collection and a key: collection.key.");
        }

        return new ReferencePath(segments);
    }

    private static bool IsNameChar(char c) => !char.IsWhiteSpace(c) && c is not ('.' or '[' or ']' or '{' or '}' or '\'' or '"');

    private static PathSegment Name(string text, ref int i)
    {
        var start = i;
        while (i < text.Length && IsNameChar(text[i]))
        {
            i++;
        }

        return i > start
            ? PathSegment.Property(text[start..i])
            : throw new FormatException($"A name is missing at position {start + 1} of reference '{text}'.");
    }

    private static PathSegment Bracket(string text, ref int i)
    {
        i++; // '['
        SkipSpaces(text, ref i);
        PathSegment segment;
        if (i < text.Length && text[i] is '\'' or '"')
        {
            var quote = text[i];
            var end = text.IndexOf(quote, i + 1);
            if (end < 0)
            {
                throw new FormatException($"Unclosed quote in reference '{text}'.");
            }

            segment = PathSegment.Property(text[(i + 1)..end]);
            i = end + 1;
        }
        else
        {
            var start = i;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                i++;
            }

            if (i == start || !int.TryParse(text.AsSpan(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            {
                throw new FormatException($"Expected a quoted name or an index in brackets in reference '{text}'.");
            }

            segment = PathSegment.Element(index);
        }

        SkipSpaces(text, ref i);
        if (i >= text.Length || text[i] != ']')
        {
            throw new FormatException($"Expected ']' in reference '{text}'.");
        }

        i++;
        return segment;
    }

    private static void SkipSpaces(string text, ref int i)
    {
        while (i < text.Length && text[i] == ' ')
        {
            i++;
        }
    }

    private static string Format(IReadOnlyList<PathSegment> segments)
    {
        var text = new StringBuilder();
        foreach (var segment in segments)
        {
            if (segment.Name is null)
            {
                text.Append(CultureInfo.InvariantCulture, $"[{segment.Index}]");
            }
            else if (segment.Name.Length > 0 && segment.Name.All(IsNameChar))
            {
                text.Append(text.Length > 0 ? "." : "").Append(segment.Name);
            }
            else
            {
                text.Append(segment.Name.Contains('\'', StringComparison.Ordinal) ? $"[\"{segment.Name}\"]" : $"['{segment.Name}']");
            }
        }

        return text.ToString();
    }
}

/// <summary>A piece of a string value: literal text, or a reference.</summary>
public sealed record TemplatePart(string? Literal, ReferencePath? Reference);

/// <summary>
/// References in string values: <c>{{ path }}</c> (see <see cref="ReferencePath"/>), any number per string. A string
/// that is exactly one reference (spaces around allowed) takes the referenced value whole, with its JSON type; in any
/// other string each reference is replaced by its text (a string as is, null as nothing, anything else as compact
/// JSON). There is no escape for a literal <c>{{</c>.
/// </summary>
public static class ConfigTemplate
{
    /// <summary>The parts of <paramref name="value"/>, or null if it holds no reference.</summary>
    /// <exception cref="FormatException">A <c>{{</c> without <c>}}</c>, an empty reference, or an invalid path.</exception>
    public static IReadOnlyList<TemplatePart>? Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!value.Contains("{{", StringComparison.Ordinal))
        {
            return null;
        }

        List<TemplatePart> parts = [];
        var i = 0;
        while (i < value.Length)
        {
            var open = value.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0)
            {
                parts.Add(new TemplatePart(value[i..], null));
                break;
            }

            var close = value.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                throw new FormatException($"'{{{{' without '}}}}' in \"{value}\".");
            }

            if (open > i)
            {
                parts.Add(new TemplatePart(value[i..open], null));
            }

            var inner = value[(open + 2)..close].Trim();
            if (inner.Length == 0)
            {
                throw new FormatException($"Empty reference in \"{value}\".");
            }

            parts.Add(new TemplatePart(null, ReferencePath.Parse(inner)));
            i = close + 2;
        }

        return parts;
    }

    /// <summary>The reference, when <paramref name="parts"/> are one reference with at most spaces around it.</summary>
    public static ReferencePath? WholeReference(IReadOnlyList<TemplatePart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var references = parts.Where(p => p.Reference is not null).ToList();
        return references.Count == 1 && parts.All(p => p.Reference is not null || string.IsNullOrWhiteSpace(p.Literal))
            ? references[0].Reference
            : null;
    }
}
