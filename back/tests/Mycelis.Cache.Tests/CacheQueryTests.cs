using System.Buffers.Binary;
using Mycelis.Mesh;

namespace Mycelis.Cache.Tests;

public class CacheQueryTests
{
    [TestCase("1=5", 1, 5L, 5L)]
    [TestCase("1 = -5", 1, -5L, -5L)]
    [TestCase("2=[10..20]", 2, 10L, 20L)]
    [TestCase("2=[10...20]", 2, 10L, 20L)]
    [TestCase("2=(10..20)", 2, 11L, 19L)]
    [TestCase("2=[10..20)", 2, 10L, 19L)]
    [TestCase("2=(10..20]", 2, 11L, 20L)]
    [TestCase("0=[10..)", 0, 10L, long.MaxValue)]
    [TestCase("0=(10..)", 0, 11L, long.MaxValue)]
    [TestCase("0=(..20]", 0, long.MinValue, 20L)]
    [TestCase("0=(..20)", 0, long.MinValue, 19L)]
    [TestCase("0=[..20]", 0, long.MinValue, 20L)]
    [TestCase("0=(..)", 0, long.MinValue, long.MaxValue)]
    [TestCase("0 = [ 10 .. 20 ]", 0, 10L, 20L)]
    [TestCase("3>=7", 3, 7L, long.MaxValue)]
    [TestCase("3>7", 3, 8L, long.MaxValue)]
    [TestCase("3<=7", 3, long.MinValue, 7L)]
    [TestCase("3<7", 3, long.MinValue, 6L)]
    public void A_condition_reads_as_an_inclusive_range(string text, int keyIndex, long from, long to)
    {
        var query = CacheQuery.Parse(text);

        Assert.That(query.Conditions, Is.EqualTo(new[] { new KeyRange(keyIndex, from, to) }));
        Assert.That(CacheQuery.Parse(query.ToString()).Conditions, Is.EqualTo(query.Conditions), query.ToString());
    }

