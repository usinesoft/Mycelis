using System.Diagnostics.Tracing;

namespace Mycelis.Index.Benchmark;

/// <summary>
/// Garbage-collection pauses (from the runtime's own events: execution engine suspended → restarted), the time every
/// managed thread, readers included, stood still.
/// </summary>
internal sealed class GcMonitor : EventListener
{
    private const int SuspendBegin = 9;
    private const int RestartEnd = 3;

    private readonly Lock sync = new();
    private readonly List<double> pauses = [];
    private DateTime? suspendedAt;

    public (int Count, double TotalMs, double MaxMs, double P99Ms) Take()
    {
        // Events arrive asynchronously: give the last ones a moment.
        Thread.Sleep(200);
        lock (sync)
        {
            var sorted = pauses.Order().ToArray();
            pauses.Clear();
            return sorted.Length == 0
                ? (0, 0, 0, 0)
                : (sorted.Length, sorted.Sum(), sorted[^1], sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.99))]);
        }
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
        {
            EnableEvents(eventSource, EventLevel.Informational, (EventKeywords)0x1); // GC
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        lock (sync)
        {
            if (eventData.EventId == SuspendBegin)
            {
                suspendedAt = eventData.TimeStamp;
            }
            else if (eventData.EventId == RestartEnd && suspendedAt is { } start)
            {
                pauses.Add((eventData.TimeStamp - start).TotalMilliseconds);
                suspendedAt = null;
            }
        }
    }
}
