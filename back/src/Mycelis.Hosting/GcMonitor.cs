using System.Runtime;

namespace Mycelis.Hosting;

/// <summary>
/// Watches the garbage collector's pauses (for <c>/api/runtime</c>): it samples the last collection every
/// <see cref="Interval"/> and records each new one per generation (count, total and longest pause, a histogram).
/// Works in a Native AOT process, where no diagnostics tool attaches. Two collections within one interval count once,
/// the other in <see cref="Snapshot.Missed"/>.
/// </summary>
internal sealed class GcMonitor : BackgroundService
{
    /// <summary>How often the last collection is checked.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(10);

    /// <summary>Upper bounds of the histogram's buckets, in milliseconds; a last bucket holds the longer pauses.</summary>
    public static readonly double[] BucketBounds = [1, 5, 10, 20, 50, 100];

    private readonly Lock sync = new();
    private readonly Generation[] generations = [new(), new(), new()];
    private long lastIndex;
    private long missed;

    private sealed class Generation
    {
        public long Seen;
        public double TotalPauseMs;
        public double MaxPauseMs;
        public readonly long[] Histogram = new long[BucketBounds.Length + 1];
    }

    /// <summary>What has been seen since the process started.</summary>
    public sealed record Snapshot(long Missed, GenerationSnapshot[] Generations);

    /// <summary>The collections of one generation that were seen: count, total and longest pause, histogram.</summary>
    public sealed record GenerationSnapshot(int Generation, long Seen, double TotalPauseMs, double MaxPauseMs, long[] Histogram);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                Sample();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public Snapshot Read()
    {
        Sample();
        lock (sync)
        {
            return new Snapshot(missed, [.. generations.Select((g, i) => new GenerationSnapshot(i, g.Seen, g.TotalPauseMs, g.MaxPauseMs, [.. g.Histogram]))]);
        }
    }

    private void Sample()
    {
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        lock (sync)
        {
            if (info.Index <= lastIndex)
            {
                return;
            }

            if (lastIndex > 0)
            {
                missed += info.Index - lastIndex - 1;
            }

            lastIndex = info.Index;
            var pause = 0.0;
            foreach (var duration in info.PauseDurations)
            {
                pause += duration.TotalMilliseconds;
            }

            var generation = generations[Math.Clamp(info.Generation, 0, generations.Length - 1)];
            generation.Seen++;
            generation.TotalPauseMs += pause;
            generation.MaxPauseMs = Math.Max(generation.MaxPauseMs, pause);
            var bucket = 0;
            while (bucket < BucketBounds.Length && pause > BucketBounds[bucket])
            {
                bucket++;
            }

            generation.Histogram[bucket]++;
        }
    }

    /// <summary>The GC's mode and totals, with the pauses seen.</summary>
    public static RuntimeResponse Describe(Snapshot seen)
    {
        var info = GC.GetGCMemoryInfo();
        return new RuntimeResponse(
            GCSettings.IsServerGC,
            GCSettings.LatencyMode.ToString(),
            Environment.ProcessorCount,
            info.HeapSizeBytes,
            info.TotalCommittedBytes,
            info.FragmentedBytes,
            GC.GetTotalAllocatedBytes(),
            GC.GetTotalPauseDuration().TotalMilliseconds,
            [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)],
            BucketBounds,
            seen);
    }
}

internal sealed record RuntimeResponse(
    bool ServerGc,
    string LatencyMode,
    int ProcessorCount,
    long HeapBytes,
    long CommittedBytes,
    long FragmentedBytes,
    long AllocatedBytes,
    double TotalPauseMs,
    int[] Collections,
    double[] PauseBucketBoundsMs,
    GcMonitor.Snapshot Pauses);
