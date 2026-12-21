using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Mycelis.Cache;

/// <summary>
/// A condition on one key: its value is in [<see cref="From"/>, <see cref="To"/>], both inclusive. Keys are whole
/// numbers, so every bound kind maps to an inclusive one: <c>(a..</c> is <c>[a+1..</c>, an open side is
/// <see cref="long.MinValue"/> or <see cref="long.MaxValue"/>. <see cref="IsEmpty"/> when nothing can match.
/// </summary>
public readonly record struct KeyRange(int KeyIndex, long From, long To)
{
    /// <summary>key = value.</summary>
    public static KeyRange Equal(int keyIndex, long value) => new(keyIndex, value, value);

    /// <summary>key in [from, to].</summary>
    public static KeyRange Between(int keyIndex, long from, long to) => new(keyIndex, from, to);

    /// <summary>key in [from..) or (from..), and (..to] or (..to): null for an open side.</summary>
    public static KeyRange Of(int keyIndex, long? from, bool fromInclusive, long? to, bool toInclusive)
    {
        var low = from ?? long.MinValue;
        var high = to ?? long.MaxValue;
        if (from is not null && !fromInclusive)
        {
            if (low == long.MaxValue)
            {
                return Empty(keyIndex);
            }

            low++;
        }

        if (to is not null && !toInclusive)
        {
            if (high == long.MinValue)
            {
                return Empty(keyIndex);
            }

            high--;
        }

        return new KeyRange(keyIndex, low, high);
    }

    /// <summary>A condition nothing meets.</summary>
    public static KeyRange Empty(int keyIndex) => new(keyIndex, long.MaxValue, long.MinValue);

    /// <summary>key ≥ value.</summary>
    public static KeyRange AtLeast(int keyIndex, long value) => new(keyIndex, value, long.MaxValue);

    /// <summary>key &gt; value.</summary>
    public static KeyRange GreaterThan(int keyIndex, long value) => Of(keyIndex, value, false, null, true);

    /// <summary>key ≤ value.</summary>
    public static KeyRange AtMost(int keyIndex, long value) => new(keyIndex, long.MinValue, value);

    /// <summary>key &lt; value.</summary>
    public static KeyRange LessThan(int keyIndex, long value) => Of(keyIndex, null, true, value, false);

    /// <summary>No value can match.</summary>
    public bool IsEmpty => From > To;

    public bool Contains(long value) => value >= From && value <= To;

    /// <summary>The same key, both conditions met.</summary>
    public KeyRange Intersect(KeyRange other) => new(KeyIndex, Math.Max(From, other.From), Math.Min(To, other.To));

    /// <summary>In the query syntax: <c>1=5</c>, <c>1=[5..9]</c>, <c>1=[5..)</c>, <c>1=(..9]</c>, <c>1=(..)</c>.</summary>
    public override string ToString() => ToString(KeyIndex.ToString(CultureInfo.InvariantCulture));

    /// <summary>In the query syntax, with <paramref name="key"/> for the key: <c>day=[5..9]</c>.</summary>
    public string ToString(string key) =>
        IsEmpty ? $"{key}=(0..0)"
        : From == To ? $"{key}={From}"
        : $"{key}={(From == long.MinValue ? "(" : "[" + From.ToString(CultureInfo.InvariantCulture))}..{(To == long.MaxValue ? ")" : To.ToString(CultureInfo.InvariantCulture) + "]")}";
}

/// <summary>
/// A cache query: the items that meet every condition (<see cref="Conditions"/>, on any keys, several on one key
/// intersect), ordered by the key of the first condition (key 0 without conditions), then by internal document
/// number among equal keys, at most <see cref="Limit"/> (0 = all). Without conditions it reads the whole collection.
/// </summary>
/// <remarks>
/// The node walks the index of the condition that matches the fewest items (counted, the walk stopping at the
/// smallest count so far) and checks the others on each item found. When that is the first condition's key, the
/// walk stops at the limit; otherwise every match is collected, then sorted.
/// Text form (<see cref="Parse"/>): conditions separated by commas, spaces or <c>and</c>, each a key index then
/// <c>=value</c>, an interval (<c>[a..b]</c>, <c>(a..b)</c>, <c>[a..)</c>, <c>(..b]</c>; <c>...</c> also separates)
/// or a comparison (<c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c>). For example <c>1=[100..200) 2&gt;=5</c>.
/// </remarks>
public sealed record CacheQuery(IReadOnlyList<KeyRange> Conditions, int Limit = 0)
{
    private const byte Format = 1;

