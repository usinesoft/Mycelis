namespace Mycelis.Index.Tests;

public class BTreeTests
{
    [TestCase(4, 1)]
    [TestCase(5, 2)]
    [TestCase(8, 3)]
    [TestCase(64, 4)]
    public void Random_inserts_and_deletes_match_a_sorted_set(int capacity, int seed)
    {
        var random = new Random(seed);
        var reference = new SortedSet<(long Key, int Doc)>();
        var tree = BTree.Empty(capacity);

        for (var transaction = 0; transaction < 300; transaction++)
        {
            var writer = new BTreeWriter(tree);
            var operations = random.Next(1, 60);
            for (var i = 0; i < operations; i++)
            {
                // Few keys, so many docs share one and ranges cross leaves.
                long key = random.Next(0, 40);
                var doc = random.Next(0, 200);
                if (random.Next(3) == 0 && reference.Count > 0)
                {
                    var victim = reference.ElementAt(random.Next(reference.Count));
                    Assert.That(writer.Delete(victim.Key, victim.Doc), Is.True);
                    reference.Remove(victim);
                    Assert.That(writer.Delete(victim.Key, victim.Doc), Is.False, "deleted twice");
                }
                else
                {
                    Assert.That(writer.Insert(key, doc), Is.EqualTo(reference.Add((key, doc))));
                }
            }

            tree = writer.Commit();
            Check(tree, reference);
        }
    }

    [Test]
    public void Find_and_range_return_the_docs_in_order()
    {
        var random = new Random(7);
        var reference = new SortedSet<(long Key, int Doc)>();
        var writer = new BTreeWriter(BTree.Empty(4));
        for (var i = 0; i < 2000; i++)
        {
            long key = random.Next(0, 100);
            var doc = random.Next(0, 10_000);
            writer.Insert(key, doc);
            reference.Add((key, doc));
        }

        var tree = writer.Commit();
        using (Assert.EnterMultipleScope())
        {
            for (long key = -1; key <= 101; key++)
            {
                var docs = new List<int>();
                Assert.That(tree.Find(key, docs), Is.EqualTo(docs.Count));
                Assert.That(docs, Is.EqualTo(reference.Where(e => e.Key == key).Select(e => e.Doc)), $"key {key}");

                var found = tree.TryGetFirst(key, out var first);
                Assert.That(found, Is.EqualTo(docs.Count > 0));
                if (found)
                {
                    Assert.That(first, Is.EqualTo(docs[0]));
                }
            }

            var range = new List<int>();
            tree.Range(20, 30, range);
            Assert.That(range, Is.EqualTo(reference.Where(e => e.Key is >= 20 and <= 30).Select(e => e.Doc)));
        }
    }

