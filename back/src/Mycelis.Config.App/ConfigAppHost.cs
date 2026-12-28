namespace Mycelis.Config.App;

/// <summary>The application's wiring, shared by <c>Program</c> and the tests.</summary>
public static class ConfigAppHost
{
    /// <summary>Resolves the environments' nodes (a bad configuration stops the start) and registers the services.</summary>
    public static async Task AddConfigAppAsync(this WebApplicationBuilder builder, ConfigAppOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        var environments = await EnvironmentClients.CreateAsync(options).ConfigureAwait(false);
        builder.Services.AddSingleton(sp =>
        {
            environments.Loggers = sp.GetRequiredService<ILoggerFactory>();
            return environments;
        });

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<SessionCookie>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ConfigSession>();
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, ConfigApiJsonContext.Default);
            o.SerializerOptions.TypeInfoResolverChain.Insert(1, SessionApiJsonContext.Default);
        });
    }

    /// <summary>The request checks, the UI's files, and the APIs.</summary>
    public static WebApplication UseConfigApp(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // index.html names the current hashed bundles: browsers must check it on every load. The bundles can be cached.
        var staticFiles = new StaticFileOptions
        {
            OnPrepareResponse = context =>
            {
                if (context.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    context.Context.Response.Headers.CacheControl = "no-cache";
                }
            },
        };

        app.UseRequestChecks();
        app.UseDefaultFiles();
        app.UseStaticFiles(staticFiles);
        app.MapSessionApi();
        app.MapConfigApi();
        app.MapFallbackToFile("index.html", staticFiles);
        return app;
    }
}
