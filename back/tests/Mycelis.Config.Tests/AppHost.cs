using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Mycelis.Config.App;

namespace Mycelis.Config.Tests;

/// <summary>The configuration application on a free port, and a browser-like client: cookies, the request header, <c>env=</c>.</summary>
internal static class AppHost
{
    public static async Task<(WebApplication App, HttpClient Http)> StartAsync(List<EnvironmentOptions> environments, string environment = "test")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await builder.AddConfigAppAsync(new ConfigAppOptions { Environments = environments });
        var app = builder.Build();
        app.UseConfigApp();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var http = Client(new Uri(address), environment, new CookieContainer());
        return (app, http);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpClient, CookieContainer> Containers = [];

    /// <summary>The cookies of a client made by <see cref="Client"/>.</summary>
    public static CookieContainer CookiesOf(HttpClient client) => Containers.TryGetValue(client, out var cookies) ? cookies : throw new ArgumentException("Not made here.");

    /// <summary>A client that sends the request header, keeps cookies, and names <paramref name="environment"/> in every /api/config request.</summary>
    public static HttpClient Client(Uri address, string? environment, CookieContainer cookies, bool requestHeader = true)
    {
        var http = new HttpClient(new EnvironmentHandler(environment) { InnerHandler = new HttpClientHandler { CookieContainer = cookies } })
        {
            BaseAddress = address,
        };
        Containers.Add(http, cookies);
        if (requestHeader)
        {
            http.DefaultRequestHeaders.Add(SessionApi.RequestHeader, "1");
        }

        return http;
    }

    private sealed class EnvironmentHandler(string? environment) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (environment is not null && request.RequestUri is { } uri && uri.AbsolutePath.StartsWith("/api/config/", StringComparison.Ordinal))
            {
                var separator = string.IsNullOrEmpty(uri.Query) ? "?" : "&";
                request.RequestUri = new Uri(uri + separator + "env=" + Uri.EscapeDataString(environment));
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