    /// <summary>The whole collection, in key 0 order.</summary>
    public static CacheQuery All { get; } = new([]);

    public CacheQuery(params KeyRange[] conditions)
        : this((IReadOnlyList<KeyRange>)conditions)
    {
    }

    /// <summary>The key the answer is ordered by.</summary>
    public int OrderKey => Conditions.Count == 0 ? 0 : Conditions[0].KeyIndex;

    /// <summary>Whether no item can match (a condition, or the conditions on one key together, empty).</summary>
    public bool IsEmpty =>
        Conditions.GroupBy(c => c.KeyIndex).Any(g => g.Aggregate((a, b) => a.Intersect(b)).IsEmpty);

    /// <summary>This query with another condition.</summary>
    public CacheQuery And(KeyRange condition) => this with { Conditions = [.. Conditions, condition] };

    /// <summary>This query with at most <paramref name="limit"/> items (0 = all).</summary>
    public CacheQuery Take(int limit) => this with { Limit = limit };

    public override string ToString() => ToString(null);

    /// <summary>In the query syntax, keys named by <paramref name="keyNames"/> (by index) where it has them; "(all)" without conditions.</summary>
    public string ToString(IReadOnlyList<string>? keyNames) =>
        (Conditions.Count == 0 ? "(all)" : string.Join(' ', Conditions.Select(c => keyNames is not null && c.KeyIndex < keyNames.Count ? c.ToString(keyNames[c.KeyIndex]) : c.ToString())))
        + (Limit > 0 ? $" limit {Limit}" : "");

    /// <summary>Reads the text form (see <see cref="CacheQuery"/>); throws <see cref="FormatException"/>.</summary>
    public static CacheQuery Parse(string text, int limit = 0) => Parse(text, limit, null);

    /// <summary>
    /// Reads the text form, where a key is its index or a name that <paramref name="keyIndexOf"/> resolves (null if
    /// unknown): <c>customer=5 day=[20000..)</c>. Throws <see cref="FormatException"/>.
    /// </summary>
    public static CacheQuery Parse(string text, int limit, Func<string, int?>? keyIndexOf)
    {
        ArgumentNullException.ThrowIfNull(text);
        var conditions = new List<KeyRange>();
        var at = 0;
        while (true)
        {
            SkipSeparators(text, ref at);
            if (at == text.Length)
            {
                break;
            }

            conditions.Add(ParseCondition(text, ref at, keyIndexOf));
        }

        return new CacheQuery(conditions, limit);
    }

    /// <summary>Serializes the query as the <c>query</c> operation's body.</summary>
    public byte[] ToBody()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(Limit);
        if (Conditions.Count > byte.MaxValue)
        {
            throw new ArgumentException($"A query has at most {byte.MaxValue} conditions.");
        }

