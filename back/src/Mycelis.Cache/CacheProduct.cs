using System.Buffers;
using System.Buffers.Binary;
using Mycelis.Mesh;

namespace Mycelis.Cache;

/// <summary>
/// The cache product's hooks: every collection is a <see cref="CacheStore"/> (<see cref="CreateStore"/> is the node's
/// store factory) with its own <see cref="CacheSettings"/> (key count), given when it is added, and the reads are product
/// requests answered from a lock-free snapshot, so they never wait for a change: on the collection's master, or on any
/// node's copy (<see cref="CanServeFromReplica"/>). Changes are the mesh's own puts and deletes (<see cref="CacheClient"/>).
/// <list type="bullet">
/// <item><c>get</c>: body = key 0 of each item wanted (int64 LE each); answer = for each, its value length (int32 LE,
/// -1 if absent) and value.</item>
/// <item><c>query</c>: body = key index (byte), from and to (int64 LE each, inclusive), limit (int32 LE, 0 = none);
/// answer = count (int32 LE), then per item key 0 (int64 LE), value length (int32 LE) and value, in key order.</item>
/// </list>
/// </summary>
/// <param name="keyCount">
/// Keys per item for a collection added without that setting (applied by the controller, which keeps it in the
/// metadata), and for a collection added before settings existed.
/// </param>
/// <param name="directory">
/// Where the stores keep their values, in memory-mapped files (one folder per collection); null to keep them in memory.
/// </param>
/// <param name="flushToDisk">Whether each change is flushed to disk before it is confirmed (else to the OS only).</param>
public sealed class CacheProduct(int keyCount = 3, string? directory = null, bool flushToDisk = true) : MeshProduct
{
    public const string GetOperation = "get";
    public const string QueryOperation = "query";

    /// <summary>The settings of a collection added without settings.</summary>
    public CacheSettings Defaults { get; } = new(keyCount);

    public string? Directory { get; } = directory;

    /// <summary>Size of a value segment file (a larger change makes a larger one).</summary>
    public int SegmentSize { get; init; } = MappedValueLog.DefaultSegmentSize;

    /// <summary>The node's store factory: a store for <paramref name="collection"/> with its <paramref name="settings"/>.</summary>
    public CollectionStore CreateStore(string collection, string? settings) =>
        new CacheStore(
            CacheSettings.Parse(settings, Defaults).Keys, Directory is null ? null : new CacheFiles(Directory, collection, flushToDisk, SegmentSize));

    /// <summary>Completes the settings of a new collection with <see cref="Defaults"/>; refuses unknown or invalid ones.</summary>
    public override string? PrepareSettings(MeshNode node, string collection, string? settings) =>
        CacheSettings.Parse(settings, Defaults).ToJson();

    /// <summary>Both reads run on any node's copy: they only read the local store, lock-free.</summary>
    public override bool CanServeFromReplica(string operation) => operation is GetOperation or QueryOperation;

    public override Task<ProductReply> HandleRequestAsync(MeshNode node, ProductRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(request);
        if (node.GetStore(request.Collection) is not CacheStore store)
        {
            return Task.FromResult(ProductReply.Failed($"{request.Collection} is not a cache collection."));
        }

        return Task.FromResult(request.Operation switch
        {
            GetOperation => Get(store, request.Body),
            QueryOperation => Query(store, request.Body),
            _ => ProductReply.UnknownOperation,
        });
    }

    private static ProductReply Get(CacheStore store, byte[] body)
    {
        if (body.Length % 8 != 0)
        {
            return ProductReply.Failed("A get needs whole int64 keys.");
        }

        using (var read = store.Read())
        {
            // One key (the usual get): one answer of the exact size.
            if (body.Length == 8)
            {
                if (!read.TryGet(BinaryPrimitives.ReadInt64LittleEndian(body), out var one))
                {
                    return ProductReply.Done([0xFF, 0xFF, 0xFF, 0xFF]); // -1: absent
                }

                var single = new byte[sizeof(int) + one.Length];
                BinaryPrimitives.WriteInt32LittleEndian(single, one.Length);
                one.CopyTo(single.AsSpan(sizeof(int)));
                return ProductReply.Done(single);
            }
        }

        var answer = new ArrayBufferWriter<byte>(body.Length / 8 * 256);
        using (var read = store.Read())
        {
            for (var at = 0; at < body.Length; at += 8)
            {
                if (read.TryGet(BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(at)), out var value))
                {
                    WriteInt32(answer, value.Length);
                    answer.Write(value);
                }
                else
                {
                    WriteInt32(answer, -1);
                }
            }
        }

        return ProductReply.Done(answer.WrittenSpan.ToArray());
    }

    private static ProductReply Query(CacheStore store, byte[] body)
    {
        if (body.Length != 21 || body[0] >= store.KeyCount)
        {
            return ProductReply.Failed($"A query needs a key index below {store.KeyCount}, from, to and limit.");
        }

        var keyIndex = body[0];
        var from = BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(1));
        var to = BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(9));
        var limit = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(17));
        var docs = new List<int>();
        var answer = new ArrayBufferWriter<byte>();
        using (var read = store.Read())
        {
            read.Find(keyIndex, from, to, docs);
            var count = limit > 0 ? Math.Min(limit, docs.Count) : docs.Count;
            WriteInt32(answer, count);
            for (var i = 0; i < count; i++)
            {
                var value = read.GetValue(docs[i]);
                BinaryPrimitives.WriteInt64LittleEndian(answer.GetSpan(8), read.GetKey(docs[i], 0));
                answer.Advance(8);
                WriteInt32(answer, value.Length);
                answer.Write(value);
            }
        }

        return ProductReply.Done(answer.WrittenSpan.ToArray());
    }

    private static void WriteInt32(ArrayBufferWriter<byte> writer, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(4), value);
        writer.Advance(4);
    }
}
