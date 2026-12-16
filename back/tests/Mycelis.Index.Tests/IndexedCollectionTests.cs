namespace Mycelis.Index.Tests;

public class IndexedCollectionTests
{
    [Test]
    public void Put_updates_the_secondary_indexes_and_old_views_keep_their_state()
    {
        var collection = new IndexedCollection(3, nodeCapacity: 4);
        using (var tx = collection.Begin())
        {
            Assert.That(tx.Put([1, 10, 100], 0, 0, 5), Is.True);
            Assert.That(tx.Put([2, 10, 200], 0, 5, 5), Is.True);
            tx.Commit();
        }

        using var lease = collection.Read();
        var before = lease.View;
        using (var tx = collection.Begin())
        {
            Assert.That(tx.Put([1, 11, 100], 1, 0, 7), Is.False, "same primary key: an update");
            tx.Commit();
        }

        var after = collection.Current;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Find(before, 1, 10), Is.EqualTo(new[] { 1L, 2L }));
            Assert.That(Find(after, 1, 10), Is.EqualTo(new[] { 2L }));
            Assert.That(Find(after, 1, 11), Is.EqualTo(new[] { 1L }));
            Assert.That(Find(after, 2, 100), Is.EqualTo(new[] { 1L }));
            Assert.That(after.Version, Is.EqualTo(before.Version + 1));

