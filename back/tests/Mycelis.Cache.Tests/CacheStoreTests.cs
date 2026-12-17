using Mycelis.Mesh;

namespace Mycelis.Cache.Tests;

public class CacheStoreTests
{
    [Test]
    public void Changes_update_the_indexes_and_leave_delete_markers()
    {
        var store = new CacheStore(2);
        store.Apply([Put(1, 10, "a"), Put(2, 10, "b"), Put(3, 20, "c")], 1);
        store.Apply([Put(1, 20, "a2"), DataOperation.Delete("2")], 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Count, Is.EqualTo(2));
            Assert.That(Values(store, 1, 20), Is.EqualTo(new[] { "a2", "c" }));
            Assert.That(Values(store, 1, 10), Is.Empty);
            Assert.That(store.Get("1")?.Version, Is.EqualTo(2));
            Assert.That(store.Get("3")?.Item, Is.EqualTo(Item(3, 20, "c")));
            Assert.That(store.GetEntry("2"), Is.EqualTo(new DataEntry("2", 2, null)));
            Assert.That(store.ChangesSince(1).Select(e => (e.Key, e.Version)), Is.EquivalentTo(new[] { ("1", 2L), ("2", 2L) }));
            Assert.That(store.Entries, Has.Count.EqualTo(3));
        }
    }

    [Test]
    public void A_copy_reads_the_state_it_was_taken_at()
    {
        var store = new CacheStore(2);
        store.Apply([Put(1, 10, "a"), Put(2, 10, "b")], 1);
        store.Apply([DataOperation.Delete("2")], 2);
        using var full = store.OpenCopy(null);
        using var changes = store.OpenCopy(1);
        store.Apply([Put(1, 20, "a2"), Put(3, 20, "c"), DataOperation.Delete("1")], 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(full.Count, Is.EqualTo(2));
            Assert.That(Read(full), Is.EqualTo(new[] { new DataEntry("1", 1, Item(1, 10, "a")), new DataEntry("2", 2, null) }));
            Assert.That(changes.Count, Is.EqualTo(1));
            Assert.That(Read(changes), Is.EqualTo(new[] { new DataEntry("2", 2, null) }));
        }

        static List<DataEntry> Read(CollectionCopy copy)
        {
            List<DataEntry> entries = [];
            while (copy.Entries.MoveNext())
            {
                entries.Add(copy.Entries.Current);
            }

            return entries;
        }
    }

    [Test]
    public void Only_items_whose_key_is_key_0_in_canonical_form_are_accepted()
    {
        var store = new CacheStore(2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.CanPut(Item(5, 1, "x")), Is.True);
            Assert.That(store.CanPut(Item(-5, 1, "x")), Is.True);
            Assert.That(store.CanPut(new DataItem("05", [5, 1], [])), Is.False);
            Assert.That(store.CanPut(new DataItem("6", [5, 1], [])), Is.False);
            Assert.That(store.CanPut(new DataItem("5", [5], [])), Is.False, "two keys needed");
            Assert.That(store.CanPut(new DataItem(null, [5, 1], [])), Is.False);
        }
    }

    [Test]
    public void A_feed_and_a_full_copy_replace_everything()
    {
        var store = new CacheStore(2);
        store.Apply([Put(1, 1, "a"), Put(2, 1, "b")], 1);
        store.Apply([DataOperation.Delete("2")], 2);
        using (var feed = store.BeginFeed(3))
        {
            feed.Add(Item(7, 1, "seven"));
            feed.Add(Item(8, 2, "eight"));
            Assert.That(store.Get("1"), Is.Not.Null, "the current content stays until the switch");
            feed.Commit();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Get("1"), Is.Null);
            Assert.That(store.GetEntry("2"), Is.Null, "a feed drops the markers");
            Assert.That(Values(store, 1, 1), Is.EqualTo(new[] { "seven" }));
            Assert.That(store.Version, Is.EqualTo(3));
        }

        var copy = new CacheStore(2);
        copy.Load(store.Entries, store.Version, store.BaseVersion);
        copy.Apply([Put(9, 2, "nine")], 4);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(copy.Items.Select(e => e.Key), Is.EquivalentTo(new[] { "7", "8", "9" }));
            Assert.That(Values(copy, 1, 2), Is.EqualTo(new[] { "eight", "nine" }));
            Assert.That(copy.Get("7")?.Version, Is.EqualTo(3));
        }
    }

    [Test]
    public void A_read_keeps_its_state_while_changes_are_committed()
    {
        var store = new CacheStore(2);
        store.Apply([Put(1, 1, "old")], 1);
        using var read = store.Read();
        for (var v = 2; v < 50; v++)
        {
            store.Apply([Put(1, v, $"new{v}"), Put(v, v, "other")], v);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(read.TryGet(1, out var value), Is.True);
            Assert.That(System.Text.Encoding.UTF8.GetString(value), Is.EqualTo("old"));
            Assert.That(read.Count, Is.EqualTo(1));
            Assert.That(store.Count, Is.EqualTo(49));
        }
    }

    internal static DataItem Item(long key, long secondary, string value) =>
        new(CacheStore.KeyOf(key), [key, secondary], System.Text.Encoding.UTF8.GetBytes(value));

    private static DataOperation Put(long key, long secondary, string value) => DataOperation.Put(Item(key, secondary, value));

    private static List<string> Values(CacheStore store, int keyIndex, long key)
    {
        using var read = store.Read();
        var docs = new List<int>();
        read.Find(keyIndex, key, key, docs);
        return [.. docs.Select(d => System.Text.Encoding.UTF8.GetString(read.GetValue(d)))];
    }
}
