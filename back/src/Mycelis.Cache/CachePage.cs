using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Mycelis.Cache;

/// <summary>
/// Where a page ended: the order key's value and key 0 of its last item. The next page starts after it, in the order
/// (order key, key 0), which is the same on every node, so the pages of one stream may come from different nodes.
/// </summary>
public readonly record struct CacheCursor(long Key, long Id);

/// <summary>
/// One page of a streamed query (<see cref="CacheClient.StreamAsync"/>): the items of <see cref="Query"/> (its limit
/// ignored) after <see cref="After"/> (null = from the start), ordered by the order key then key 0, at most
/// <see cref="MaxItems"/> and about <see cref="MaxBytes"/> of values (one item at least).
/// </summary>
/// <remarks>
/// Pages are read from the collection as it is when each is asked for, not from one snapshot: an item changed during
/// the stream may come with its old or new value, and one whose order key changed may be missed or come twice (as
/// with Redis' SCAN). Items present and unchanged for the whole stream come exactly once.
/// Wire: format 2 (byte), max items (int32 LE), max bytes (int32 LE), has-cursor (byte), cursor key and id (int64 LE
/// each), condition count (byte), then per condition key index (byte), from and to (int64 LE each). Answer: count
/// (int32 LE), per item key 0 (int64 LE), value length (int32 LE) and value, then more (byte), cursor key and id.
/// </remarks>
public sealed record CachePageRequest(CacheQuery Query, CacheCursor? After, int MaxItems = CachePageRequest.DefaultMaxItems, int MaxBytes = CachePageRequest.DefaultMaxBytes)
{
    public const int DefaultMaxItems = 10_000;

    public const int DefaultMaxBytes = 1 << 20;

    /// <summary>The most value bytes a node puts in one page, whatever is asked (the frame limit is 16 MiB by default).</summary>
    public const int MaxPageBytes = 8 << 20;

    internal const byte Format = 2;

    public byte[] ToBody()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxItems, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBytes, 1);
        var conditions = Query.Conditions;
        if (conditions.Count > byte.MaxValue)
        {
            throw new ArgumentException($"A query has at most {byte.MaxValue} conditions.");
        }

        var body = new byte[27 + (17 * conditions.Count)];
        body[0] = Format;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(1), MaxItems);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(5), MaxBytes);
        body[9] = After is null ? (byte)0 : (byte)1;
        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(10), After?.Key ?? 0);
        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(18), After?.Id ?? 0);
        body[26] = (byte)conditions.Count;
        var at = 27;
        foreach (var condition in conditions)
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

    public static bool TryParseBody(ReadOnlySpan<byte> body, [NotNullWhen(true)] out CachePageRequest? request)
    {
        request = null;
        if (body.Length < 27 || body[0] != Format || body[9] > 1 || body.Length != 27 + (17 * body[26]))
        {
            return false;
        }

        var maxItems = BinaryPrimitives.ReadInt32LittleEndian(body[1..]);
        var maxBytes = BinaryPrimitives.ReadInt32LittleEndian(body[5..]);
        if (maxItems < 1 || maxBytes < 1)
        {
            return false;
        }

        CacheCursor? after = body[9] == 1
            ? new CacheCursor(BinaryPrimitives.ReadInt64LittleEndian(body[10..]), BinaryPrimitives.ReadInt64LittleEndian(body[18..]))
            : null;
        var conditions = new KeyRange[body[26]];
        for (int i = 0, at = 27; i < conditions.Length; i++, at += 17)
        {
            conditions[i] = new KeyRange(
                body[at], BinaryPrimitives.ReadInt64LittleEndian(body[(at + 1)..]), BinaryPrimitives.ReadInt64LittleEndian(body[(at + 9)..]));
        }

        request = new CachePageRequest(new CacheQuery(conditions), after, maxItems, maxBytes);
        return true;
    }
}
