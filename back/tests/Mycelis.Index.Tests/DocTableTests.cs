namespace Mycelis.Index.Tests;

public class DocTableTests
{
    [Test]
    public void Records_survive_growth_and_old_snapshots_keep_their_values()
    {
        var random = new Random(5);
        var reference = new List<(long[] Keys, DocLocation Location)>();
        var table = DocTable.Empty(2);
        var snapshots = new List<(DocTable Table, (long[] Keys, DocLocation Location)[] Records)>();

        for (var transaction = 1; transaction <= 40; transaction++)
        {
            var writer = new DocTableWriter(table);
            for (var i = 0; i < 1000; i++)
            {
                var keys = new long[] { random.NextInt64(), random.NextInt64() };
                var location = new DocLocation(random.Next(100), random.Next(), random.Next(1, 5000), transaction);
                if (reference.Count > 0 && random.Next(3) == 0)
                {
                    var doc = random.Next(reference.Count);
                    writer.Set(doc, keys, location);
                    reference[doc] = (keys, location);
                }
                else
                {
                    Assert.That(writer.Add(keys, location), Is.EqualTo(reference.Count));
                    reference.Add((keys, location));
                }
            }

            table = writer.Commit();
            snapshots.Add((table, [.. reference]));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(table.Count, Is.EqualTo(reference.Count));
            foreach (var (snapshot, records) in snapshots)
            {
                for (var doc = 0; doc < records.Length; doc += 7)
                {
                    Assert.That(snapshot.GetLocation(doc), Is.EqualTo(records[doc].Location), $"doc {doc}");
                    Assert.That(snapshot.GetKey(doc, 1), Is.EqualTo(records[doc].Keys[1]), $"doc {doc}");
                }
            }
        }
    }

    [Test]
    public void Remove_marks_the_document_and_counts_live_ones()
    {
        var writer = new DocTableWriter(DocTable.Empty(1));
        for (var i = 0; i < 100; i++)
        {
            writer.Add([i], new DocLocation(0, i, 10, 1));
        }

        writer.Remove(42, 2);
        writer.Remove(42, 2);
        var table = writer.Commit();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(table.Live, Is.EqualTo(99));
            Assert.That(table.Count, Is.EqualTo(100));
            Assert.That(table.GetLocation(42).IsRemoved, Is.True);
            Assert.That(table.GetKey(42, 0), Is.EqualTo(42));
            Assert.That(() => table.GetLocation(100), Throws.TypeOf<ArgumentOutOfRangeException>());
        }
    }
}
