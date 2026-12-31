using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Mycelis.Mesh.Tests;

/// <summary>
/// Failure injection: clients write while a nemesis crashes, wipes, freezes and mutes nodes (at most a minority at a
/// time); then everything heals and the test checks that every copy converged and that no change confirmed as Done was
/// lost. Random but reproducible: the seed is printed, and <c>MYCELIS_CHAOS_SEED</c> replays it;
/// <c>MYCELIS_CHAOS_SECONDS</c> sets the length of the faulty phase (default 15).
/// </summary>
[CancelAfter(180_000)]
[Explicit("Failure injection: about 30 s, timing-sensitive; run it by name.")]
public class FailureInjectionTests
{
    private const int Writers = 4;
    private static readonly string[] Collections = ["a", "b", "@c"];

    private enum Fault
    {
        None,
        Crash,      // stopped, restarted from its files
        Wipe,       // stopped, restarted without its files
        Freeze,     // inactive: peers see it disabled, it still serves clients
        Mute,       // sends no heartbeats while active
        Drop,       // ignores the changes masters replicate to it
    }

    private sealed record Write(string Collection, string Key, string Value, DataChangeStatus? Status, string? Error);

    [TestCase(3)]
    [TestCase(5)]
    public async Task No_confirmed_change_is_lost_and_every_copy_converges(int nodes, CancellationToken cancellationToken)
    {
        var seed = int.TryParse(Environment.GetEnvironmentVariable("MYCELIS_CHAOS_SEED"), CultureInfo.InvariantCulture, out var given) ? given : Random.Shared.Next();
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("MYCELIS_CHAOS_SECONDS"), CultureInfo.InvariantCulture, out var length) ? length : 15;
        TestContext.Out.WriteLine($"seed {seed}, {nodes} nodes, {seconds} s of faults");
        var random = new Random(seed);
        var root = TempDirectory.Create();
        var log = new ConcurrentQueue<string>();
        var started = DateTime.UtcNow;
        void Note(string line) => log.Enqueue($"{(DateTime.UtcNow - started).TotalSeconds,6:F2}s {line}");

