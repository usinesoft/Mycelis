namespace Mycelis.Mesh;

/// <summary>
/// At most <c>limit</c> requests in flight on one connection, without a lock: one reader enters before it starts a
/// request and waits only when the limit is reached; any thread exits when a request ends. (A <see cref="SemaphoreSlim"/>
/// takes a lock on every release, which threads answering at once contend for.)
/// </summary>
internal sealed class RequestGate(int limit)
{
    private int count;
    private TaskCompletionSource? waiter;

    /// <summary>Takes a place; only one caller (the reader) may call it at a time.</summary>
    public ValueTask EnterAsync(CancellationToken cancellationToken) =>
        Interlocked.Increment(ref count) <= limit ? ValueTask.CompletedTask : WaitAsync(cancellationToken);

    /// <summary>Gives a place back, and wakes the reader if it waits for one.</summary>
    public void Exit()
    {
        // From limit + 1 to limit: the reader is over the limit and waits, or is about to.
        if (Interlocked.Decrement(ref count) == limit)
        {
            Interlocked.Exchange(ref waiter, null)?.TrySetResult();
        }
    }

    private async ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        var place = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref waiter, place);

        // A place freed before the waiter was set signalled nobody: check again.
        if (Volatile.Read(ref count) <= limit)
        {
            Interlocked.CompareExchange(ref waiter, null, place);
            return;
        }

        await place.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