            Assert.That(after.TryGet(1, out var doc), Is.True);
            Assert.That(after.GetLocation(doc), Is.EqualTo(new DocLocation(1, 0, 7, after.Version)));
            Assert.That(before.GetLocation(doc), Is.EqualTo(new DocLocation(0, 0, 5, before.Version)));
            Assert.That(after.Count, Is.EqualTo(2));
        }
    }

    [Test]
    public void A_leased_view_stays_intact_and_its_nodes_are_reused_once_released()
    {
        const int documents = 500;
        var collection = new IndexedCollection(2, nodeCapacity: 8);
        Commit(collection, documents, generation: 1);

        var lease = collection.Read();
        var held = lease.View;
        for (var generation = 2; generation <= 20; generation++)
        {
            Commit(collection, documents, generation);
        }

        var whileHeld = collection.Pool;
        using (Assert.EnterMultipleScope())
        {
            for (long i = 0; i < documents; i++)
            {
                Assert.That(held.TryGet(i, out var doc), Is.True);
                Assert.That(held.GetKey(doc, 1), Is.EqualTo(1));
            }

            Assert.That(Find(held, 1, 1), Has.Count.EqualTo(documents));
            Assert.That(whileHeld.Waiting, Is.GreaterThan(0), "replaced nodes wait for the reader");
        }

        lease.Dispose();
        for (var generation = 21; generation <= 30; generation++)
        {
            Commit(collection, documents, generation);
        }

        var after = collection.Pool;
        using var latest = collection.Read();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.Reused - whileHeld.Reused, Is.GreaterThan(after.Allocated - whileHeld.Allocated), "mostly reused");
            Assert.That(Find(latest.View, 1, 30), Has.Count.EqualTo(documents));
            Assert.That(after.Waiting, Is.LessThan(whileHeld.Waiting));
        }
    }

    [Test]
    public void Delete_removes_the_document_from_every_index()
    {
        var collection = new IndexedCollection(2, nodeCapacity: 4);
        using (var tx = collection.Begin())
        {
            for (var i = 0; i < 50; i++)
            {
                tx.Put([i, i % 5], 0, i, 1);
            }

            tx.Commit();
        }

        using (var tx = collection.Begin())
        {
            Assert.That(tx.Delete(7), Is.True);
            Assert.That(tx.Delete(7), Is.False);
            Assert.That(tx.Delete(1000), Is.False);
            tx.Commit();
        }

        using var lease = collection.Read();
        var view = lease.View;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.TryGet(7, out _), Is.False);
            Assert.That(Find(view, 1, 2), Does.Not.Contain(7L));
            Assert.That(Find(view, 1, 2), Has.Count.EqualTo(9));
            Assert.That(view.Count, Is.EqualTo(49));
        }
    }

    [Test]
    public void A_transaction_disposed_without_commit_changes_nothing()
    {
        var collection = new IndexedCollection(1);
        var before = collection.Current;
        using (var tx = collection.Begin())
        {
            tx.Put([1], 0, 0, 1);
        }

        Assert.That(collection.Current, Is.SameAs(before));
        using var next = collection.Begin();
        Assert.That(next.Version, Is.EqualTo(1));
    }

    [Test]
    public void Only_one_transaction_at_a_time()
    {
        var collection = new IndexedCollection(1);
        using var tx = collection.Begin();
        Assert.That(collection.Begin, Throws.InvalidOperationException);
    }

    [Test]
    public void Feed_builds_every_index_and_refuses_duplicate_primary_keys()
    {
        var collection = new IndexedCollection(2, nodeCapacity: 8);
        long[] primary = [5, 3, 9, 1];
        long[] secondary = [1, 2, 1, 2];
        var locations = new DocLocation[4];
        var view = collection.Feed([primary, secondary], locations);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.TryGet(9, out var doc), Is.True);
            Assert.That(doc, Is.EqualTo(2));
            Assert.That(view.Find(1, 1, []), Is.EqualTo(2));
            Assert.That(Find(view, 1, 2), Is.EqualTo(new[] { 3L, 1L }), "docs 1 and 3, in doc order");
            Assert.That(() => collection.Feed([[1, 1], [0, 0]], new DocLocation[2]), Throws.ArgumentException);
            Assert.That(collection.Current, Is.SameAs(view), "a failed feed publishes nothing");
        }
    }

    [Test, CancelAfter(30_000)]
    public void Readers_always_see_consistent_views_while_a_writer_commits(CancellationToken cancellationToken)
    {
        // Invariant of every committed view: key1 = key0 % 100 + 1000 * generation, the same generation for every
        // document, and key2 = generation. A reader that mixed two versions would see two generations or a
        // document missing from an index.
        const int documents = 2000;
        var collection = new IndexedCollection(3, nodeCapacity: 16);
        collection.Feed(
            [[.. Enumerable.Range(0, documents).Select(i => (long)i)], [.. Enumerable.Range(0, documents).Select(i => (long)(i % 100))], new long[documents]],
            new DocLocation[documents]);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var checks = 0L;
        var readers = Enumerable.Range(0, 4).Select(r => Task.Run(() =>
        {
            var random = new Random(r);
            var docs = new List<int>();
            while (!stop.IsCancellationRequested)
            {
                using (var lease = collection.Read())
                {
                    // Sometimes hold the view across commits, and check it again afterwards.
                    var error = Check(lease.View, random.Next(documents), docs);
                    if (error is null && random.Next(20) == 0)
                    {
                        Thread.Sleep(1);
                        error = Check(lease.View, random.Next(documents), docs);
                    }

                    if (error is not null)
                    {
                        errors.Enqueue(error);
                    }
                }

                Interlocked.Increment(ref checks);
            }
        })).ToArray();

        var commits = 0;
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && errors.IsEmpty)
        {
            using var tx = collection.Begin();
            var generation = tx.Version;
            for (long i = 0; i < documents; i++)
            {
                tx.Put([i, (i % 100) + (1000 * generation), generation], 0, 0, 1);
            }

            tx.Commit();
            commits++;
        }

        stop.Cancel();
        Task.WaitAll(readers, cancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Is.Empty);
            Assert.That(commits, Is.GreaterThan(10));
            Assert.That(Interlocked.Read(ref checks), Is.GreaterThan(1000));
            Assert.That(collection.Pool.Reused, Is.GreaterThan(collection.Pool.Allocated), "nodes are reused");
        }

        static string? Check(CollectionView view, long probe, List<int> docs)
        {
            if (!view.TryGet(probe, out var doc))
            {
                return $"v{view.Version}: {probe} missing";
            }

            var generation = view.GetKey(doc, 2);
            var key1 = view.GetKey(doc, 1);
            if (key1 != (probe % 100) + (1000 * generation))
            {
                return $"v{view.Version}: {probe} has key1 {key1} in generation {generation}";
            }

            docs.Clear();
            view.Find(1, key1, docs);
            if (docs.Count != documents / 100 || docs.Any(d => view.GetKey(d, 2) != generation))
            {
                return $"v{view.Version}: index 1 holds {docs.Count} docs for {key1}";
            }

            docs.Clear();
            return view.Find(2, generation, docs) != documents
                ? $"v{view.Version}: index 2 holds {docs.Count} docs for generation {generation}"
                : null;
        }
    }

    private static void Commit(IndexedCollection collection, int documents, long generation)
    {
        using var tx = collection.Begin();
        for (long i = 0; i < documents; i++)
        {
            tx.Put([i, generation], 0, 0, 1);
        }

        tx.Commit();
    }

    private static List<long> Find(CollectionView view, int keyIndex, long key)
    {
        var docs = new List<int>();
        view.Find(keyIndex, key, docs);
        return [.. docs.Select(d => view.GetKey(d, 0))];
    }
}
