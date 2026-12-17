using System.Text;
using Mycelis.Mesh;

namespace Mycelis.Cache.Tests;

/// <summary>Compaction while the store serves, and the purge of delete markers.</summary>
public class CompactionTests
{
    private const int SegmentSize = 4096;

    private string root = null!;

    [SetUp]
    public void SetUp() => root = Directory.CreateTempSubdirectory("mycelis-cache-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    [Test]
    public void Steady_updates_keep_the_files_bounded_and_lose_nothing_across_restarts()
    {
        var expected = new Dictionary<long, string>();
        using (var store = Open())
        {
            for (var version = 1; version <= 1000; version++)
            {
                var key = version % 20;
                expected[key] = Value(version, 120);
                store.Apply([Put(key, key % 3, expected[key])], version);
            }

            using (Assert.EnterMultipleScope())
            {
                // Without compaction: about 120 KB of values, 30 segments.
                Assert.That(store.SegmentsFreed, Is.GreaterThan(15));
                Assert.That(Segments(), Has.Length.LessThanOrEqualTo(8));
                Assert.That(store.ValueBytes.Written, Is.LessThan(8 * SegmentSize));
                Assert.That(Contents(store), Is.EquivalentTo(expected));
            }
        }

        using (var reopened = Restore())
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reopened.Version, Is.EqualTo(1000));
                Assert.That(Contents(reopened), Is.EquivalentTo(expected));
                Assert.That(reopened.Get("7")!.Version, Is.EqualTo(987), "moved entries keep their version");
                Assert.That(reopened.ChangesSince(995).Select(e => e.Key), Is.EquivalentTo(new[] { "16", "17", "18", "19", "0" }));
            }

            // It goes on compacting after a restart.
            for (var version = 1001; version <= 1500; version++)
            {
                var key = version % 20;
                expected[key] = Value(version, 120);
                reopened.Apply([Put(key, key % 3, expected[key])], version);
            }

