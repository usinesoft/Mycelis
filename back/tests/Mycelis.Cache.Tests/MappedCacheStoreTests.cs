using System.Text;
using Mycelis.Mesh;

namespace Mycelis.Cache.Tests;

public class MappedCacheStoreTests
{
    private string root = null!;

    [SetUp]
    public void SetUp() => root = Directory.CreateTempSubdirectory("mycelis-cache-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    [Test]
    public void Changes_are_reloaded_from_the_mapped_files_across_segments()
    {
        var expected = new Dictionary<long, string>();
        using (var store = Open())
        {
            for (var version = 1; version <= 200; version++)
            {
                List<DataOperation> operations = [Put(version, version % 7, Value(version)), Put(version + 1000, 1, Value(-version))];
                expected[version] = Value(version);
                expected[version + 1000] = Value(-version);
                if (version % 10 == 0)
                {
                    operations.Add(DataOperation.Delete(CacheStore.KeyOf(version - 5)));
                    expected.Remove(version - 5);
                }

                store.Apply(operations, version);
            }

            Assert.That(store.PersistsItself, Is.True);
        }

        using var reopened = Restore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.GetFiles(GenerationOf(1), "*.seg"), Has.Length.GreaterThan(5), "several segments");
            Assert.That(reopened.Version, Is.EqualTo(200));
            Assert.That(reopened.Count, Is.EqualTo(expected.Count));
            Assert.That(reopened.Items.ToDictionary(e => e.Item!.Indexes[0], e => Encoding.UTF8.GetString(e.Item!.Value)), Is.EquivalentTo(expected));
            Assert.That(reopened.GetEntry("15"), Is.EqualTo(new DataEntry("15", 20, null)), "delete marker");
            Assert.That(reopened.ChangesSince(199).Select(e => e.Key), Is.EquivalentTo(new[] { "200", "1200", "195" }));
            Assert.That(reopened.Get("7")?.Item?.Indexes, Is.EqualTo(new long[] { 7, 0 }));
        }