        var body = new byte[6 + (17 * Conditions.Count)];
        body[0] = Format;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(1), Limit);
        body[5] = (byte)Conditions.Count;
        var at = 6;
        foreach (var condition in Conditions)
        {
            if ((uint)condition.KeyIndex > byte.MaxValue)
            {
                throw new ArgumentException($"Key index {condition.KeyIndex} is out of range.");
            }

            body[at] = (byte)condition.KeyIndex;
            BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(at + 1), condition.From);
            BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(at + 9), condition.To);
            at += 17;
        }

        return body;
    }

    /// <summary>
    /// Reads a <c>query</c> body: this format, or the first one (key index, from, to, limit: 21 bytes, one condition).
    /// </summary>
    public static bool TryParseBody(ReadOnlySpan<byte> body, [NotNullWhen(true)] out CacheQuery? query)
    {
        query = null;
        if (body.Length == 21)
        {
            var limit = BinaryPrimitives.ReadInt32LittleEndian(body[17..]);
            if (limit >= 0)
            {
                query = new CacheQuery(
                    [new KeyRange(body[0], BinaryPrimitives.ReadInt64LittleEndian(body[1..]), BinaryPrimitives.ReadInt64LittleEndian(body[9..]))],
                    limit);
            }

            return query is not null;
        }

        if (body.Length < 6 || body[0] != Format || body.Length != 6 + (17 * body[5]))
        {
            return false;
        }

        var max = BinaryPrimitives.ReadInt32LittleEndian(body[1..]);
        if (max < 0)
        {
            return false;
        }

        var conditions = new KeyRange[body[5]];
        for (int i = 0, at = 6; i < conditions.Length; i++, at += 17)
        {
            conditions[i] = new KeyRange(
                body[at], BinaryPrimitives.ReadInt64LittleEndian(body[(at + 1)..]), BinaryPrimitives.ReadInt64LittleEndian(body[(at + 9)..]));
        }

        query = new CacheQuery(conditions, max);
        return true;
    }

    private static KeyRange ParseCondition(string text, ref int at, Func<string, int?>? keyIndexOf)
    {
        var start = at;
        int keyIndex;
        if (keyIndexOf is not null && (char.IsAsciiLetter(text[at]) || text[at] == '_'))
        {
            while (at < text.Length && (char.IsAsciiLetterOrDigit(text[at]) || text[at] == '_'))
            {
                at++;
            }

            var name = text[start..at];
            keyIndex = keyIndexOf(name) ?? throw new FormatException($"Unknown key '{name}' at position {start + 1} of the query '{text}'.");
        }
        else
        {
            var number = ParseNumber(text, ref at, keyIndexOf is null ? "a key index" : "a key name or index");
            keyIndex = number is < 0 or > byte.MaxValue ? throw Error(text, start, "a key index from 0 to 255") : (int)number;
        }

        SkipSpaces(text, ref at);
        if (Take(text, ref at, ">="))
        {
            return KeyRange.AtLeast(keyIndex, ParseValue(text, ref at));
        }

        if (Take(text, ref at, "<="))
        {
            return KeyRange.AtMost(keyIndex, ParseValue(text, ref at));
        }

        if (Take(text, ref at, ">"))
        {
            return KeyRange.GreaterThan(keyIndex, ParseValue(text, ref at));
        }

        if (Take(text, ref at, "<"))
        {
            return KeyRange.LessThan(keyIndex, ParseValue(text, ref at));
        }

        if (!Take(text, ref at, "="))
        {
            throw Error(text, at, "=, <, <=, > or >=");
        }

        SkipSpaces(text, ref at);
        if (at == text.Length || text[at] is not ('[' or '('))
        {
            return KeyRange.Equal(keyIndex, ParseValue(text, ref at));
        }

        var fromInclusive = text[at++] == '[';
        SkipSpaces(text, ref at);
        long? from = at < text.Length && text[at] != '.' ? ParseNumber(text, ref at, "a value or ..") : null;
        SkipSpaces(text, ref at);
        if (!Take(text, ref at, ".."))
        {
            throw Error(text, at, "..");
        }

        Take(text, ref at, ".");
        SkipSpaces(text, ref at);
        long? to = at < text.Length && text[at] is not (']' or ')') ? ParseNumber(text, ref at, "a value, ] or )") : null;
        SkipSpaces(text, ref at);
        if (at == text.Length || text[at] is not (']' or ')'))
        {
            throw Error(text, at, "] or )");
        }

        // An open side is open whatever its bracket: [..b] reads as (..b].
        var toInclusive = text[at++] == ']';
        return KeyRange.Of(keyIndex, from, fromInclusive, to, toInclusive);
    }

    private static long ParseValue(string text, ref int at)
    {
        SkipSpaces(text, ref at);
        return ParseNumber(text, ref at, "a value");
    }

    private static long ParseNumber(string text, ref int at, string expected)
    {
        var start = at;
        if (at < text.Length && text[at] is '-' or '+')
        {
            at++;
        }

        while (at < text.Length && char.IsAsciiDigit(text[at]))
        {
            at++;
        }

        if (!long.TryParse(text.AsSpan(start, at - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
        {
            throw Error(text, start, expected);
        }

        return value;
    }

    private static bool Take(string text, ref int at, string token)
    {
        if (string.CompareOrdinal(text, at, token, 0, token.Length) == 0)
        {
            at += token.Length;
            return true;
        }

        return false;
    }

    private static void SkipSpaces(string text, ref int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at]))
        {
            at++;
        }
    }

    private static void SkipSeparators(string text, ref int at)
    {
        while (true)
        {
            SkipSpaces(text, ref at);
            if (Take(text, ref at, ","))
            {
                continue;
            }

            if (at + 3 <= text.Length && string.Compare(text, at, "and", 0, 3, StringComparison.OrdinalIgnoreCase) == 0
                && (at + 3 == text.Length || char.IsWhiteSpace(text[at + 3])))
            {
                at += 3;
                continue;
            }

            return;
        }
    }

    private static FormatException Error(string text, int at, string expected) =>
        new($"Expected {expected} at position {at + 1} of the query '{text}'.");
}
