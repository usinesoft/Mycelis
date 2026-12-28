using System.Globalization;
using Microsoft.Extensions.Configuration;
using Mycelis.Mesh;

namespace Mycelis.Extensions.Configuration;

/// <summary>Where and how <see cref="MycelisConfigurationProvider"/> reads its configuration.</summary>
public sealed class MycelisConfigurationOptions
{
    /// <summary>Mesh TCP endpoints of nodes of the configuration store (<c>host:port</c>); the first one available is used.</summary>
    public IList<string> Endpoints { get; } = [];

    /// <summary>
    /// The collections to read, each resolved on its master; a later collection overrides the keys of earlier ones
    /// (e.g. <c>common</c>, then <c>myapp</c>, then <c>myapp-production</c>).
    /// </summary>
    public IList<string> Collections { get; } = [];

    /// <summary>
    /// When the store can not be read at startup and there is no cache: start with no keys from this source (and
    /// load them once the store answers, if <see cref="ReloadInterval"/> is set) instead of throwing.
    /// </summary>
    public bool Optional { get; set; }

    /// <summary>Time allowed for the whole load at startup.</summary>
    public TimeSpan LoadTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often to check whether the collections, or the collections they reference, changed; on a change the
    /// configuration is reloaded and its reload token fires. <see cref="TimeSpan.Zero"/> (the default): never.
    /// </summary>
    public TimeSpan ReloadInterval { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// A file holding the last configuration read from the store, used when the store can not be read. Written after
    /// every successful load. Null (the default): no cache. Resolved values are stored in clear text, so the file is not
    /// written (and an older one is deleted) when the configuration reads a secret collection (name starting with
    /// <c>#</c>), unless <see cref="CacheSecrets"/>.
    /// </summary>
    public string? CacheFile { get; set; }

    /// <summary>Whether <see cref="CacheFile"/> may hold values read from secret collections, in clear. Default false.</summary>
    public bool CacheSecrets { get; set; }

    /// <summary>Called with the reason every time a load or reload fails (also when the cache is used instead). Runs on the loading thread.</summary>
    public Action<Exception>? OnLoadError { get; set; }

    /// <summary>
    /// Where the application runs (optional): the provider's client moves to an active node of the same datacenter,
    /// then rack (<see cref="MeshClientOptions.Datacenter"/>). Ignored when <see cref="Client"/> or <see cref="ClientOptions"/> is given.
    /// </summary>
    public string? Datacenter { get; set; }

    /// <summary>The application's rack (optional); see <see cref="Datacenter"/>.</summary>
    public string? Rack { get; set; }

    /// <summary>
    /// Connect with TLS (<see cref="MeshClientOptions.UseTls"/>): required when the store's mesh uses it. Ignored when
    /// <see cref="Client"/> or <see cref="ClientOptions"/> is given.
    /// </summary>
    public bool UseTls { get; set; }

    /// <summary>
    /// The application's token in a store with an access list (<see cref="MeshClientOptions.Token"/>, role read at
    /// least). Best from the environment (<c>Mycelis__Token</c>), not from a file in the repository. Ignored when
    /// <see cref="Client"/> or <see cref="ClientOptions"/> is given.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>A client to use instead of one created from <see cref="Endpoints"/>; not disposed by the provider.</summary>
    public IMeshClient? Client { get; set; }

    /// <summary>
    /// Options of the client created from <see cref="Endpoints"/>. Default: one connection per node, no watchdog, or
    /// with a <see cref="Datacenter"/> or <see cref="Rack"/> a check every 10 s, so the client comes back to a closer
    /// node that returns.
    /// </summary>
    public MeshClientOptions? ClientOptions { get; set; }

    /// <summary>Clock of the reload timer.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Reads the options from a configuration section (e.g. <c>Mycelis</c> in appsettings.json): <c>Endpoints</c> and
    /// <c>Collections</c> as arrays or comma-separated strings, <c>Optional</c>, <c>LoadTimeout</c>,
    /// <c>ReloadInterval</c> (TimeSpan text such as <c>00:00:30</c>), <c>CacheFile</c>, <c>Datacenter</c>, <c>Rack</c>
    /// <c>UseTls</c>, <c>Token</c> and <c>CacheSecrets</c>.
    /// Missing values keep their defaults.
    /// </summary>
    /// <exception cref="FormatException">A value can not be parsed.</exception>
    public MycelisConfigurationOptions Bind(IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        AddList(section, "Endpoints", Endpoints);
        AddList(section, "Collections", Collections);
        if (section["Optional"] is { } optional)
        {
            Optional = bool.Parse(optional);
        }

        LoadTimeout = ReadTimeSpan(section, "LoadTimeout") ?? LoadTimeout;
        ReloadInterval = ReadTimeSpan(section, "ReloadInterval") ?? ReloadInterval;
        CacheFile = section["CacheFile"] ?? CacheFile;
        Datacenter = section["Datacenter"] ?? Datacenter;
        Rack = section["Rack"] ?? Rack;
        Token = section["Token"] ?? Token;
        if (section["UseTls"] is { } useTls)
        {
            UseTls = bool.Parse(useTls);
        }

        if (section["CacheSecrets"] is { } cacheSecrets)
        {
            CacheSecrets = bool.Parse(cacheSecrets);
        }

        return this;
    }

    private static void AddList(IConfiguration section, string name, IList<string> list)
    {
        var values = section[name] is { } text
            ? text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : section.GetSection(name).GetChildren().Select(c => c.Value).OfType<string>();
        foreach (var value in values)
        {
            list.Add(value);
        }
    }

    private static TimeSpan? ReadTimeSpan(IConfiguration section, string name) =>
        section[name] is { } text ? TimeSpan.Parse(text, CultureInfo.InvariantCulture) : null;
}