        // It goes on writing after the restart.
        reopened.Apply([Put(7, 3, "seven")], 201);
        reopened.Dispose();
        using var again = Restore();
        Assert.That(Encoding.UTF8.GetString(again.Get("7")!.Item!.Value), Is.EqualTo("seven"));
    }

    [Test]
    public void A_change_cut_short_is_dropped_at_restart()
    {
        DataItem lost;
        long offset;
        using (var store = Open())
        {
            store.Apply([Put(1, 1, "one")], 1);
            store.Apply([Put(2, 1, "two")], 2);
            store.Apply([Put(3, 1, "three")], 3);
            using var read = store.Read();
            read.View.TryGet(3, out var doc);
            offset = read.View.GetLocation(doc).Offset;
            lost = store.Get("3")!.Item!;
        }

        // Damage the last change's value, as a crash during its write would: its checksum fails.
        var segment = Path.Combine(GenerationOf(1), "000000.seg");
        using (var file = new FileStream(segment, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = offset;
            file.WriteByte(0xFF);
        }

        using (var reopened = Restore())
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lost.Key, Is.EqualTo("3"));
                Assert.That(reopened.Version, Is.EqualTo(2));
                Assert.That(reopened.Get("3"), Is.Null);
                Assert.That(reopened.Get("2")?.Item?.Value, Is.EqualTo("two"u8.ToArray()));
            }

            reopened.Apply([Put(4, 1, "four")], 3);
        }

        using var again = Restore();
        Assert.That(again.Items.Select(e => e.Key), Is.EquivalentTo(new[] { "1", "2", "4" }));
    }

    [Test]
    public void A_feed_or_full_copy_makes_a_new_generation_and_the_old_one_goes_once_no_reader_holds_it()
    {
        using (var store = Open())
        {
            store.Apply([Put(1, 1, "one"), Put(2, 1, "two")], 1);
            var held = store.Read();
            using (var feed = store.BeginFeed(5))
            {
                feed.Add(new DataItem("9", [9, 4], "nine"u8.ToArray()));
                feed.Commit();
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(held.TryGet(2, out var old) ? Encoding.UTF8.GetString(old) : null, Is.EqualTo("two"), "the held view still reads the old files");
                Assert.That(Directory.Exists(GenerationOf(1)), Is.True);
                Assert.That(Directory.Exists(GenerationOf(2)), Is.True);
            }

            held.Dispose();
            store.Apply([Put(10, 4, "ten")], 6);
            Assert.That(Directory.Exists(GenerationOf(1)), Is.False, "released at the next change");

            store.Load([new DataEntry("20", 7, new DataItem("20", [20, 0], "twenty"u8.ToArray())), new DataEntry("21", 6, null)], 7, 5);
            Assert.That(Directory.Exists(GenerationOf(3)), Is.True);
        }

        using var reopened = Restore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Version, Is.EqualTo(7));
            Assert.That(reopened.BaseVersion, Is.EqualTo(5));
            Assert.That(reopened.Entries, Is.EquivalentTo(new[]
            {
                new DataEntry("20", 7, new DataItem("20", [20, 0], "twenty"u8.ToArray())),
                new DataEntry("21", 6, null),
            }));
            Assert.That(Directory.GetDirectories(FolderOf()).Select(Path.GetFileName), Is.EqualTo(new[] { "g3" }));
        }
    }

    [Test]
    public void Replaced_values_are_compacted_at_restart()
    {
        // One segment: the one being written, which only the restart compacts.
        using (var store = Open(segmentSize: 64 * 1024))
        {
            var value = new string('x', 500);
            for (var version = 1; version <= 50; version++)
            {
                store.Apply([Put(1, 1, value + version), Put(2, 2, "kept")], version);
            }

            store.Apply([DataOperation.Delete("2")], 51);
        }

        using var reopened = Restore(segmentSize: 64 * 1024);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.GetDirectories(FolderOf()).Select(Path.GetFileName), Is.EqualTo(new[] { "g2" }));
            Assert.That(reopened.ValueBytes.Written, Is.EqualTo(502 + 16), "the value, and the delete entry kept for the marker");
            Assert.That(reopened.Version, Is.EqualTo(51));
            Assert.That(reopened.Entries, Is.EquivalentTo(new[]
            {
                new DataEntry("1", 50, new DataItem("1", [1, 1], Encoding.UTF8.GetBytes(new string('x', 500) + 50))),
                new DataEntry("2", 51, null),
            }));
        }
    }

    [Test]
    public void A_rename_keeps_the_files_and_a_removal_deletes_them()
    {
        using (var store = Open("a"))
        {
            store.Apply([Put(1, 1, "one")], 1);
            store.Renamed("b");
        }

        using (var renamed = Restore("b"))
        {
            Assert.That(renamed.Version, Is.EqualTo(1));
            renamed.Removed();
            Assert.Throws<IOException>(() => renamed.Apply([Put(2, 1, "two")], 2));
        }

        Assert.That(Directory.GetDirectories(root), Is.Empty);

        // A removal of a collection never restored (the node's clean-up at start) finds its folder by name.
        using (var store = Open("c"))
        {
            store.Apply([Put(1, 1, "one")], 1);
        }

        using (var orphan = Open("c"))
        {
            orphan.Removed();
        }

        Assert.That(Directory.GetDirectories(root), Is.Empty);
    }

    [Test]
    public void A_new_store_does_not_take_the_files_of_an_older_collection_of_the_same_name()
    {
        using (var store = Open())
        {
            store.Apply([Put(1, 1, "old")], 1);
        }

        // Created by a metadata step (not restored): it starts empty, and its first change replaces the old folder.
        using (var store = Open())
        {
            store.Apply([Put(2, 1, "new")], 1);
        }

        using var reopened = Restore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Items.Select(e => e.Key), Is.EqualTo(new[] { "2" }));
            Assert.That(Directory.GetDirectories(root), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public void Files_written_for_another_key_count_are_refused()
    {
        using (var store = Open())
        {
            store.Apply([Put(1, 1, "one")], 1);
        }

        using var other = new CacheStore(3, new CacheFiles(root, "c", flushToDisk: false, 4096));
        Assert.Throws<InvalidDataException>(other.Restore);
    }

    [Test]
    public void A_full_copy_is_built_aside_and_dropped_if_not_committed()
    {
        using (var store = Open())
        {
            store.Apply([Put(1, 1, "one"), Put(2, 2, "two")], 1);
            using (var load = store.BeginLoad(9, 5))
            {
                load.AddEntry(new DataEntry("3", 7, Put(3, 3, "three").Item));
                load.Complete();
                Assert.That(Directory.Exists(GenerationOf(2)), Is.True, "written aside");
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.Exists(GenerationOf(2)), Is.False, "dropped");
                Assert.That((store.Version, store.Count), Is.EqualTo((1L, 2)));
            }

            using (var load = store.BeginLoad(9, 5))
            {
                load.AddEntry(new DataEntry("3", 7, Put(3, 3, "three").Item));
                load.AddEntry(new DataEntry("4", 6, null));
                load.AddEntry(new DataEntry("5", 4, null));
                load.Complete();
                Assert.That(store.Count, Is.EqualTo(2), "complete, not switched in yet");
                load.Commit();
            }
        }

        using var restored = Restore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((restored.Version, restored.BaseVersion), Is.EqualTo((9L, 5L)));
            Assert.That(restored.Items.Select(e => (e.Key, e.Version)), Is.EqualTo(new[] { ("3", 7L) }));
            Assert.That(restored.GetEntry("4"), Is.EqualTo(new DataEntry("4", 6, null)), "a marker above the base version");
            Assert.That(restored.GetEntry("5"), Is.Null, "a marker at or below it is left out");
        }
    }

    [Test]
    public void A_feed_with_a_key_twice_fails_when_completed_and_changes_nothing()
    {
        using var store = Open();
        store.Apply([Put(1, 1, "one")], 1);
        using (var feed = store.BeginFeed(2))
        {
            feed.Add(Put(5, 1, "a").Item!);
            feed.Add(Put(5, 2, "b").Item!);
            Assert.That(feed.Complete, Throws.ArgumentException);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That((store.Version, store.Count), Is.EqualTo((1L, 1)));
            Assert.That(Directory.GetDirectories(FolderOf()), Is.EqualTo(new[] { GenerationOf(1) }));
        }
    }

    private CacheStore Open(string name = "c", int segmentSize = 4096) => new(2, new CacheFiles(root, name, flushToDisk: false, segmentSize));

    private CacheStore Restore(string name = "c", int segmentSize = 4096)
    {
        var store = Open(name, segmentSize);
        store.Restore();
        return store;
    }

    private string FolderOf() => Directory.GetDirectories(root).Single();

    private string GenerationOf(int number) => Path.Combine(FolderOf(), "g" + number);

    private static string Value(int i) => $"value {i} " + new string('v', 100);

    private static DataOperation Put(long key, long second, string value) =>
        DataOperation.Put(new DataItem(CacheStore.KeyOf(key), [key, second], Encoding.UTF8.GetBytes(value)));
}
