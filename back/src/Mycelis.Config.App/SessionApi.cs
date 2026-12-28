using System.Text.Json;
using System.Text.Json.Serialization;
using Mycelis.Mesh;

namespace Mycelis.Config.App;

/// <summary>
/// The environments and the browser's sign-ins: <c>GET /api/environments</c>, <c>POST /api/session</c> (sign in to one
/// with a token, checked against its mesh) and <c>DELETE /api/session?env=</c> (sign out of one; without env, of all).
/// </summary>
public static class SessionApi
{
    /// <summary>The header every change must carry: a page of another site can not send it (CSRF), with the SameSite cookie.</summary>
    public const string RequestHeader = "X-Mycelis-Request";

    public static IEndpointRouteBuilder MapSessionApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/api/environments", (HttpContext context, EnvironmentClients environments, SessionCookie cookie) =>
        {
            var signedIn = cookie.Read(context);
            EnvironmentResponse[] list = [.. environments.Environments.Select(e => new EnvironmentResponse(e.Name, e.UseTls, signedIn.ContainsKey(e.Name)))];
            return TypedResults.Json(new EnvironmentsResponse(list), SessionApiJsonContext.Default.EnvironmentsResponse);
        });

        app.MapPost("/api/session", async (SignInRequest request, HttpContext context, EnvironmentClients environments, SessionCookie cookie, CancellationToken cancellationToken) =>
        {
            if (environments.Find(request.Environment) is not { } environment)
            {
                return Error(StatusCodes.Status422UnprocessableEntity, $"No environment '{request.Environment}'.");
            }

            var token = request.Token?.Trim() ?? "";
            if (!Tokens.IsPlausible(token))
            {
                return Error(StatusCodes.Status422UnprocessableEntity, "That is not a token.");
            }

            // Checked with a client of its own: a refused token never enters the pool.
            await using (var probe = environments.Probe(environment, token))
            {
                try
                {
                    await probe.GetMetadataAsync(cancellationToken);
                }
                catch (MeshAccessDeniedException e)
                {
                    return Error(StatusCodes.Status401Unauthorized, e.Message);
                }
                catch (MeshClientException e)
                {
                    return Error(StatusCodes.Status503ServiceUnavailable, $"'{environment.Name}' does not answer: {e.Message}");
                }
            }

            var tokens = cookie.Read(context);
            tokens[environment.Name] = token;
            cookie.Write(context, tokens);
            return TypedResults.Json(new EnvironmentResponse(environment.Name, environment.UseTls, true), SessionApiJsonContext.Default.EnvironmentResponse);
        });

        app.MapDelete("/api/session", (string? env, HttpContext context, EnvironmentClients environments, SessionCookie cookie) =>
        {
            var tokens = cookie.Read(context);
            if (string.IsNullOrEmpty(env))
            {
                tokens.Clear();
            }
            else if (environments.Find(env) is { } environment)
            {
                tokens.Remove(environment.Name);
            }

            cookie.Write(context, tokens);
            return TypedResults.NoContent();
        });

        return app;
    }

    /// <summary>
    /// Refuses (403) an API change without <see cref="RequestHeader"/>, and adds headers that keep the pages out of
    /// frames and the address out of referrers.
    /// </summary>
    public static IApplicationBuilder UseRequestChecks(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        headers["Referrer-Policy"] = "no-referrer";
        if (context.Request.Path.StartsWithSegments("/api")
            && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
            && !context.Request.Headers.ContainsKey(RequestHeader))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(
                new ErrorResponse($"Changes need the {RequestHeader} header."), ConfigApiJsonContext.Default.ErrorResponse);
            return;
        }

        await next(context);
    });

    private static IResult Error(int status, string message) =>
        TypedResults.Json(new ErrorResponse(message), ConfigApiJsonContext.Default.ErrorResponse, statusCode: status);
}

/// <param name="Token">The person's token in that environment's access list; empty for a mesh without one.</param>
public sealed record SignInRequest(string Environment, string? Token);

/// <param name="SignedIn">Whether this browser is signed in to it.</param>
public sealed record EnvironmentResponse(string Name, bool UseTls, bool SignedIn);

public sealed record EnvironmentsResponse(EnvironmentResponse[] Environments);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SignInRequest))]
[JsonSerializable(typeof(EnvironmentResponse))]
[JsonSerializable(typeof(EnvironmentsResponse))]
public sealed partial class SessionApiJsonContext : JsonSerializerContext;
