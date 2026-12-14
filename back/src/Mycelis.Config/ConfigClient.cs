using System.Text;
using System.Text.Json;
using Mycelis.Mesh;

namespace Mycelis.Config;

/// <summary>An export: the document of a collection without versions or delete markers.</summary>
/// <param name="Json">The document, indented; null unless Done.</param>
public sealed record ConfigExport(DataChangeStatus Status, long Version, NodeAddress? Master, string? Json);

/// <summary>A resolution: the value with every reference replaced, and the version of each collection it read.</summary>
/// <param name="Json">The resolved document or value, indented; null unless Done.</param>
/// <param name="Error">For Failed: every problem, one per line.</param>
public sealed record ConfigResolution(ProductStatus Status, string? Json, IReadOnlyDictionary<string, long> Versions, string? Error);

/// <summary>Versions a resolution depends on (<see cref="ConfigClient.VersionsAsync"/>).</summary>
/// <param name="Versions">The collection's version and those of the collections its references reach; empty unless Done.</param>
public sealed record ConfigVersions(ProductStatus Status, IReadOnlyDictionary<string, long> Versions, string? Error);

/// <summary>
/// The configuration store over a <see cref="IMeshClient"/>: collections are JSON documents (see
/// <see cref="ConfigDocument"/>), imported whole as a new version, exported raw, and resolved on demand by the
/// collection's master (<see cref="ConfigProduct"/>).
/// </summary>
public sealed class ConfigClient(IMeshClient client)
{
    /// <summary>Retries of a feed after creating its collection, while the new metadata reaches the nodes.</summary>
    private const int CreateRetries = 20;

    public IMeshClient Mesh { get; } = client ?? throw new ArgumentNullException(nameof(client));

    /// <summary>
    /// Replaces the content of <paramref name="collection"/> with the document <paramref name="json"/>: one new version
    /// for the whole document (Unchanged if it holds exactly that already). Creates the collection if it does not exist
    /// and <paramref name="create"/> is set.
    /// </summary>
    /// <exception cref="FormatException">The document is not a JSON object, or a value is invalid.</exception>
    public async Task<DataChangeResult> ImportAsync(string collection, string json, bool create = true, CancellationToken cancellationToken = default)
    {
        var items = ConfigDocument.Split(json);
        var result = await Mesh.FeedAsync(collection, items, cancellationToken).ConfigureAwait(false);
        if (result.Status != DataChangeStatus.UnknownCollection || !create)
        {
            return result;
        }

        var added = await Mesh.ChangeCollectionAsync(CollectionChange.Add(collection), cancellationToken).ConfigureAwait(false);
        if (added.Status is not (CollectionChangeStatus.Done or CollectionChangeStatus.AlreadyExists))
        {
            return result;
        }

        for (var attempt = 0; attempt < CreateRetries && result.Status is DataChangeStatus.UnknownCollection or DataChangeStatus.NotMaster; attempt++)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            result = await Mesh.FeedAsync(collection, items, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>The document of <paramref name="collection"/>, as it was imported and set: no version, no marker, no resolution.</summary>
    public async Task<ConfigExport> ExportAsync(string collection, CancellationToken cancellationToken = default)
    {
        var all = await Mesh.GetAllAsync(collection, cancellationToken).ConfigureAwait(false);
        return new ConfigExport(all.Status, all.Version, all.Master, all.Status == DataChangeStatus.Done ? ConfigDocument.Join(all.Entries) : null);
    }

    /// <summary>
    /// Sets one key to <paramref name="value"/> (JSON, or text stored as a JSON string, see
    /// <see cref="ConfigDocument.ParseValue"/>). An existing key keeps its position in the document; a new one goes last.
    /// </summary>
    /// <exception cref="FormatException">The value is not valid.</exception>
    public async Task<DataChangeResult> SetAsync(string collection, string key, string value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var json = ConfigDocument.ParseValue(value);
        var current = await Mesh.GetOneAsync(collection, key, cancellationToken).ConfigureAwait(false);
        if (current.Status != DataChangeStatus.Done)
        {
            return new DataChangeResult(current.Status, current.Version, current.Master);
        }

        return await Mesh.PutAsync(collection, new DataItem(key, current.Item?.Indexes ?? [], json), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves the whole document of <paramref name="collection"/>, or only <paramref name="key"/>, on its master.</summary>
    public async Task<ConfigResolution> ResolveAsync(string collection, string? key = null, CancellationToken cancellationToken = default)
    {
        var result = await Mesh.RequestAsync(
            collection, ConfigProduct.ResolveOperation, key is null ? [] : Encoding.UTF8.GetBytes(key), cancellationToken).ConfigureAwait(false);
        if (result.Status != ProductStatus.Done)
        {
            return new ConfigResolution(result.Status, null, new Dictionary<string, long>(), result.Error);
        }

        using var answer = JsonDocument.Parse(result.Body);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, ConfigDocument.Indented))
        {
            answer.RootElement.GetProperty("value").WriteTo(writer);
        }

        return new ConfigResolution(result.Status, Encoding.UTF8.GetString(stream.ToArray()) + Environment.NewLine, ReadVersions(answer), null);
    }

    /// <summary>
    /// The version of <paramref name="collection"/> and of every collection its references reach, read on its master:
    /// when none changed, its resolution did not change either. Much cheaper than <see cref="ResolveAsync"/> to poll.
    /// </summary>
    public async Task<ConfigVersions> VersionsAsync(string collection, CancellationToken cancellationToken = default)
    {
        var result = await Mesh.RequestAsync(collection, ConfigProduct.VersionsOperation, [], cancellationToken).ConfigureAwait(false);
        if (result.Status != ProductStatus.Done)
        {
            return new ConfigVersions(result.Status, new Dictionary<string, long>(), result.Error);
        }

        using var answer = JsonDocument.Parse(result.Body);
        return new ConfigVersions(result.Status, ReadVersions(answer), null);
    }

    private static Dictionary<string, long> ReadVersions(JsonDocument answer) =>
        answer.RootElement.GetProperty("versions").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt64(), StringComparer.Ordinal);
}