    [Test]
    public void A_filtered_range_stops_at_its_limit_and_a_count_at_its_cap()
    {
        var writer = new BTreeWriter(BTree.Empty(4));
        for (var doc = 0; doc < 1000; doc++)
        {
            writer.Insert(doc % 100, doc);
        }

        var tree = writer.Commit();
        var even = new List<int>();
        var limited = new List<int>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.Range(10, 19, even, doc => doc % 2 == 0, 0), Is.EqualTo(50));
            Assert.That(even, Is.All.Matches<int>(doc => doc % 2 == 0 && doc % 100 is >= 10 and <= 19));
            Assert.That(tree.Range(10, 19, limited, doc => doc % 2 == 0, 7), Is.EqualTo(7));
            Assert.That(limited, Is.EqualTo(even.Take(7)));
            Assert.That(tree.CountRange(10, 19, long.MaxValue), Is.EqualTo(100));
            Assert.That(tree.CountRange(10, 19, 30), Is.EqualTo(30));
            Assert.That(tree.CountRange(10, 19, 0), Is.Zero);
            Assert.That(tree.CountRange(200, 300, 10), Is.Zero);
        }
    }

    [Test]
    public void A_snapshot_never_changes_after_later_commits()
    {
        var random = new Random(3);
        var tree = BTree.Empty(4);
        var snapshots = new List<(BTree Tree, (long, int)[] Entries)>();

        for (var transaction = 0; transaction < 200; transaction++)
        {
            var writer = new BTreeWriter(tree);
            for (var i = 0; i < 20; i++)
            {
                writer.Insert(random.Next(0, 50), random.Next(0, 500));
            }

            tree = writer.Commit();
            snapshots.Add((tree, tree.Entries().ToArray()));

            var deleter = new BTreeWriter(tree);
            foreach (var (key, doc) in tree.Entries().Where(_ => random.Next(4) == 0).ToArray())
            {
                deleter.Delete(key, doc);
            }

            tree = deleter.Commit();
            snapshots.Add((tree, tree.Entries().ToArray()));
        }

        using (Assert.EnterMultipleScope())
        {
            foreach (var (snapshot, entries) in snapshots)
            {
                Assert.That(snapshot.Entries(), Is.EqualTo(entries));
                Assert.That(snapshot.Count, Is.EqualTo(entries.Length));
            }
        }
    }

    [TestCase(1.0)]
    [TestCase(0.5)]
    public void A_built_tree_holds_the_input_and_takes_changes(double fill)
    {
        var entries = Enumerable.Range(0, 5000).Select(i => ((long)(i / 7), i)).ToArray();
        var tree = BTree.Build(entries.Select(e => e.Item1).ToArray(), entries.Select(e => e.i).ToArray(), 8, fill);
        var reference = new SortedSet<(long, int)>(entries);
        Check(tree, reference);

        var random = new Random(11);
        var writer = new BTreeWriter(tree);
        for (var i = 0; i < 3000; i++)
        {
            long key = random.Next(0, 800);
            var doc = random.Next(0, 6000);
            if (random.Next(2) == 0)
            {
                Assert.That(writer.Insert(key, doc), Is.EqualTo(reference.Add((key, doc))));
            }
            else
            {
                Assert.That(writer.Delete(key, doc), Is.EqualTo(reference.Remove((key, doc))));
            }
        }

        Check(writer.Commit(), reference);
        Check(tree, new SortedSet<(long, int)>(entries));
    }

    [Test]
    public void Build_refuses_unsorted_or_duplicate_entries()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => BTree.Build([2, 1], [0, 1]), Throws.ArgumentException);
            Assert.That(() => BTree.Build([1, 1], [3, 3]), Throws.ArgumentException);
        }
    }

    [Test]
    public void Deleting_everything_leaves_an_empty_tree_that_works()
    {
        var writer = new BTreeWriter(BTree.Empty(4));
        for (var i = 0; i < 500; i++)
        {
            writer.Insert(i % 13, i);
        }

        var tree = writer.Commit();
        writer = new BTreeWriter(tree);
        foreach (var (key, doc) in tree.Entries().ToArray())
        {
            Assert.That(writer.Delete(key, doc), Is.True);
        }

        Assert.That(writer.Insert(5, 5), Is.True);
        var after = writer.Commit();
        Assert.That(after.Entries(), Is.EqualTo(new[] { (5L, 5) }));
        Assert.That(after.Count, Is.EqualTo(1));
    }

    [Test]
    public void A_writer_copies_a_node_once_however_many_changes_it_makes()
    {
        var tree = BTree.Build(Enumerable.Range(0, 10_000).Select(i => (long)i).ToArray(), Enumerable.Range(0, 10_000).ToArray(), 64, 0.5);
        var writer = new BTreeWriter(tree);
        writer.Insert(5000, 1);
        var firstCost = writer.NodesCopied;
        for (var i = 0; i < 20; i++)
        {
            writer.Insert(5000, i + 2);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstCost, Is.EqualTo(tree.GetStats().Height), "one copy per level");
            Assert.That(writer.NodesCopied, Is.EqualTo(firstCost), "later changes reuse the copies");
        }
    }

    [Test]
    public void A_committed_writer_refuses_changes()
    {
        var writer = new BTreeWriter(BTree.Empty());
        writer.Commit();
        Assert.That(() => writer.Insert(1, 1), Throws.TypeOf<ObjectDisposedException>());
    }

    private static void Check(BTree tree, SortedSet<(long Key, int Doc)> reference)
    {
        Assert.That(tree.Entries(), Is.EqualTo(reference));
        Assert.That(tree.Count, Is.EqualTo(reference.Count));
    }
}
