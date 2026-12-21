using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Mycelis.Shell;

namespace Mycelis.Cache.Cli;

/// <summary>
/// The cache's commands, on two test types (<see cref="Customer"/>, <see cref="Invoice"/>), in the collections
/// <c>customers</c> and <c>invoices</c>: <c>mock</c> fills them with generated data (feed or upsert), <c>query</c>
/// benchmarks a query, <c>show</c> prints its result as JSON. Queries name the keys: <c>customer=42 date=[20250101..)</c>.
/// </summary>
public static class CacheCommands
{
    private const string Types = "customers|invoices";

    // Indented, and readable: quotes and non-ASCII text not escaped (the output is a console, not HTML).
    private static readonly IndentedJson Indented = new(new JsonSerializerOptions(IndentedJson.Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static void Register(CommandShell shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        var output = shell.Output;
        var master = new CacheClient(shell.Client);
        var replicas = new CacheClient(shell.Client, readFromReplicas: true);
        var data = new Dictionary<int, MockData>();

        shell.Add(new Command(
            "mock",
            "Fill a collection with generated items, ids from --start: 'feed' replaces its content (one streamed feed, the default), 'put' upserts in batches. " +
            "Invoices go to --customers customers (default: a tenth of the count).",
            (a, ct) => Guarded(output, async () =>
            {
                var (words, options) = Split(a);
                if (words.Count is < 2 or > 3 || !long.TryParse(words[1], CultureInfo.InvariantCulture, out var count) || count < 0
                    || (words.Count == 3 && words[2] is not ("feed" or "put")))
                {
                    await Usage(output, $"mock <{Types}> <count> [feed|put] [--start=1] [--customers=N] [--seed=1] [--batch=1000] [--collection=<name>]");
                    return;
                }

                var feed = words.Count < 3 || words[2] == "feed";
                var start = Long(options, "start", 1);
                var batch = (int)Long(options, "batch", 1000);
                var seed = (int)Long(options, "seed", 1);
                if (!data.TryGetValue(seed, out var mock))
                {
                    data[seed] = mock = new MockData(seed);
                }

                var clock = Stopwatch.StartNew();
                long? version;
                switch (Type(words[0]))
                {
                    case "customers":
                        var customers = Collection(master, options, "customers", TestSchemas.Customers);
                        await customers.EnsureCreatedAsync(ct);
                        var newCustomers = Ids(start, count).Select(mock.Customer);
                        version = feed ? await customers.FeedAsync(newCustomers, ct) : await Upsert(customers.PutAllAsync(newCustomers, batch, cancellationToken: ct));
                        break;

                    default:
                        var customerCount = Long(options, "customers", Math.Max(1, count / 10));
                        var invoices = Collection(master, options, "invoices", TestSchemas.Invoices);
                        await invoices.EnsureCreatedAsync(ct);
                        var newInvoices = Ids(start, count).Select(id => mock.Invoice(id, customerCount));
                        version = feed ? await invoices.FeedAsync(newInvoices, ct) : await Upsert(invoices.PutAllAsync(newInvoices, batch, cancellationToken: ct));
                        break;
                }

                var seconds = clock.Elapsed.TotalSeconds;
                await output.WriteLineAsync(
                    $"{(feed ? "Fed" : "Put")} {count:N0} {Type(words[0])} (ids {start:N0}-{start + count - 1:N0}) in {seconds:0.0} s, " +
                    $"{count / Math.Max(seconds, 1e-6):N0}/s{(version is null ? $", batches of {batch:N0}, 4 in flight" : $"; version {version}")}.");
            }),
            "generate")
        {
            Arguments = $"<{Types}> <count> [feed|put] [--start=N] [--customers=N] [--seed=N] [--batch=N]",
        });

        shell.Add(new Command(
            "query",
            "Benchmark a query: run it from --concurrency callers for --seconds, report queries/s, items and latencies (values not deserialized). " +
            "Any collection: keys by the names in its settings, or by index. " +
            "--stream reads the result page by page (any size), else in one answer (up to 16 MiB); --limit=N, --replicas to read from every node.",
            (a, ct) => Guarded(output, async () =>
            {
                var (words, options) = Split(a);
                if (words.Count < 1)
                {
                    await Usage(output, $"query <{Types}|collection> [<query>] [--seconds=5] [--concurrency=16] [--limit=N] [--stream] [--replicas] [--collection=<name>]");
                    return;
                }

                var collection = options.GetValueOrDefault("collection") ?? TestType(words[0]) ?? words[0];
                var settings = await KeysOf(master, collection, TestType(words[0]), ct);
                var query = CacheQuery.Parse(string.Join(' ', words.Skip(1)), (int)Long(options, "limit", 0), settings is null ? null : settings.IndexOf);
                var client = options.ContainsKey("replicas") ? replicas : master;
                var stream = options.ContainsKey("stream");
                await BenchmarkAsync(output, client, collection, query, settings?.Names, stream, (int)Long(options, "concurrency", 16), Long(options, "seconds", 5), ct);
            }))
        {
            Arguments = $"<{Types}|collection> [<query>] [--seconds=N] [--concurrency=N] [--limit=N] [--stream] [--replicas]",
        });

        shell.Add(new Command(
            "show",
            "Run a query and print the items as JSON (the first --limit, default 20; --all for every one), in the order of its first key. " +
            "No query = the whole collection by id.",
            (a, ct) => Guarded(output, async () =>
            {
                var (words, options) = Split(a);
                if (words.Count < 1)
                {
                    await Usage(output, $"show <{Types}> [<query>] [--limit=20] [--all] [--replicas] [--collection=<name>]");
                    return;
                }

                var client = options.ContainsKey("replicas") ? replicas : master;
                var limit = options.ContainsKey("all") ? int.MaxValue : (int)Long(options, "limit", 20);
                var text = string.Join(' ', words.Skip(1));
                if (Type(words[0]) == "customers")
                {
                    await ShowAsync(output, Collection(client, options, "customers", TestSchemas.Customers), text, limit, Indented.ListCustomer, ct);
                }
                else
                {
                    await ShowAsync(output, Collection(client, options, "invoices", TestSchemas.Invoices), text, limit, Indented.ListInvoice, ct);
                }
            }))
        {
            Arguments = $"<{Types}> [<query>] [--limit=N] [--all] [--replicas]",
        });

        shell.Add(new Command(
            "keys",
            "Show the keys of a collection, from its settings (key 0 first), or of the test types.",
            (a, ct) => Guarded(output, async () =>
            {
                var (words, _) = Split(a);
                if (words.Count == 1)
                {
                    var metadata = await shell.Client.GetMetadataAsync(ct);
                    if (!metadata.Contains(words[0]))
                    {
                        await output.WriteLineAsync($"No collection '{words[0]}'.");
                        return;
                    }

                    var settings = await master.SettingsAsync(words[0], ct);
                    await output.WriteLineAsync(
                        settings is null ? $"{words[0]}: no settings, the servers' default key count; keys by index (0=..)."
                        : settings.Names is null ? $"{words[0]}: {settings.Keys} keys, unnamed; keys by index (0=.., 1=..)."
                        : $"{words[0]}: {string.Join(", ", settings.Names)}");
                    return;
                }

                await output.WriteLineAsync($"customers: {string.Join(", ", TestSchemas.Customers.KeyNames)}   (country: ISO numeric code, e.g. 250 France, 840 United States; since: yyyyMMdd)");
                await output.WriteLineAsync($"invoices:  {string.Join(", ", TestSchemas.Invoices.KeyNames)}   (customer: its id; date: yyyyMMdd; total: in cents)");
                await output.WriteLineAsync("Queries: customer=42 date=[20250101..20250331] | total>=100000 | country=250 since=(..20200101) | id=[1..100)");
            }))
        {
            Arguments = "[<collection>]",
        });
    }

    private static async Task ShowAsync<T>(
        TextWriter output, CacheCollection<T> collection, string text, int limit, JsonTypeInfo<List<T>> json, CancellationToken cancellationToken)
        where T : class
    {
        var query = collection.Schema.Parse(text);
        var items = new List<T>();
        var more = false;
        var pageItems = limit == int.MaxValue ? CachePageRequest.DefaultMaxItems : Math.Clamp(limit + 1, 1, CachePageRequest.DefaultMaxItems);
        await foreach (var item in collection.StreamAsync(query, pageItems, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (items.Count == limit)
            {
                more = true;
                break;
            }

            items.Add(item);
        }

        await output.WriteLineAsync(JsonSerializer.Serialize(items, json));
        await output.WriteLineAsync(more
            ? $"{items.Count:N0} shown, more match (--limit=N or --all)."
            : $"{items.Count:N0} item{(items.Count == 1 ? "" : "s")}.");
    }

    private static async Task BenchmarkAsync(
        TextWriter output, CacheClient client, string collection, CacheQuery query, IReadOnlyList<string>? keyNames, bool stream, int concurrency, long seconds, CancellationToken cancellationToken)
    {
        // One run first: the result's size, and the collection exists.
        var clock = Stopwatch.StartNew();
        var (items, bytes) = await RunAsync(client, collection, query, stream, cancellationToken);
        await output.WriteLineAsync($"{query.ToString(keyNames)}: {items:N0} items, {bytes / 1024.0:N1} KiB of values, {clock.Elapsed.TotalMilliseconds:N1} ms alone.");

        var duration = TimeSpan.FromSeconds(seconds);
        var latencies = new List<double>[Math.Max(1, concurrency)];
        long errors = 0;
        string? firstError = null;
        clock.Restart();
        await Task.WhenAll(Enumerable.Range(0, latencies.Length).Select(w => Task.Run(async () =>
        {
            var mine = latencies[w] = [];
            while (clock.Elapsed < duration && !cancellationToken.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                try
                {
                    await RunAsync(client, collection, query, stream, cancellationToken);
                    mine.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                catch (Exception ex) when (ex is CacheException or Mesh.MeshClientException)
                {
                    Interlocked.Increment(ref errors);
                    Interlocked.CompareExchange(ref firstError, ex.Message, null);
                }
            }
        }, cancellationToken)));

        var elapsed = clock.Elapsed.TotalSeconds;
        var all = latencies.SelectMany(l => l).Order().ToArray();
        string P(double q) => all.Length == 0 ? "-" : $"{all[Math.Min(all.Length - 1, (int)(all.Length * q))]:0.00} ms";
        await output.WriteLineAsync(
            $"{all.Length / elapsed:N0} queries/s ({all.Length * items / elapsed:N0} items/s, {all.Length * bytes / elapsed / (1 << 20):N1} MiB/s) " +
            $"from {latencies.Length} callers in {elapsed:0.0} s{(stream ? ", streamed" : "")}; latency p50 {P(0.5)}, p99 {P(0.99)}, " +
            $"max {(all.Length == 0 ? "-" : $"{all[^1]:0.00} ms")}; errors {errors}{(firstError is null ? "" : $" ({firstError})")}.");
    }

    private static async Task<(long Items, long Bytes)> RunAsync(CacheClient client, string collection, CacheQuery query, bool stream, CancellationToken cancellationToken)
    {
        long items = 0, bytes = 0;
        if (stream)
        {
            await foreach (var (_, value) in client.StreamAsync(collection, query, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                items++;
                bytes += value.Length;
            }
        }
        else
        {
            foreach (var (_, value) in await client.QueryAsync(collection, query, cancellationToken).ConfigureAwait(false))
            {
                items++;
                bytes += value.Length;
            }
        }

        return (items, bytes);
    }

    private static async Task<long?> Upsert(Task<long> put)
    {
        await put;
        return null;
    }

    private static CacheCollection<T> Collection<T>(CacheClient client, Dictionary<string, string?> options, string type, CacheSchema<T> schema)
        where T : class =>
        new(client, options.GetValueOrDefault("collection") ?? type, schema);

    private static IEnumerable<long> Ids(long start, long count)
    {
        for (var id = start; id < start + count; id++)
        {
            yield return id;
        }
    }

    private static string Type(string word) => TestType(word) ?? throw new ArgumentException($"Unknown type '{word}': {Types}.");

    private static string? TestType(string word) => word.ToLowerInvariant() switch
    {
        "customers" or "customer" => "customers",
        "invoices" or "invoice" => "invoices",
        _ => null,
    };

    /// <summary>
    /// The keys of <paramref name="collection"/>: from its settings when they name them, else those of the test type
    /// (a collection made before names were stored), else its settings or null (keys by index).
    /// </summary>
    private static async Task<CacheSettings?> KeysOf(CacheClient client, string collection, string? type, CancellationToken cancellationToken)
    {
        var settings = await client.SettingsAsync(collection, cancellationToken);
        return settings?.Names is not null ? settings
            : type == "customers" ? TestSchemas.Customers.Settings
            : type == "invoices" ? TestSchemas.Invoices.Settings
            : settings;
    }

    /// <summary>The words, and the options (<c>--name=value</c>, or <c>--name</c> with a null value).</summary>
    private static (List<string> Words, Dictionary<string, string?> Options) Split(string[] arguments)
    {
        var words = new List<string>();
        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var argument in arguments)
        {
            if (argument.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = argument.IndexOf('=', StringComparison.Ordinal);
                options[equals < 0 ? argument[2..] : argument[2..equals]] = equals < 0 ? null : argument[(equals + 1)..];
            }
            else
            {
                words.Add(argument);
            }
        }

        return (words, options);
    }

    private static long Long(Dictionary<string, string?> options, string name, long fallback) =>
        !options.TryGetValue(name, out var text) ? fallback
        : long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value
        : throw new ArgumentException($"--{name} needs a whole number (--{name}=N).");

    private static async Task<bool> Guarded(TextWriter output, Func<Task> run)
    {
        try
        {
            await run();
        }
        catch (CacheException ex)
        {
            await output.WriteLineAsync($"error: {ex.Message}");
        }

        return true;
    }

    private static async Task Usage(TextWriter output, string usage) => await output.WriteLineAsync($"Usage: {usage}");
}
