using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Mycelis.Config;
using Mycelis.Mesh;

namespace Mycelis.Extensions.Configuration;

/// <summary>
/// Configuration from the Mycelis configuration store: each collection of <see cref="MycelisConfigurationOptions.Collections"/>
/// is resolved on its master (every reference replaced) and flattened into keys like the JSON file provider does, later
/// collections overriding earlier ones.
/// <list type="bullet">
/// <item><b>Load</b> (at startup, and on <see cref="IConfigurationRoot.Reload"/>) blocks until the store answers, at most
/// <see cref="MycelisConfigurationOptions.LoadTimeout"/>. If it can not, the provider falls back on the cache file, then,
/// when <see cref="MycelisConfigurationOptions.Optional"/>, on no keys; otherwise it throws
/// <see cref="MycelisConfigurationException"/>. The reason goes to <see cref="MycelisConfigurationOptions.OnLoadError"/>.</item>
/// <item><b>Reload</b>: every <see cref="MycelisConfigurationOptions.ReloadInterval"/> it asks for the versions of the
/// collections and of the collections they reference (one small request per collection); when one changed it resolves
/// again, and fires the reload token if a value changed. A failed check keeps the current values and is retried at the
/// next interval, so a provider that started from the cache, or with no keys, catches up once the store answers.</item>
/// </list>
/// </summary>
public sealed class MycelisConfigurationProvider : ConfigurationProvider, IDisposable
{
    private readonly MycelisConfigurationOptions options;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private MeshClient? ownedClient;
    private IReadOnlyList<IReadOnlyDictionary<string, long>>? versions;
    private Task reloadLoop = Task.CompletedTask;
    private int reloading;
    private int disposed;

    public MycelisConfigurationProvider(MycelisConfigurationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Collections.Count == 0)
        {
            throw new ArgumentException("At least one collection is required.", nameof(options));
        }

        if (options.Client is null && options.Endpoints.Count == 0)
        {
            throw new ArgumentException("At least one endpoint (or a client) is required.", nameof(options));
        }