            Assert.That(reopened.SegmentsFreed, Is.GreaterThan(10));
        }

        using var again = Restore();
        Assert.That(Contents(again), Is.EquivalentTo(expected));
        Assert.That(Segments(), Has.Length.LessThanOrEqualTo(8));
    }

    [Test]
    public void A_deleted_item_stays_deleted_when_its_delete_is_moved_past_an_older_segment()
    {
        using (var store = Open())
        {
            // Segment 0: small items 0-4 (deleted below, but too little garbage to compact it) and large items 5-9.
            store.Apply([.. Enumerable.Range(0, 5).Select(i => Put(i, 0, Value(i, 100)))], 1);
            store.Apply([.. Enumerable.Range(5, 5).Select(i => Put(i, 0, Value(i, 600)))], 2);

            // Segment 1: the deletes, then updates of item 100 that make it garbage, so it is compacted while
            // segment 0 still holds the puts of the deleted items.
            store.Apply([.. Enumerable.Range(0, 5).Select(i => DataOperation.Delete(CacheStore.KeyOf(i))), Put(100, 1, Value(3, 300))], 3);
            Assert.That(store.PurgeMarkers(3), Is.EqualTo(5), "no marker left: the deletes are kept only for the older segment");
            for (var version = 4; version <= 60; version++)
            {
                store.Apply([Put(100, 1, Value(version, 300))], version);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.SegmentsFreed, Is.GreaterThan(3));
                Assert.That(File.Exists(Path.Combine(GenerationOf(1), "000001.seg")), Is.False, "the segment of the deletes was compacted");
                Assert.That(File.Exists(Path.Combine(GenerationOf(1), "000000.seg")), Is.True);
                Assert.That(store.GetEntry("0"), Is.Null);
                Assert.That(store.BaseVersion, Is.EqualTo(3));
            }
        }

        using var reopened = Restore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Items.Select(e => e.Key), Is.EquivalentTo(new[] { "5", "6", "7", "8", "9", "100" }));
            Assert.That(reopened.GetEntry("3"), Is.Null, "neither the item nor its marker comes back");
            Assert.That(reopened.BaseVersion, Is.EqualTo(3), "the purge was saved");
            Assert.That(reopened.Get("100")!.Item!.Value, Is.EqualTo(Encoding.UTF8.GetBytes(Value(60, 300))));
        }
    }

    [Test]
    public void Markers_are_purged_up_to_a_version_and_the_older_changes_are_no_longer_known()
    {
        using (var store = Open())
        {
            store.Apply([Put(1, 0, "a"), Put(2, 0, "b"), Put(3, 0, "c")], 1);
            store.Apply([DataOperation.Delete("1")], 2);
            store.Apply([DataOperation.Delete("2")], 3);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.HasMarkersUpTo(1), Is.False);
                Assert.That(store.HasMarkersUpTo(2), Is.True);
                Assert.That(store.PurgeMarkers(2), Is.EqualTo(1));
                Assert.That(store.BaseVersion, Is.EqualTo(2));
                Assert.That(store.Version, Is.EqualTo(3), "not a change");
                Assert.That(store.HasChangesSince(1), Is.False);
                Assert.That(store.ChangesSince(2).Select(e => e.Key), Is.EqualTo(new[] { "2" }));
                Assert.That(store.Entries.Select(e => e.Key), Is.EquivalentTo(new[] { "3", "2" }));
                Assert.That(store.PurgeMarkers(1), Is.Zero, "the base version never goes down");
            }
        }

        using var reopened = Restore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((reopened.Version, reopened.BaseVersion), Is.EqualTo((3L, 2L)));
            Assert.That(reopened.GetEntry("1"), Is.Null);
            Assert.That(reopened.GetEntry("2"), Is.EqualTo(new DataEntry("2", 3, null)));
        }
    }

    [Test]
    public void A_segment_is_freed_only_once_no_reader_can_see_it()
    {
        using var store = new CacheStore(2, null, memorySegmentSize: SegmentSize);
        store.Apply([.. Enumerable.Range(0, 10).Select(i => Put(i, 0, Value(i, 100)))], 1);
        var read = store.Read();
        Assert.That(read.TryGet(0, out var held), Is.True);
        var copy = held.ToArray();
        for (var version = 2; version <= 200; version++)
        {
            store.Apply([Put(1 + (version % 9), 0, Value(version, 100))], version);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.SegmentsFreed, Is.Zero, "the reader still sees the first segment");
            Assert.That(read.TryGet(0, out var again), Is.True);
            Assert.That(again.ToArray(), Is.EqualTo(copy));
            Assert.That(store.ValueSegments, Is.GreaterThan(5));
        }

        read.Dispose();
        for (var version = 201; version <= 260; version++)
        {
            store.Apply([Put(1 + (version % 9), 0, Value(version, 100))], version);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.SegmentsFreed, Is.GreaterThan(0));
            Assert.That(store.Get("0")!.Item!.Value, Is.EqualTo(copy), "item 0 was moved, never changed");
            Assert.That(store.Get("0")!.Version, Is.EqualTo(1));
        }
    }

    [Test]
    public void A_store_in_memory_compacts_too()
    {
        using var store = new CacheStore(2, null, memorySegmentSize: SegmentSize);
        var expected = new Dictionary<long, string>();
        for (var version = 1; version <= 1000; version++)
        {
            var key = version % 20;
            expected[key] = Value(version, 120);
            List<DataOperation> operations = [Put(key, 0, expected[key])];
            if (version % 50 == 0)
            {
                operations.Add(DataOperation.Delete(CacheStore.KeyOf(key + 1)));
                expected.Remove(key + 1);
            }

            store.Apply(operations, version);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.SegmentsFreed, Is.GreaterThan(15));
            Assert.That(store.ValueSegments, Is.LessThanOrEqualTo(8));
            Assert.That(Contents(store), Is.EquivalentTo(expected));
        }
    }

    private CacheStore Open() => new(2, new CacheFiles(root, "c", flushToDisk: false, SegmentSize));

    private CacheStore Restore()
    {
        var store = Open();
        store.Restore();
        return store;
    }

    private string GenerationOf(int number) => Path.Combine(Directory.GetDirectories(root).Single(), "g" + number);

    private string[] Segments() => Directory.GetFiles(GenerationOf(1), "*.seg");

    private static Dictionary<long, string> Contents(CacheStore store) =>
        store.Items.ToDictionary(e => e.Item!.Indexes[0], e => Encoding.UTF8.GetString(e.Item!.Value));

    private static string Value(int i, int size) => $"value {i} ".PadRight(size, 'v');

    private static DataOperation Put(long key, long second, string value) =>
        DataOperation.Put(new DataItem(CacheStore.KeyOf(key), [key, second], Encoding.UTF8.GetBytes(value)));
}
