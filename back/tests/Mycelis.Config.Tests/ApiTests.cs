using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Mycelis.Config.Server;
using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

/// <summary>The configuration server's HTTP API (<see cref="ConfigApi"/>) on a real web host, over a three-node mesh.</summary>
[CancelAfter(30_000)]
public class ApiTests
{
    private ConfigTestMesh cluster = null!;
    private WebApplication app = null!;
    private HttpClient http = null!;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [SetUp]
    public async Task StartAsync()
    {
        cluster = await ConfigTestMesh.StartAsync(TestContext.CurrentContext.CancellationToken);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IMeshClient>(new MeshClient([cluster.Nodes[2].Self]));
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, ConfigApiJsonContext.Default));
        app = builder.Build();
        app.MapConfigApi();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        http = new HttpClient { BaseAddress = new Uri(address) };
    }

    [TearDown]
    public async Task StopAsync()
    {
        http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync(); // disposes the client
        await cluster.DisposeAsync();
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(expected), body);
        return JsonSerializer.Deserialize<T>(body, Web)!;
    }

    private static string Name(string name) => Uri.EscapeDataString(name);

    [Test]
    public async Task A_collection_is_created_read_saved_and_resolved(CancellationToken cancellationToken)
    {
        // a name with characters a path would not take
        const string name = "shop/app 1";
        await ReadAsync<ChangeResponse>(await http.PostAsJsonAsync("/api/config/collections", new CreateRequest("infra", """{ "host": "db1" }"""), cancellationToken), HttpStatusCode.OK);
        var created = await http.PostAsJsonAsync("/api/config/collections", new CreateRequest(name, """{ "db": "{{ infra.host }}", "port": 80 }"""), cancellationToken);
        await ReadAsync<ChangeResponse>(created, HttpStatusCode.OK);

        var list = await ReadAsync<CollectionListResponse>(await http.GetAsync("/api/config/collections", cancellationToken), HttpStatusCode.OK);
        var read = await ReadAsync<DocumentResponse>(await http.GetAsync($"/api/config/collection?name={Name(name)}", cancellationToken), HttpStatusCode.OK);

        var versions = read.Values.ToDictionary(v => v.Key, v => v.Version);
        var saved = await ReadAsync<ChangeResponse>(
            await http.PutAsJsonAsync($"/api/config/collection?name={Name(name)}", new SaveRequest("""{ "db": "{{ infra.host }}", "port": 81 }""", versions), cancellationToken),
            HttpStatusCode.OK);
        var stale = await ReadAsync<ErrorResponse>(
            await http.PutAsJsonAsync($"/api/config/collection?name={Name(name)}", new SaveRequest("""{ "port": 82 }""", versions), cancellationToken),
            HttpStatusCode.Conflict);

        var resolved = await ReadAsync<ResolveResponse>(await http.GetAsync($"/api/config/resolve?name={Name(name)}", cancellationToken), HttpStatusCode.OK);
        var one = await ReadAsync<ResolveResponse>(await http.GetAsync($"/api/config/resolve?name={Name(name)}&key=db", cancellationToken), HttpStatusCode.OK);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(list.Collections, Is.EqualTo(new[] { "infra", name }));
            Assert.That(read.Values.Select(v => (v.Key, v.Json)), Is.EqualTo(new[] { ("db", "\"{{ infra.host }}\""), ("port", "80") }));
            Assert.That((saved.Status, saved.Version), Is.EqualTo(("done", read.Version + 1)));
            Assert.That((stale.Key, stale.Version), Is.EqualTo(("port", (long?)saved.Version)));
            Assert.That(resolved.Json, Does.Contain("\"db\": \"db1\"").And.Contain("\"port\": 81"));
            Assert.That(resolved.Versions.Keys, Is.EquivalentTo(new[] { "infra", name }));
            Assert.That(one.Json.Trim(), Is.EqualTo("\"db1\""));
        }
    }

    [Test]
    public async Task Values_are_set_and_deleted_on_condition(CancellationToken cancellationToken)
    {
        await ReadAsync<ChangeResponse>(await http.PostAsJsonAsync("/api/config/collections", new CreateRequest("app", """{ "a": 1 }"""), cancellationToken), HttpStatusCode.OK);
        var read = await ReadAsync<DocumentResponse>(await http.GetAsync("/api/config/collection?name=app", cancellationToken), HttpStatusCode.OK);
        var a = read.Values.Single().Version;

        var set = await ReadAsync<ChangeResponse>(await http.PutAsJsonAsync("/api/config/value?name=app", new SetValueRequest("a", "plain text", a), cancellationToken), HttpStatusCode.OK);
        await ReadAsync<ErrorResponse>(await http.PutAsJsonAsync("/api/config/value?name=app", new SetValueRequest("a", "2", a), cancellationToken), HttpStatusCode.Conflict);
        await ReadAsync<ChangeResponse>(await http.PutAsJsonAsync("/api/config/value?name=app", new SetValueRequest("b", "[1, 2]", 0), cancellationToken), HttpStatusCode.OK);
        var invalid = await ReadAsync<ErrorResponse>(await http.PutAsJsonAsync("/api/config/value?name=app", new SetValueRequest("c", "{ \"x\": ", null), cancellationToken), HttpStatusCode.UnprocessableEntity);
        await ReadAsync<ErrorResponse>(await http.DeleteAsync($"/api/config/value?name=app&key=a&version={a}", cancellationToken), HttpStatusCode.Conflict);
        await ReadAsync<ChangeResponse>(await http.DeleteAsync($"/api/config/value?name=app&key=a&version={set.Version}", cancellationToken), HttpStatusCode.OK);
        var after = await ReadAsync<DocumentResponse>(await http.GetAsync("/api/config/collection?name=app", cancellationToken), HttpStatusCode.OK);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalid.Error, Does.Contain("JSON"));
            Assert.That(after.Values.Select(v => (v.Key, v.Json)), Is.EqualTo(new[] { ("b", "[\n  1,\n  2\n]".ReplaceLineEndings()) }));
        }
    }

    [Test]
    public async Task Collections_are_renamed_and_removed_and_errors_have_their_status(CancellationToken cancellationToken)
    {
        await ReadAsync<ChangeResponse>(await http.PostAsJsonAsync("/api/config/collections", new CreateRequest("old", null), cancellationToken), HttpStatusCode.OK);
        await ReadAsync<ErrorResponse>(await http.PostAsJsonAsync("/api/config/collections", new CreateRequest("old", null), cancellationToken), HttpStatusCode.Conflict);
        await ReadAsync<ErrorResponse>(await http.PostAsJsonAsync("/api/config/collections", new CreateRequest(" ", null), cancellationToken), HttpStatusCode.UnprocessableEntity);
        await ReadAsync<ChangeResponse>(await http.PostAsJsonAsync("/api/config/rename", new RenameRequest("old", "new"), cancellationToken), HttpStatusCode.OK);
        await ReadAsync<ErrorResponse>(await http.GetAsync("/api/config/collection?name=old", cancellationToken), HttpStatusCode.NotFound);

        var empty = await ReadAsync<DocumentResponse>(await http.GetAsync("/api/config/collection?name=new", cancellationToken), HttpStatusCode.OK);
        var notAnObject = await ReadAsync<ErrorResponse>(
            await http.PutAsJsonAsync("/api/config/collection?name=new", new SaveRequest("[1]", null), cancellationToken), HttpStatusCode.UnprocessableEntity);
        await ReadAsync<ChangeResponse>(
            await http.PutAsJsonAsync("/api/config/collection?name=new", new SaveRequest("""{ "x": "{{ nowhere.key }}" }""", null), cancellationToken), HttpStatusCode.OK);
        var unresolved = await ReadAsync<ErrorResponse>(await http.GetAsync("/api/config/resolve?name=new", cancellationToken), HttpStatusCode.UnprocessableEntity);

        await ReadAsync<ChangeResponse>(await http.DeleteAsync("/api/config/collection?name=new", cancellationToken), HttpStatusCode.OK);
        var list = await ReadAsync<CollectionListResponse>(await http.GetAsync("/api/config/collections", cancellationToken), HttpStatusCode.OK);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(empty.Document.Trim(), Is.EqualTo("{}"));
            Assert.That(notAnObject.Error, Does.Contain("JSON object"));
            Assert.That(unresolved.Error, Does.Contain("nowhere"));
            Assert.That(list.Collections, Is.Empty);
        }
    }

    [Test]
    public async Task Collections_are_exported_as_files_and_imported_back(CancellationToken cancellationToken)
    {
        await ReadAsync<ChangeResponse>(await http.PostAsJsonAsync("/api/config/collections", new CreateRequest("shop/app", """{ "a": 1 }"""), cancellationToken), HttpStatusCode.OK);
        await ReadAsync<ChangeResponse>(await http.PostAsJsonAsync("/api/config/collections", new CreateRequest("old", """{ "b": 2 }"""), cancellationToken), HttpStatusCode.OK);

        var export = await ReadAsync<ExportResponse>(await http.GetAsync("/api/config/export", cancellationToken), HttpStatusCode.OK);
        using var zipResponse = await http.GetAsync("/api/config/export.zip", cancellationToken);
        using var zip = new ZipArchive(await zipResponse.Content.ReadAsStreamAsync(cancellationToken));
        var zipped = zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToList();

        ImportFile[] files = [new("shop%2Fapp.json", """{ "a": 1 }"""), new("new.json", """{ "c": "{{ shop/app.a }}" }""")];
        ImportFile[] broken = [new("good.json", """{ "x": 1 }"""), new("bad.json", "[1]"), new("../up.json", "{}")];
        var invalid = await ReadAsync<ErrorResponse>(
            await http.PostAsJsonAsync("/api/config/import", new ImportRequest(broken, false, false), cancellationToken), HttpStatusCode.UnprocessableEntity);
        var preview = await ReadAsync<ImportResponse>(
            await http.PostAsJsonAsync("/api/config/import", new ImportRequest(files, true, true), cancellationToken), HttpStatusCode.OK);
        var listAfterPreview = await ReadAsync<CollectionListResponse>(await http.GetAsync("/api/config/collections", cancellationToken), HttpStatusCode.OK);
        var imported = await ReadAsync<ImportResponse>(
            await http.PostAsJsonAsync("/api/config/import", new ImportRequest(files, true, false), cancellationToken), HttpStatusCode.OK);
        var list = await ReadAsync<CollectionListResponse>(await http.GetAsync("/api/config/collections", cancellationToken), HttpStatusCode.OK);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(export.Files.Select(f => (f.Collection, f.File)), Is.EqualTo(new[] { ("shop/app", "shop%2Fapp.json"), ("old", "old.json") }));
            Assert.That(export.Files[0].Document, Is.EqualTo("{\n  \"a\": 1\n}\n"), "\\n line endings whatever the system");
            Assert.That(zipResponse.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/zip"));
            Assert.That(zipped, Is.EqualTo(new[] { "old.json", "shop%2Fapp.json" }));
            Assert.That(invalid.Error, Does.Contain("bad.json").And.Contain("../up.json").And.Not.Contain("good.json"));
            Assert.That(preview.Entries.Select(e => (e.Collection, e.Action)),
                Is.EqualTo(new[] { ("new", "written"), ("shop/app", "unchanged"), ("old", "deleted") }));
            Assert.That(listAfterPreview.Collections, Is.EqualTo(new[] { "shop/app", "old" }), "a dry run changes nothing");
            Assert.That(imported.Entries.Select(e => (e.Collection, e.Action)),
                Is.EqualTo(new[] { ("new", "written"), ("shop/app", "unchanged"), ("old", "deleted") }));
            Assert.That(list.Collections, Is.EquivalentTo(new[] { "shop/app", "new" }));
        }
    }
}