    [Test]
    public void Conditions_are_separated_by_commas_spaces_or_and()
    {
        var expected = new[] { new KeyRange(1, 3, 4), KeyRange.AtLeast(2, 5), KeyRange.Equal(0, 9) };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CacheQuery.Parse("1=[3..5) 2>=5 0=9").Conditions, Is.EqualTo(expected));
            Assert.That(CacheQuery.Parse(" 1=[3..5), 2>=5 , 0=9 ").Conditions, Is.EqualTo(expected));
            Assert.That(CacheQuery.Parse("1=[3..5) and 2>=5 AND 0=9").Conditions, Is.EqualTo(expected));
            Assert.That(CacheQuery.Parse("").Conditions, Is.Empty);
            Assert.That(CacheQuery.Parse("1=5", limit: 3).Limit, Is.EqualTo(3));
        }
    }

    [TestCase("x=5")]
    [TestCase("1")]
    [TestCase("1=")]
    [TestCase("1=abc")]
    [TestCase("1=[5..")]
    [TestCase("1=[5,6]")]
    [TestCase("1=[5..6")]
    [TestCase("1!=5")]
    [TestCase("256=5")]
    [TestCase("1=99999999999999999999")]
    public void A_malformed_query_is_refused(string text) =>
        Assert.That(() => CacheQuery.Parse(text), Throws.TypeOf<FormatException>());

    [Test]
    public void Exclusive_bounds_at_the_ends_of_the_range_are_empty()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(KeyRange.GreaterThan(1, long.MaxValue).IsEmpty, Is.True);
            Assert.That(KeyRange.LessThan(1, long.MinValue).IsEmpty, Is.True);
            Assert.That(CacheQuery.Parse("1=(5..6)").IsEmpty, Is.True);
            Assert.That(CacheQuery.Parse("1=(5..7)").IsEmpty, Is.False);
            Assert.That(CacheQuery.Parse("1>10 2>0 1<5").IsEmpty, Is.True, "two conditions on key 1 meet nowhere");
            Assert.That(CacheQuery.Parse(KeyRange.Empty(2).ToString()).IsEmpty, Is.True);
        }
    }

    [Test]
    public void The_body_carries_every_condition_and_the_first_format_is_still_read()
    {
        var query = CacheQuery.Parse("1=[3..5) 2>=5 0=(..9]", limit: 7);
        var old = new byte[21];
        old[0] = 2;
        BinaryPrimitives.WriteInt64LittleEndian(old.AsSpan(1), 10);
        BinaryPrimitives.WriteInt64LittleEndian(old.AsSpan(9), 20);
        BinaryPrimitives.WriteInt32LittleEndian(old.AsSpan(17), 4);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CacheQuery.TryParseBody(query.ToBody(), out var read), Is.True);
            Assert.That(read!.Conditions, Is.EqualTo(query.Conditions));
            Assert.That(read.Limit, Is.EqualTo(7));
            Assert.That(CacheQuery.TryParseBody(CacheQuery.All.ToBody(), out var all) && all!.Conditions.Count == 0, Is.True);
            Assert.That(CacheQuery.TryParseBody(old, out var first), Is.True);
            Assert.That(first!.Conditions, Is.EqualTo(new[] { new KeyRange(2, 10, 20) }));
            Assert.That(first.Limit, Is.EqualTo(4));
            Assert.That(CacheQuery.TryParseBody(query.ToBody().AsSpan(0, 10), out _), Is.False);
            Assert.That(CacheQuery.TryParseBody([2, 0, 0, 0, 0, 0], out _), Is.False);
        }
    }

    [Test]
    public void Queries_return_what_a_scan_finds_in_the_order_of_the_first_key()
    {
        var random = new Random(12345);
        var store = new CacheStore(3);
        var items = new Dictionary<long, long[]>();
        for (var version = 1; version <= 20; version++)
        {
            var operations = new List<DataOperation>();
            for (var i = 0; i < 100; i++)
            {
                var id = random.NextInt64(1, 1500);
                if (random.Next(5) == 0)
                {
                    if (items.Remove(id))
                    {
                        operations.RemoveAll(o => o.Key == CacheStore.KeyOf(id));
                        operations.Add(DataOperation.Delete(CacheStore.KeyOf(id)));
                    }

                    continue;
                }

                long[] keys = [id, random.Next(-20, 20), random.Next(0, 300)];
                items[id] = keys;
                operations.RemoveAll(o => o.Key == CacheStore.KeyOf(id));
                operations.Add(DataOperation.Put(new DataItem(CacheStore.KeyOf(id), keys, BitConverter.GetBytes(id))));
            }

            store.Apply(operations, version);
        }

        using var read = store.Read();
        for (var round = 0; round < 500; round++)
        {
            var query = RandomQuery(random);
            var docs = new List<int>();
            read.Query(query, docs);
            var found = docs.Select(d => (Order: read.GetKey(d, query.OrderKey), Id: read.GetKey(d, 0))).ToList();
            var expected = items.Values.Where(k => query.Conditions.All(c => c.Contains(k[c.KeyIndex])))
                .Select(k => (Order: k[query.OrderKey], Id: k[0])).ToList();
            var orders = expected.Select(e => e.Order).Order().ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found.Select(f => f.Order), Is.EqualTo(query.Limit > 0 ? orders.Take(query.Limit) : orders), query.ToString());
                Assert.That(found.Select(f => f.Id), Is.Unique, query.ToString());
                Assert.That(found.Select(f => f.Id), Is.SubsetOf(expected.Select(e => e.Id)), query.ToString());
            }
        }
    }

    [Test]
    public void Equal_keys_come_in_the_same_order_whichever_index_is_walked()
    {
        var store = new CacheStore(2);
        store.Apply([.. Enumerable.Range(1, 3000).Select(i => Put(i, i % 3))], 1);
        using var read = store.Read();
        List<int> narrowFirst = [];
        List<int> wideFirst = [];
        read.Query(CacheQuery.Parse("1=1 0=[1..3000]"), narrowFirst);
        read.Query(CacheQuery.Parse("1=1 0=[1..30]"), wideFirst); // walks key 0 (30 entries), sorts by key 1

        using (Assert.EnterMultipleScope())
        {
            Assert.That(narrowFirst, Has.Count.EqualTo(1000));
            Assert.That(wideFirst.Select(d => read.GetKey(d, 0)), Is.EqualTo(narrowFirst.Select(d => read.GetKey(d, 0)).Where(k => k <= 30)));
        }
    }

    [Test]
    public void A_key_index_beyond_the_collection_is_refused()
    {
        var store = new CacheStore(2);
        using var read = store.Read();

        Assert.That(() => read.Query(CacheQuery.Parse("2=5"), []), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    private static CacheQuery RandomQuery(Random random)
    {
        var conditions = new List<KeyRange>();
        var count = random.Next(0, 4);
        for (var i = 0; i < count; i++)
        {
            var key = random.Next(3);
            var span = key switch { 0 => 1500, 1 => 40, _ => 300 };
            var offset = key == 1 ? -20 : 0;
            long? from = random.Next(4) == 0 ? null : random.Next(span) + offset;
            long? to = random.Next(4) == 0 ? null : (from ?? offset) + random.Next(span / (1 + random.Next(4)));
            conditions.Add(KeyRange.Of(key, from, random.Next(2) == 0, to, random.Next(2) == 0));
        }

        return new CacheQuery(conditions, random.Next(3) == 0 ? random.Next(1, 20) : 0);
    }

    private static DataOperation Put(long id, long key1) =>
        DataOperation.Put(new DataItem(CacheStore.KeyOf(id), [id, key1], BitConverter.GetBytes(id)));
}
