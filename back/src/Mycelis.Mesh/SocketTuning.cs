namespace Mycelis.Mesh;

/// <summary>Process-wide socket settings of the .NET runtime, applied before the first socket is created.</summary>
public static class SocketTuning
{
    /// <summary>The runtime's switch: "1" runs socket continuations on the polling thread (Linux and macOS only).</summary>
    public const string InlineCompletionsVariable = "DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS";

    /// <summary>
    /// On Linux (and macOS), runs socket continuations on the thread that polls the sockets instead of handing each
    /// one to the thread pool: one thread wake-up less per receive. On a 4-core server it took the node's CPU for
    /// gets from 3.9 to 1.4 cores and gets from ~97K to ~152K/s (<c>results/2026-12-19-get-profile.md</c>). The price:
    /// a continuation that runs long delays every socket of that polling thread (there are few, often one), so code
    /// after a receive must hand long work to the thread pool, as the node does after 50 µs of a batch.
    /// <para>
    /// Must run before the first socket is created (the runtime reads the switch once). Leaves an explicit setting of
    /// <see cref="InlineCompletionsVariable"/> alone: set it to 0 to keep the default. Does nothing on Windows (I/O
    /// completion ports, no such switch).
    /// </para>
    /// </summary>
    /// <returns>Whether inline completions are on.</returns>
    public static bool EnableInlineCompletions()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        var current = Environment.GetEnvironmentVariable(InlineCompletionsVariable);
        if (current is null)
        {
            Environment.SetEnvironmentVariable(InlineCompletionsVariable, "1");
            return true;
        }

        return current == "1";
    }
}