        this.options = options;
    }

    /// <summary>Where the current values come from.</summary>
    public MycelisConfigurationOrigin Origin { get; private set; }

    public override void Load()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        gate.Wait();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(options.LoadTimeout);
            try
            {
                var content = Task.Run(() => ReadStoreAsync(timeout.Token), CancellationToken.None).GetAwaiter().GetResult();
                Install(content, MycelisConfigurationOrigin.Store);
                SaveCache(content);
            }
            catch (Exception ex) when (Volatile.Read(ref disposed) == 0)
            {
                var error = Wrap(ex);
                options.OnLoadError?.Invoke(error);
                if (ReadCache() is { } cached)
                {
                    Install(cached, MycelisConfigurationOrigin.Cache);
                }
                else if (options.Optional)
                {
                    Data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    versions = null;
                    Origin = MycelisConfigurationOrigin.None;
                }
                else
                {
                    throw error;
                }
            }
        }
        finally
        {
            gate.Release();
        }

        StartReloading();
    }

    /// <summary>
    /// One reload check: reads the versions, and the values if a version changed (or the current values do not come
    /// from the store). Returns whether a value changed; the reload token has then fired. Failures go to
    /// <see cref="MycelisConfigurationOptions.OnLoadError"/> and keep the current values.
    /// </summary>
    internal async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        bool changed;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            timeout.CancelAfter(options.LoadTimeout);
            try
            {
                if (Origin == MycelisConfigurationOrigin.Store && versions is { } current && await UnchangedAsync(current, timeout.Token).ConfigureAwait(false))
                {
                    return false;
                }

                var content = await ReadStoreAsync(timeout.Token).ConfigureAwait(false);
                changed = Install(content, MycelisConfigurationOrigin.Store);
                SaveCache(content);
            }
            catch (Exception ex) when (!lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                options.OnLoadError?.Invoke(Wrap(ex));
                return false;
            }
        }
        finally
        {
            gate.Release();
        }

        if (changed)
        {
            OnReload();
        }

        return changed;
    }

    public override string ToString() => $"{nameof(MycelisConfigurationProvider)} ({string.Join(", ", options.Collections)}, from {Origin})";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lifetime.Cancel();
        try
        {
            reloadLoop.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The loop ends with the cancellation.
        }

        ownedClient?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        lifetime.Dispose();
    }

    private void StartReloading()
    {
        if (options.ReloadInterval > TimeSpan.Zero && Interlocked.Exchange(ref reloading, 1) == 0)
        {
            reloadLoop = Task.Run(ReloadLoopAsync, CancellationToken.None);
        }
    }

    private async Task ReloadLoopAsync()
    {
        using var timer = new PeriodicTimer(options.ReloadInterval, options.TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
            {
                await CheckAsync(lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // Disposed.
        }
    }

    private async Task<bool> UnchangedAsync(IReadOnlyList<IReadOnlyDictionary<string, long>> current, CancellationToken cancellationToken)
    {
        var config = new ConfigClient(await GetClientAsync(cancellationToken).ConfigureAwait(false));
        for (var i = 0; i < options.Collections.Count; i++)
        {
            var collection = options.Collections[i];
            var answer = await config.VersionsAsync(collection, cancellationToken).ConfigureAwait(false);
            if (answer.Status != ProductStatus.Done)
            {
                throw Refused(collection, answer.Status, answer.Error);
            }

            if (!SameVersions(answer.Versions, current[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Versions first, then the resolution: a change in between shows at the next check, never goes unseen.</summary>
    private async Task<StoreContent> ReadStoreAsync(CancellationToken cancellationToken)
    {
        var config = new ConfigClient(await GetClientAsync(cancellationToken).ConfigureAwait(false));
        List<StoredDocument> documents = [];
        foreach (var collection in options.Collections)
        {
            var known = await config.VersionsAsync(collection, cancellationToken).ConfigureAwait(false);
            if (known.Status != ProductStatus.Done)
            {
                throw Refused(collection, known.Status, known.Error);
            }

            var resolved = await config.ResolveAsync(collection, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (resolved.Status != ProductStatus.Done)
            {
                throw Refused(collection, resolved.Status, resolved.Error);
            }

            documents.Add(new StoredDocument(collection, known.Versions, resolved.Json!));
        }

        return new StoreContent(documents);
    }

    private async Task<IMeshClient> GetClientAsync(CancellationToken cancellationToken)
    {
        if (options.Client is { } given)
        {
            return given;
        }

        if (ownedClient is null)
        {
            List<NodeAddress> nodes = [];
            foreach (var endpoint in options.Endpoints)
            {
                nodes.Add(await NodeAddressResolver.ResolveAsync(endpoint, cancellationToken).ConfigureAwait(false));
            }

            var located = !string.IsNullOrWhiteSpace(options.Datacenter) || !string.IsNullOrWhiteSpace(options.Rack);
            ownedClient = new MeshClient(nodes, options.ClientOptions ?? new MeshClientOptions
            {
                PoolSize = 1,
                HealthCheckInterval = located ? TimeSpan.FromSeconds(10) : TimeSpan.Zero,
                Datacenter = options.Datacenter,
                Rack = options.Rack,
                UseTls = options.UseTls,
                Token = options.Token,
            });
        }

        return ownedClient;
    }

    /// <summary>Installs <paramref name="content"/> as the current values; returns whether a value changed.</summary>
    /// <exception cref="FormatException">A document is not an object, or has keys differing only by case.</exception>
    private bool Install(StoreContent content, MycelisConfigurationOrigin origin)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var document in content.Documents)
        {
            Dictionary<string, string?> keys;
            try
            {
                using var json = JsonDocument.Parse(document.Json);
                keys = JsonConfigurationFlattener.Flatten(json.RootElement);
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                throw new FormatException($"'{document.Collection}': {ex.Message}", ex);
            }

            foreach (var (key, value) in keys)
            {
                data[key] = value;
            }
        }

        var changed = data.Count != Data.Count
            || data.Any(pair => !Data.TryGetValue(pair.Key, out var old) || !string.Equals(old, pair.Value, StringComparison.Ordinal));
        Data = data;
        versions = [.. content.Documents.Select(d => d.Versions)];
        Origin = origin;
        return changed;
    }

    private void SaveCache(StoreContent content)
    {
        if (options.CacheFile is not { } path)
        {
            return;
        }

        // The cache holds resolved values in clear: none from secret collections unless allowed. An older cache file is
        // removed rather than kept as a fallback without the secrets.
        if (!options.CacheSecrets && content.Documents.Any(d => d.Versions.Keys.Any(MeshSecrets.IsSecret)))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                options.OnLoadError?.Invoke(e);
            }

            return;
        }

        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                writer.WriteStartArray("collections");
                foreach (var document in content.Documents)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", document.Collection);
                    writer.WriteStartObject("versions");
                    foreach (var (collection, version) in document.Versions.OrderBy(v => v.Key, StringComparer.Ordinal))
                    {
                        writer.WriteNumber(collection, version);
                    }

                    writer.WriteEndObject();
                    writer.WritePropertyName("value");
                    using (var value = JsonDocument.Parse(document.Json))
                    {
                        value.RootElement.WriteTo(writer);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            var full = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var temporary = full + ".tmp";
            File.WriteAllBytes(temporary, stream.ToArray());
            File.Move(temporary, full, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            options.OnLoadError?.Invoke(new MycelisConfigurationException($"Could not write the cache file '{path}': {ex.Message}", ex));
        }
    }

    /// <summary>The cache, if there is one for exactly these collections and it can be read.</summary>
    private StoreContent? ReadCache()
    {
        if (options.CacheFile is not { } path || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var cache = JsonDocument.Parse(File.ReadAllBytes(path));
            List<StoredDocument> documents = [];
            foreach (var entry in cache.RootElement.GetProperty("collections").EnumerateArray())
            {
                documents.Add(new StoredDocument(
                    entry.GetProperty("name").GetString()!,
                    entry.GetProperty("versions").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt64(), StringComparer.Ordinal),
                    entry.GetProperty("value").GetRawText()));
            }

            if (!documents.Select(d => d.Collection).SequenceEqual(options.Collections, StringComparer.Ordinal))
            {
                options.OnLoadError?.Invoke(new MycelisConfigurationException($"The cache file '{path}' holds other collections: not used."));
                return null;
            }

            return new StoreContent(documents);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            options.OnLoadError?.Invoke(new MycelisConfigurationException($"Could not read the cache file '{path}': {ex.Message}", ex));
            return null;
        }
    }

    private MycelisConfigurationException Wrap(Exception ex) => ex switch
    {
        MycelisConfigurationException known => known,
        OperationCanceledException => new MycelisConfigurationException($"The configuration store did not answer within {options.LoadTimeout}.", ex),
        _ => new MycelisConfigurationException($"Could not read the configuration from the store: {ex.Message}", ex),
    };

    private static MycelisConfigurationException Refused(string collection, ProductStatus status, string? error) => new(status switch
    {
        ProductStatus.UnknownCollection => $"'{collection}': no such collection.",
        ProductStatus.Failed => $"'{collection}' can not be resolved:{Environment.NewLine}{error}",
        ProductStatus.UnknownOperation => $"'{collection}': the store does not run the configuration product.",
        _ => $"'{collection}': {status}.",
    });

    private static bool SameVersions(IReadOnlyDictionary<string, long> a, IReadOnlyDictionary<string, long> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var version) && version == pair.Value);

    private sealed record StoredDocument(string Collection, IReadOnlyDictionary<string, long> Versions, string Json);

    private sealed record StoreContent(IReadOnlyList<StoredDocument> Documents);
}

/// <summary>Where a <see cref="MycelisConfigurationProvider"/>'s current values come from.</summary>
public enum MycelisConfigurationOrigin
{
    /// <summary>Nothing loaded: the store could not be read, there was no cache and the source is optional.</summary>
    None = 0,

    /// <summary>Read from the store.</summary>
    Store = 1,

    /// <summary>Read from the cache file, because the store could not be read.</summary>
    Cache = 2,
}