        try
        {
            await using var mesh = TestMesh.Create(nodes, root);
            mesh.StartAll();
            await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
            await mesh.WaitUntilAllActiveAsync(cancellationToken);
            foreach (var collection in Collections)
            {
                Assert.That((await mesh[0].ExecuteCollectionChangeAsync(CollectionChange.Add(collection), cancellationToken)).Status, Is.EqualTo(CollectionChangeStatus.Done));
            }

            await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => Collections.All(c => n.GetDataVersion(c) == 0)), cancellationToken);

            // Writers: unique keys, so a confirmed write must be found as written at the end.
            var addresses = mesh.Nodes.Select(n => n.Self).ToArray();
            var writes = new ConcurrentQueue<Write>();
            using var stopWriting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var writers = Enumerable.Range(0, Writers).Select(w => Task.Run(async () =>
            {
                var own = new Random(seed + w + 1);
                await using var client = new MeshClient(addresses, new MeshClientOptions
                {
                    RequestTimeout = TimeSpan.FromSeconds(2),
                    ConnectTimeout = TimeSpan.FromSeconds(1),
                    HealthCheckInterval = TimeSpan.FromMilliseconds(200),
                });
                for (var i = 0; !stopWriting.IsCancellationRequested; i++)
                {
                    var collection = Collections[own.Next(Collections.Length)];
                    var key = $"w{w}-{i}";
                    var value = $"{key}@{own.Next()}";
                    try
                    {
                        var result = await client.PutAsync(collection, new DataItem(key, [], Encoding.UTF8.GetBytes(value)), stopWriting.Token);
                        writes.Enqueue(new Write(collection, key, value, result.Status, null));
                    }
                    catch (OperationCanceledException) when (stopWriting.IsCancellationRequested)
                    {
                        writes.Enqueue(new Write(collection, key, value, null, "cancelled"));
                        break;
                    }
                    catch (Exception e) when (e is MeshClientException or TimeoutException or OperationCanceledException)
                    {
                        writes.Enqueue(new Write(collection, key, value, null, e.GetType().Name));
                    }

                    await Task.Delay(own.Next(2, 15), CancellationToken.None);
                }
            }, CancellationToken.None)).ToArray();

            // The nemesis: at most a minority faulty at any time.
            var faults = new Fault[nodes];
            var healAt = new DateTime[nodes];
            var minority = (nodes - 1) / 2;
            var end = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < end)
            {
                for (var rank = 0; rank < nodes; rank++)
                {
                    if (faults[rank] != Fault.None && DateTime.UtcNow >= healAt[rank])
                    {
                        Heal(mesh, rank, faults[rank]);
                        Note($"node {rank}: healed from {faults[rank]}");
                        faults[rank] = Fault.None;
                    }
                }

                if (faults.Count(f => f != Fault.None) < minority && random.Next(3) == 0)
                {
                    var healthy = Enumerable.Range(0, nodes).Where(r => faults[r] == Fault.None).ToList();
                    var rank = healthy[random.Next(healthy.Count)];
                    var fault = (Fault)(1 + random.Next(5));
                    await InjectAsync(mesh, rank, fault, root);
                    faults[rank] = fault;
                    healAt[rank] = DateTime.UtcNow.AddMilliseconds(random.Next(300, 3000));
                    Note($"node {rank}: {fault}");
                }

                await Task.Delay(random.Next(50, 500), cancellationToken);
            }

            // Heal everything, then stop the writers.
            for (var rank = 0; rank < nodes; rank++)
            {
                if (faults[rank] != Fault.None)
                {
                    Heal(mesh, rank, faults[rank]);
                    Note($"node {rank}: healed from {faults[rank]} (end)");
                }
            }

            await stopWriting.CancelAsync();
            await Task.WhenAll(writers);
            Note("writers stopped");

            // Convergence: same metadata everywhere, and every collection identical on every node.
            string Copy(MeshNode node, string collection) =>
                node.GetSnapshot(collection) is { } snapshot
                    ? $"v{snapshot.Version}: " + string.Join(",", snapshot.Items.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + "=" + Encoding.UTF8.GetString(e.Item!.Value)))
                    : "none";

            bool Converged() =>
                mesh.Nodes.Select(n => n.Metadata.Version).Distinct().Count() == 1
                && Collections.All(c => mesh.Nodes.Select(n => Copy(n, c)).Distinct().Count() == 1);

            var converged = false;
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (!converged && DateTime.UtcNow < deadline)
            {
                converged = Converged();
                await Task.Delay(converged ? 0 : 200, cancellationToken);
            }

            Note(converged ? "converged" : "did not converge");

            // Every confirmed write, on the converged copy.
            var all = writes.ToList();
            var held = Collections.ToDictionary(c => c, c => (mesh[0].GetItems(c) ?? []).ToDictionary(e => e.Key, e => Encoding.UTF8.GetString(e.Item!.Value)));
            var lost = all.Where(w => w.Status == DataChangeStatus.Done && held[w.Collection].GetValueOrDefault(w.Key) != w.Value).ToList();
            var lostNotReplicated = all.Count(w => w.Status == DataChangeStatus.NotReplicated && held[w.Collection].GetValueOrDefault(w.Key) != w.Value);
            var unknownApplied = all.Count(w => w.Status is null && held[w.Collection].ContainsKey(w.Key));

            TestContext.Out.WriteLine(string.Join(Environment.NewLine, log));
            TestContext.Out.WriteLine(
                $"writes {all.Count}: done {all.Count(w => w.Status == DataChangeStatus.Done)}, not replicated {all.Count(w => w.Status == DataChangeStatus.NotReplicated)} " +
                $"(lost {lostNotReplicated}), other statuses {all.Count(w => w.Status is not null and not DataChangeStatus.Done and not DataChangeStatus.NotReplicated)}, " +
                $"errors {all.Count(w => w.Status is null)} (applied anyway {unknownApplied})");
            TestContext.Out.WriteLine("statuses: " + string.Join(", ", all.GroupBy(w => w.Status?.ToString() ?? w.Error).Select(g => $"{g.Key} {g.Count()}")));
            foreach (var write in lost.Take(20))
            {
                TestContext.Out.WriteLine($"lost: {write.Collection}/{write.Key} = {write.Value}, now {held[write.Collection].GetValueOrDefault(write.Key) ?? "absent"}");
            }

            if (!converged)
            {
                foreach (var node in mesh.Nodes)
                {
                    TestContext.Out.WriteLine($"node {node.Rank}: metadata v{node.Metadata.Version}, {(node.IsActive ? "active" : "inactive")}, role {node.Role}, sees "
                        + string.Join(", ", mesh.Nodes.Where(p => p != node).Select(p => $"{p.Rank} {node.GetState(p.Self)}")));
                    foreach (var collection in Collections)
                    {
                        TestContext.Out.WriteLine("  " + node.DescribeData(collection));
                    }
                }

                // Where the copies differ from the first node's.
                foreach (var collection in Collections)
                {
                    var first = (mesh[0].GetSnapshot(collection)?.Items ?? []).ToDictionary(e => e.Key, e => Encoding.UTF8.GetString(e.Item!.Value));
                    foreach (var node in mesh.Nodes.Skip(1))
                    {
                        var other = (node.GetSnapshot(collection)?.Items ?? []).ToDictionary(e => e.Key, e => Encoding.UTF8.GetString(e.Item!.Value));
                        foreach (var key in first.Keys.Union(other.Keys).Where(k => first.GetValueOrDefault(k) != other.GetValueOrDefault(k)).Take(5))
                        {
                            TestContext.Out.WriteLine($"differs: {collection}/{key} node 0 {first.GetValueOrDefault(key) ?? "absent"}, node {node.Rank} {other.GetValueOrDefault(key) ?? "absent"}");
                        }
                    }
                }
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(converged, Is.True, $"every copy converges (seed {seed})");
                Assert.That(lost.Select(w => $"{w.Collection}/{w.Key}"), Is.Empty, $"no confirmed write is lost (seed {seed})");
                Assert.That(all.Count(w => w.Status == DataChangeStatus.Done), Is.GreaterThan(100), "the writers got through");
            }
        }
        finally
        {
            TempDirectory.Delete(root);
        }
    }

    private static async Task InjectAsync(TestMesh mesh, int rank, Fault fault, string root)
    {
        switch (fault)
        {
            case Fault.Crash:
                await mesh.StopAsync(rank);
                break;

            case Fault.Wipe:
                var self = mesh[rank].Self;
                await mesh.StopAsync(rank);
                TempDirectory.Delete(Path.Combine(root, self.Port.ToString(CultureInfo.InvariantCulture)));
                break;

            case Fault.Freeze:
                mesh[rank].Deactivate();
                break;

            case Fault.Mute:
                mesh[rank].HeartbeatsPaused = true;
                break;

            case Fault.Drop:
                mesh[rank].DropReplicatedChanges = true;
                break;
        }
    }

    private static void Heal(TestMesh mesh, int rank, Fault fault)
    {
        switch (fault)
        {
            case Fault.Crash or Fault.Wipe:
                mesh.StartAgain(rank);
                break;

            case Fault.Freeze:
                mesh[rank].Activate();
                break;

            case Fault.Mute:
                mesh[rank].HeartbeatsPaused = false;
                break;

            case Fault.Drop:
                mesh[rank].DropReplicatedChanges = false;
                break;
        }
    }
}
