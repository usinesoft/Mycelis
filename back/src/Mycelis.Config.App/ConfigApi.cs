using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Mycelis.Mesh;

namespace Mycelis.Config.App;

/// <summary>
/// The configuration stores' HTTP API, for the application's UI: list, create, rename and remove collections, read a
/// document with the version of each value, save it whole or one value at a time (refused with 409 when a value changed
/// since it was read), resolve it, and export or import every collection as files. Every call names its environment
/// (<c>env=</c>) and goes through the mesh client of the token the browser signed in with (<see cref="ConfigSession"/>):
/// the mesh checks the rights. Collection names and keys go in query strings or bodies, never in the path: they may
/// hold any character.
/// </summary>
public static class ConfigApi
{
    public static IEndpointRouteBuilder MapConfigApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        // The group in a variable of its own type: the request delegate generator does not see through
        // AddEndpointFilter's generic return, and without it the endpoints fall back to reflection (fails under AOT).
        RouteGroupBuilder api = app.MapGroup("/api/config");
        api.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (Exception e) when (e is FormatException or ArgumentException)
            {
                return Error(StatusCodes.Status422UnprocessableEntity, e.Message);
            }
            catch (SignInRequiredException e)
            {
                return Json(new ErrorResponse(e.Message, Environment: e.Environment), Context.ErrorResponse, StatusCodes.Status401Unauthorized);
            }
            catch (MeshAccessDeniedException e)
            {
                // The token's role does not allow it, or the token is no longer valid (renewed, removed): the mesh says which.
                return Error(StatusCodes.Status403Forbidden, e.Message);
            }
            catch (MeshClientException e)
            {
                return Error(StatusCodes.Status503ServiceUnavailable, e.Message);
            }
        });

        api.MapGet("/collections", async ([FromServices] ConfigSession session, CancellationToken cancellationToken) =>
        {
            var metadata = await session.Mesh.GetMetadataAsync(cancellationToken);
            return Json(new CollectionListResponse([.. metadata.Collections.Where(c => !MeshAccess.IsReserved(c))], metadata.Version), Context.CollectionListResponse);
        });

        // For the UI's refresh: the metadata version, and the version of the collection shown (null: unknown collection).
        api.MapGet("/status", async (string? name, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
        {
            var metadata = await session.Mesh.GetMetadataAsync(cancellationToken);
            long? version = null;
            if (!string.IsNullOrEmpty(name) && metadata.Contains(name))
            {
                var versions = await new ConfigClient(session.Mesh).VersionsAsync(name, cancellationToken);
                version = versions.Status == ProductStatus.Done && versions.Versions.TryGetValue(name, out var v) ? v : null;
            }

            return Json(new StatusResponse(metadata.Version, version), Context.StatusResponse);
        });

        api.MapPost("/collections", async (CreateRequest request, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
        {
            var added = await session.Mesh.ChangeCollectionAsync(CollectionChange.Add(request.Name), cancellationToken);
            if (added.Status != CollectionChangeStatus.Done || string.IsNullOrWhiteSpace(request.Document))
            {
                return FromCollectionChange(added);
            }

            // the new master takes the collection over first: the import retries meanwhile
            var imported = await new ConfigClient(session.Mesh).ImportAsync(request.Name, request.Document, cancellationToken: cancellationToken);
            return FromDataChange(imported);
        });

        api.MapGet("/collection", async (string name, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
        {
            var read = await new ConfigClient(session.Mesh).ReadAsync(name, cancellationToken);
            if (read.Status != DataChangeStatus.Done)
            {
                return FromDataChange(new DataChangeResult(read.Status, read.Version, read.Master));
            }

            ValueResponse[] values = [.. read.Values.Select(v => new ValueResponse(v.Key, v.Version, v.Json))];
            return Json(new DocumentResponse(name, read.Version, read.Master?.ToString(), read.Json!, values), Context.DocumentResponse);
        });

        api.MapPut("/collection", async (string name, SaveRequest request, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
            FromDataChange(await new ConfigClient(session.Mesh).SaveAsync(name, request.Document, request.Versions ?? [], cancellationToken)));

        api.MapDelete("/collection", async (string name, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
            FromCollectionChange(await session.Mesh.ChangeCollectionAsync(CollectionChange.Remove(name), cancellationToken)));

        api.MapPost("/rename", async (RenameRequest request, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
            FromCollectionChange(await session.Mesh.ChangeCollectionAsync(CollectionChange.Rename(request.Name, request.NewName), cancellationToken)));

        api.MapGet("/resolve", async (string name, string? key, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
        {
            var resolved = await new ConfigClient(session.Mesh).ResolveAsync(name, string.IsNullOrEmpty(key) ? null : key, cancellationToken);
            return resolved.Status switch
            {
                ProductStatus.Done => Json(new ResolveResponse(resolved.Json!, new(resolved.Versions, StringComparer.Ordinal)), Context.ResolveResponse),
                ProductStatus.Failed => Error(StatusCodes.Status422UnprocessableEntity, resolved.Error ?? "The resolution failed."),
                ProductStatus.UnknownCollection => Error(StatusCodes.Status404NotFound, $"No collection '{name}'."),
                _ => Error(StatusCodes.Status503ServiceUnavailable, $"The resolution failed: {resolved.Status}."),
            };
        });

        api.MapPut("/value", async (string name, SetValueRequest request, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
            FromDataChange(await new ConfigClient(session.Mesh).SetAsync(name, request.Key, request.Value, request.Version, cancellationToken)));

        api.MapDelete("/value", async (string name, string key, long? version, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
            FromDataChange(await new ConfigClient(session.Mesh).DeleteAsync(name, key, version, cancellationToken)));

        // every collection as files (ConfigFiles: one <name>.json each), and back: the dashboard writes them to a folder
        api.MapGet("/export", async ([FromServices] ConfigSession session, CancellationToken cancellationToken) =>
        {
            IReadOnlyList<ConfigFileDocument> documents;
            try
            {
                documents = await ConfigFiles.ReadAllAsync(new ConfigClient(session.Mesh), cancellationToken);
            }
            catch (InvalidOperationException e)
            {
                return Error(StatusCodes.Status409Conflict, e.Message);
            }

            ExportFile[] files = [.. documents.Select(d => new ExportFile(d.Collection, d.File, d.Version, d.Json, d.Error))];
            return Json(new ExportResponse(files), Context.ExportResponse);
        });

        api.MapGet("/export.zip", async ([FromServices] ConfigSession session, CancellationToken cancellationToken) =>
        {
            IReadOnlyList<ConfigFileDocument> documents;
            try
            {
                documents = await ConfigFiles.ReadAllAsync(new ConfigClient(session.Mesh), cancellationToken);
            }
            catch (InvalidOperationException e)
            {
                return Error(StatusCodes.Status409Conflict, e.Message);
            }

            if (documents.Where(d => d.Json is null).Select(d => $"'{d.Collection}': {d.Error}").ToList() is { Count: > 0 } failed)
            {
                return Error(StatusCodes.Status503ServiceUnavailable, "Not exported: " + string.Join("; ", failed));
            }

            using var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var document in documents)
                {
                    using var entry = archive.CreateEntry(document.File).Open(); // in memory
                    entry.Write(new UTF8Encoding(false).GetBytes(document.Json!));
                }
            }

            return TypedResults.File(zip.ToArray(), "application/zip", "configuration.zip");
        });

        api.MapPost("/import", async (ImportRequest request, [FromServices] ConfigSession session, CancellationToken cancellationToken) =>
        {
            var entries = await ConfigFiles.ImportAllAsync(
                new ConfigClient(session.Mesh), request.Files.Select(f => new ConfigFile(f.Name, f.Document)), request.Delete, request.DryRun, cancellationToken);
            FileEntryResponse[] answer =
                [.. entries.Select(e => new FileEntryResponse(e.Collection, e.File, JsonNamingPolicy.CamelCase.ConvertName(e.Action.ToString()), e.Version, e.Error))];
            return Json(new ImportResponse(answer), Context.ImportResponse);
        });

        return app;
    }

    private static ConfigApiJsonContext Context => ConfigApiJsonContext.Default;

    private static IResult Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, int status = StatusCodes.Status200OK) =>
        TypedResults.Json(value, typeInfo, statusCode: status);

    private static IResult Error(int status, string message, string? key = null, long? version = null) =>
        Json(new ErrorResponse(message, key, version), Context.ErrorResponse, status);

    /// <summary>A data change's answer: 200 with the new version, or the error with its HTTP status.</summary>
    internal static IResult FromDataChange(DataChangeResult result) => result.Status switch
    {
        DataChangeStatus.Done or DataChangeStatus.Unchanged or DataChangeStatus.NotReplicated =>
            Json(new ChangeResponse(Camel(result.Status), result.Version), Context.ChangeResponse),
        DataChangeStatus.Conflict => Error(
            StatusCodes.Status409Conflict,
            result.Conflict is { Version: DataOperation.Absent } absent
                ? $"'{absent.Key}' was removed since it was read."
                : $"'{result.Conflict?.Key}' changed since it was read (now version {result.Conflict?.Version}).",
            result.Conflict?.Key,
            result.Conflict?.Version),
        DataChangeStatus.Rejected or DataChangeStatus.InvalidItem => Error(StatusCodes.Status422UnprocessableEntity, result.Message ?? "Invalid value."),
        DataChangeStatus.UnknownCollection => Error(StatusCodes.Status404NotFound, "No such collection."),
        DataChangeStatus.TooLarge => Error(StatusCodes.Status413PayloadTooLarge, "The change is too large."),
        _ => Error(StatusCodes.Status503ServiceUnavailable, $"The change failed: {result.Status}."),
    };

    private static IResult FromCollectionChange(CollectionChangeResult result) => result.Status switch
    {
        CollectionChangeStatus.Done => Json(new ChangeResponse("done", result.MetadataVersion), Context.ChangeResponse),
        CollectionChangeStatus.AlreadyExists => Error(StatusCodes.Status409Conflict, "A collection with that name already exists."),
        CollectionChangeStatus.NotFound => Error(StatusCodes.Status404NotFound, "No such collection."),
        CollectionChangeStatus.InvalidName => Error(StatusCodes.Status422UnprocessableEntity, "Invalid name: empty, too long or with control characters."),
        CollectionChangeStatus.InvalidSettings => Error(StatusCodes.Status422UnprocessableEntity, result.Message ?? "Invalid settings."),
        _ => Error(StatusCodes.Status503ServiceUnavailable, $"The change failed: {result.Status}."),
    };

    private static string Camel(DataChangeStatus status) => JsonNamingPolicy.CamelCase.ConvertName(status.ToString());
}

public sealed record CollectionListResponse(string[] Collections, long MetadataVersion);

public sealed record CreateRequest(string Name, string? Document);

public sealed record RenameRequest(string Name, string NewName);

/// <param name="Version">The collection's version on its master when read.</param>
/// <param name="Document">The document, indented.</param>
/// <param name="Values">Its values in document order, each with the version that last changed it.</param>
public sealed record DocumentResponse(string Name, long Version, string? Master, string Document, ValueResponse[] Values);

public sealed record ValueResponse(string Key, long Version, string Json);

/// <param name="Versions">The version of each value the document was edited from (as read): see <see cref="ConfigClient.SaveAsync"/>.</param>
public sealed record SaveRequest(string Document, Dictionary<string, long>? Versions);

/// <param name="Value">JSON, or text stored as a JSON string (<see cref="ConfigDocument.ParseValue"/>).</param>
/// <param name="Version">The version the value must still have; 0: the key must not exist; null: no condition.</param>
public sealed record SetValueRequest(string Key, string Value, long? Version);

/// <param name="Status">done, unchanged or notReplicated (applied on the master, no replica confirmed it yet).</param>
public sealed record ChangeResponse(string Status, long Version);

public sealed record ResolveResponse(string Json, Dictionary<string, long> Versions);

/// <param name="Key">For a conflict: the value that changed, and its current version (0: removed).</param>
/// <param name="Environment">For a 401: the environment to sign in to.</param>
public sealed record ErrorResponse(string Error, string? Key = null, long? Version = null, string? Environment = null);

/// <param name="Version">The collection's version on its master, or null.</param>
public sealed record StatusResponse(long MetadataVersion, long? Version);

/// <param name="Document">The file's text (\n line endings), null if the collection could not be read (<paramref name="Error"/>).</param>
public sealed record ExportFile(string Collection, string File, long? Version, string? Document, string? Error);

public sealed record ExportResponse(ExportFile[] Files);

/// <param name="Name">The file's name, no folder: <c>&lt;collection&gt;.json</c> (ConfigFiles.FileName).</param>
public sealed record ImportFile(string Name, string Document);

/// <param name="Delete">Also remove the collections with no file.</param>
/// <param name="DryRun">Change nothing: answer what would be done.</param>
public sealed record ImportRequest(ImportFile[] Files, bool Delete, bool DryRun);

/// <param name="Action">written, unchanged, extra (kept), deleted, failed.</param>
public sealed record FileEntryResponse(string Collection, string File, string Action, long? Version, string? Error);

public sealed record ImportResponse(FileEntryResponse[] Entries);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CollectionListResponse))]
[JsonSerializable(typeof(StatusResponse))]
[JsonSerializable(typeof(CreateRequest))]
[JsonSerializable(typeof(RenameRequest))]
[JsonSerializable(typeof(DocumentResponse))]
[JsonSerializable(typeof(SaveRequest))]
[JsonSerializable(typeof(SetValueRequest))]
[JsonSerializable(typeof(ChangeResponse))]
[JsonSerializable(typeof(ResolveResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(ExportResponse))]
[JsonSerializable(typeof(ImportRequest))]
[JsonSerializable(typeof(ImportResponse))]
public sealed partial class ConfigApiJsonContext : JsonSerializerContext;
