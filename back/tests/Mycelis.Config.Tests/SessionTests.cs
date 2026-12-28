using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Mycelis.Config.App;
using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

/// <summary>
/// The configuration application's sign-ins (<see cref="SessionApi"/>): each browser signs in to an environment with
/// its own token, kept only in its encrypted cookie, and the mesh checks every request.
/// </summary>
[CancelAfter(30_000)]
public class SessionTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private ConfigTestMesh cluster = null!;
    private WebApplication app = null!;
    private HttpClient http = null!;
    private string adminToken = null!;
    private string readToken = null!;

    [SetUp]
    public async Task StartAsync()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        cluster = await ConfigTestMesh.StartAsync(cancellationToken);
        await using (var open = new MeshClient([cluster.Nodes[0].Self]))
        {
            await new ConfigClient(open).ImportAsync("app", """{ "port": 80 }""", cancellationToken: cancellationToken);
            adminToken = await MeshAccess.AddAsync(open, "admin", AccessRole.Admin, cancellationToken);
            await using var admin = new MeshClient([cluster.Nodes[0].Self], new MeshClientOptions { Token = adminToken });
            readToken = await MeshAccess.AddAsync(admin, "reader", AccessRole.Read, cancellationToken);
        }

        while (cluster.Nodes.Any(n => n.GetDataVersion(MeshAccess.Collection) != cluster.Nodes[0].GetDataVersion(MeshAccess.Collection)))
        {
            await Task.Delay(20, cancellationToken);
        }

        (app, http) = await AppHost.StartAsync(
        [
            new EnvironmentOptions { Name = "test", Endpoints = [.. cluster.Endpoints] },
            new EnvironmentOptions { Name = "other", Endpoints = [cluster.Nodes[1].Self.ToString()] },
        ]);
    }

    [TearDown]
    public async Task StopAsync()
    {
        http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        await cluster.DisposeAsync();
    }

    private static async Task<(HttpStatusCode Status, T? Body)> ReadAsync<T>(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body.Length == 0 ? default : JsonSerializer.Deserialize<T>(body, Web));
    }

    private Task<(HttpStatusCode, EnvironmentResponse?)> SignInAsync(string environment, string token) =>
        ReadAsync<EnvironmentResponse>(http.PostAsJsonAsync("/api/session", new SignInRequest(environment, token)));

    [Test]
    public async Task A_browser_signs_in_with_its_token_and_the_mesh_checks_its_role()
    {
        var before = await ReadAsync<ErrorResponse>(http.GetAsync("/api/config/collections"));
        var wrong = await SignInAsync("test", "myc_not-a-token");
        var none = await SignInAsync("test", "");
        var reader = await SignInAsync("test", readToken);
        var list = await ReadAsync<CollectionListResponse>(http.GetAsync("/api/config/collections"));
        var add = await ReadAsync<ErrorResponse>(http.PostAsJsonAsync("/api/config/collections", new CreateRequest("new", null)));
        var environments = await ReadAsync<EnvironmentsResponse>(http.GetAsync("/api/environments"));

        var admin = await SignInAsync("test", adminToken);
        var added = await ReadAsync<ChangeResponse>(http.PostAsJsonAsync("/api/config/collections", new CreateRequest("new", null)));
        var status = await ReadAsync<StatusResponse>(http.GetAsync("/api/config/status?name=app"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Status, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(before.Body?.Environment, Is.EqualTo("test"));
            Assert.That(wrong.Item1, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(none.Item1, Is.EqualTo(HttpStatusCode.Unauthorized), "the mesh has an access list");
            Assert.That(reader.Item1, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(list.Body?.Collections, Is.EqualTo(new[] { "app" }), "the access list is not shown");
            Assert.That(add.Status, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(add.Body?.Error, Does.Contain("needs admin"));
            Assert.That(environments.Body?.Environments.Select(e => (e.Name, e.SignedIn)), Is.EqualTo(new[] { ("test", true), ("other", false) }));
            Assert.That(admin.Item1, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(added.Status, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(status.Body, Is.EqualTo(new StatusResponse(status.Body!.MetadataVersion, 1)));
        }
    }

    [Test]
    public async Task Sign_ins_are_per_environment_and_end_with_sign_out_or_a_removed_token()
    {
        await SignInAsync("test", readToken);
        var other = await ReadAsync<ErrorResponse>(AppHost.Client(http.BaseAddress!, "other", Cookies(), requestHeader: true).GetAsync("/api/config/collections"));
        var unknown = await ReadAsync<ErrorResponse>(AppHost.Client(http.BaseAddress!, "nowhere", Cookies()).GetAsync("/api/config/collections"));

        await using (var admin = new MeshClient([cluster.Nodes[0].Self], new MeshClientOptions { Token = adminToken }))
        {
            await MeshAccess.RemoveAsync(admin, "reader");
        }

        var removed = await ReadAsync<ErrorResponse>(http.GetAsync("/api/config/collections"));
        await SignInAsync("test", adminToken);
        var signedOut = await ReadAsync<object>(http.DeleteAsync("/api/session?env=test"));
        var after = await ReadAsync<ErrorResponse>(http.GetAsync("/api/config/collections"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(other.Status, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(unknown.Status, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(removed.Status, Is.EqualTo(HttpStatusCode.Forbidden), "the mesh refuses a removed token at once");
            Assert.That(signedOut.Status, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(after.Status, Is.EqualTo(HttpStatusCode.Unauthorized));
        }

        // the same browser: its cookies
        CookieContainer Cookies()
        {
            var container = new CookieContainer();
            container.Add(http.BaseAddress!, new Cookie(SessionCookie.Name, CookieOf(http)));
            return container;
        }
    }

    [Test]
    public async Task Changes_need_the_request_header_and_an_altered_cookie_is_no_sign_in()
    {
        await SignInAsync("test", adminToken);
        var cookie = CookieOf(http);
        var noHeader = AppHost.Client(http.BaseAddress!, "test", WithCookie(cookie), requestHeader: false);
        var refused = await ReadAsync<ErrorResponse>(noHeader.PostAsJsonAsync("/api/config/collections", new CreateRequest("csrf", null)));
        var reads = await ReadAsync<CollectionListResponse>(noHeader.GetAsync("/api/config/collections"));
        var altered = cookie[..^2] + (cookie[^2] == 'A' ? "B" : "A") + cookie[^1];
        var tampered = await ReadAsync<ErrorResponse>(AppHost.Client(http.BaseAddress!, "test", WithCookie(altered)).GetAsync("/api/config/collections"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.Status, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(refused.Body?.Error, Does.Contain(SessionApi.RequestHeader));
            Assert.That(reads.Status, Is.EqualTo(HttpStatusCode.OK), "reads need no header");
            Assert.That(tampered.Status, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(cookie, Does.Not.Contain(adminToken), "the token is not readable in the cookie");
        }

        CookieContainer WithCookie(string value)
        {
            var container = new CookieContainer();
            container.Add(http.BaseAddress!, new Cookie(SessionCookie.Name, value));
            return container;
        }
    }

    /// <summary>The session cookie the client holds.</summary>
    private static string CookieOf(HttpClient client) => AppHost.CookiesOf(client).GetCookies(client.BaseAddress!)[SessionCookie.Name]!.Value;
}
