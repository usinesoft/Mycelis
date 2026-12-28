using Mycelis.Config.App;

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});

await builder.AddConfigAppAsync(builder.Configuration.GetSection(ConfigAppOptions.SectionName).Get<ConfigAppOptions>() ?? new ConfigAppOptions());
var app = builder.Build();
app.UseConfigApp();
await app.RunAsync();
