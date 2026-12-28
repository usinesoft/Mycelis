namespace Mycelis.Config.App;

/// <summary>The application's settings (section <c>ConfigApp</c>).</summary>
public sealed class ConfigAppOptions
{
    public const string SectionName = "ConfigApp";

    /// <summary>The configuration stores it edits, one mesh per environment, in the order shown.</summary>
    public List<EnvironmentOptions> Environments { get; set; } = [];

    /// <summary>
    /// The key that encrypts the session cookies (32 bytes in base64), best from the environment
    /// (<c>ConfigApp__SessionKey</c>). Needed by several instances behind one address; without it each start makes a
    /// new one, which signs everybody out.
    /// </summary>
    public string? SessionKey { get; set; }

    /// <summary>How long a sign-in lasts, whatever the activity. Default 12 hours.</summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(12);
}

/// <summary>One environment: a configuration store's mesh.</summary>
public sealed class EnvironmentOptions
{
    /// <summary>Its name, shown and used in requests (<c>env=</c>): unique, ignoring case.</summary>
    public string Name { get; set; } = "";

    /// <summary>Its nodes' mesh endpoints (<c>host:port</c>); host names are resolved once, at start.</summary>
    public List<string> Endpoints { get; set; } = [];

    /// <summary>Whether the mesh uses TLS (<c>Mesh:Tls</c> on its nodes).</summary>
    public bool UseTls { get; set; }

    /// <summary>The application's datacenter and rack, to prefer the closest nodes (optional).</summary>
    public string? Datacenter { get; set; }

    public string? Rack { get; set; }
}
