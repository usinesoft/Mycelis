using Mycelis.Mesh;

namespace Mycelis.Cache.Tests;

public class CachePageTests
{
    [Test]
    public void Pages_together_return_every_match_once_by_order_key_then_id()
    {
        var random = new Random(4242);
        var (store, items) = RandomStore(random);
        using var read = store.Read();
        for (var round = 0; round < 300; round++)
        {
            var query = RandomQuery(random);
            var maxItems = random.Next(1, 8);
            var maxBytes = random.Next(2) == 0 ? int.MaxValue : random.Next(1, 40);
            var expected = items.Values.Where(k => query.Conditions.All(c => c.Contains(k[c.KeyIndex])))
                .Select(k => (k[query.OrderKey], k[0])).Order().ToList();

            var found = new List<(long, long)>();
            CacheCursor? after = null;
            for (var page = 0; ; page++)
            {
                Assert.That(page, Is.LessThanOrEqualTo(expected.Count + 1), $"{query}: too many pages");
                var docs = new List<int>();
                var more = read.QueryPage(new CachePageRequest(query, after, maxItems, maxBytes), docs, out var next);
                Assert.That(docs, Has.Count.InRange(0, maxItems), query.ToString());
                found.AddRange(docs.Select(d => (read.GetKey(d, query.OrderKey), read.GetKey(d, 0))));
                if (!more)
                {
                    break;
                }

                after = next;
            }

            Assert.That(found, Is.EqualTo(expected), $"{query}, pages of {maxItems} items / {maxBytes} bytes");
        }
    }

    [Test]
    public void Items_unchanged_during_a_stream_come_exactly_once()
    {
        var store = new CacheStore(2);
        store.Apply([.. Enumerable.Range(1, 500).Select(i => Put(i, i % 7))], 1);
        var query = CacheQuery.Parse("1=[0..6]");
        var found = new List<long>();
        CacheCursor? after = null;
        var version = 1;
        while (true)
        {
            bool more;
            CacheCursor next;
            var docs = new List<int>();
            using (var read = store.Read())
            {
                more = read.QueryPage(new CachePageRequest(query, after, 37), docs, out next);
                found.AddRange(docs.Select(d => read.GetKey(d, 0)));
            }

            // Between pages: new items, deletes of the even ids above 400 (their doc numbers then reused).
            version++;
            store.Apply([Put(1000 + version, version % 7), DataOperation.Delete(CacheStore.KeyOf(400 + (2 * version)))], version);
            if (!more)
            {
                break;
            }

            after = next;
        }

        var unchanged = Enumerable.Range(1, 500).Select(i => (long)i).Where(i => i <= 400 || i % 2 == 1 || i > 400 + (2 * version));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.Unique);
            Assert.That(unchanged.Except(found), Is.Empty);
        }
    }

    [Test]
    public void The_page_request_goes_through_its_body()
    {
        var request = new CachePageRequest(CacheQuery.Parse("1=[3..5) 2>=5"), new CacheCursor(4, 77), 50, 4096);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CachePageRequest.TryParseBody(request.ToBody(), out var read), Is.True);
            Assert.That(read!.Query.Conditions, Is.EqualTo(request.Query.Conditions));
            Assert.That((read.After, read.MaxItems, read.MaxBytes), Is.EqualTo((request.After, 50, 4096)));
            Assert.That(CachePageRequest.TryParseBody((request with { After = null }).ToBody(), out var first) && first!.After is null, Is.True);
            Assert.That(CachePageRequest.TryParseBody(request.ToBody().AsSpan(0, 30), out _), Is.False);
            Assert.That(CacheQuery.TryParseBody(request.ToBody(), out _), Is.False, "not a plain query");
        }
    }

    [Test]
    public void Queries_may_name_their_keys()
    {
        var schema = CacheSchema.Of<long[]>(_ => [], _ => [], ("id", k => k[0]), ("customer", k => k[1]), ("day", k => k[2]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(schema.Parse("customer=5 Day=[20000..) 0<9").Conditions,
                Is.EqualTo(new[] { KeyRange.Equal(1, 5), KeyRange.AtLeast(2, 20000), KeyRange.AtMost(0, 8) }));
            Assert.That(schema["day"], Is.EqualTo(2));
            Assert.That(() => schema.Parse("size=5"), Throws.TypeOf<FormatException>().With.Message.Contains("size"));
            Assert.That(() => CacheQuery.Parse("customer=5"), Throws.TypeOf<FormatException>(), "no names without a schema");
        }
    }

    private static (CacheStore Store, Dictionary<long, long[]> Items) RandomStore(Random random)
    {
        var store = new CacheStore(3);
        var items = new Dictionary<long, long[]>();
        for (var version = 1; version <= 15; version++)
        {
            var operations = new Dictionary<long, DataOperation>();
            for (var i = 0; i < 80; i++)
            {
                var id = random.NextInt64(1, 600);
                if (random.Next(5) == 0)
                {
                    if (items.Remove(id))
                    {
                        operations[id] = DataOperation.Delete(CacheStore.KeyOf(id));
                    }

                    continue;
                }

                long[] keys = [id, random.Next(0, 12), random.Next(0, 100)];
                items[id] = keys;
                operations[id] = DataOperation.Put(new DataItem(CacheStore.KeyOf(id), keys, new byte[random.Next(1, 20)]));
            }

            store.Apply([.. operations.Values], version);
        }

        return (store, items);
    }

    private static CacheQuery RandomQuery(Random random)
    {
        var conditions = new List<KeyRange>();
        for (var i = random.Next(0, 3); i > 0; i--)
        {
            var key = random.Next(3);
            var span = key switch { 0 => 600, 1 => 12, _ => 100 };
            long? from = random.Next(4) == 0 ? null : random.Next(span);
            long? to = random.Next(4) == 0 ? null : (from ?? 0) + random.Next(span);
            conditions.Add(KeyRange.Of(key, from, random.Next(2) == 0, to, random.Next(2) == 0));
        }

        return new CacheQuery(conditions);
    }

    private static DataOperation Put(long id, long key1) =>
        DataOperation.Put(new DataItem(CacheStore.KeyOf(id), [id, key1], BitConverter.GetBytes(id)));
}
