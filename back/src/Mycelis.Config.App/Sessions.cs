using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mycelis.Mesh;

namespace Mycelis.Config.App;

/// <summary>
/// The sign-ins of one browser: per environment, the token it signed in with (empty for a mesh without an access
/// list). Kept only in the browser, in one cookie encrypted and authenticated with the application's key (AES-256-GCM),
/// HttpOnly, SameSite=Strict, Secure over HTTPS, ending with the browser session or after
/// <see cref="ConfigAppOptions.SessionLifetime"/>. The application stores no token.
/// </summary>
public sealed class SessionCookie
{
    public const string Name = "mycelis-config-session";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Purpose = "mycelis-config-session"u8.ToArray();

    private readonly byte[] key;
    private readonly TimeSpan lifetime;
    private readonly TimeProvider time;

    public SessionCookie(ConfigAppOptions options, ILogger<SessionCookie> logger, TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        lifetime = options.SessionLifetime;
        if (string.IsNullOrWhiteSpace(options.SessionKey))
        {
            key = RandomNumberGenerator.GetBytes(32);
            logger.LogWarning("No ConfigApp:SessionKey: sessions end when the application stops, and do not work across instances");
            return;
        }

        try
        {
            key = Convert.FromBase64String(options.SessionKey.Trim());
        }
        catch (FormatException)
        {
            key = [];
        }

        if (key.Length != 32)
        {
            throw new InvalidOperationException("ConfigApp:SessionKey must be 32 bytes in base64 (e.g. openssl rand -base64 32).");
        }
    }

    /// <summary>The browser's sign-ins: environment (as configured) → token. Empty if none, altered or expired.</summary>
    public Dictionary<string, string> Read(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(Name, out var value) || string.IsNullOrEmpty(value))
        {
            return new(StringComparer.Ordinal);
        }

        try
        {
            var sealedBytes = Base64Url.DecodeFromChars(value);
            if (sealedBytes.Length < NonceSize + TagSize)
            {
                return new(StringComparer.Ordinal);
            }

            var plain = new byte[sealedBytes.Length - NonceSize - TagSize];
            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Decrypt(sealedBytes.AsSpan(0, NonceSize), sealedBytes.AsSpan(NonceSize + TagSize), sealedBytes.AsSpan(NonceSize, TagSize), plain, Purpose);
            }

            var session = JsonSerializer.Deserialize(plain, SessionJsonContext.Default.SessionPayload);
            return session is not null && session.Expires > time.GetUtcNow().ToUnixTimeSeconds() && session.Tokens is not null
                ? new(session.Tokens, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    /// <summary>Replaces the browser's sign-ins (none: the cookie is removed). The lifetime runs from the first sign-in.</summary>
    public void Write(HttpContext context, Dictionary<string, string> tokens)
    {
        var options = new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            Path = "/",
            IsEssential = true,
        };
        if (tokens.Count == 0)
        {
            context.Response.Cookies.Delete(Name, options);
            return;
        }

        var expires = ExpiresOf(context) ?? time.GetUtcNow().Add(lifetime).ToUnixTimeSeconds();
        var plain = JsonSerializer.SerializeToUtf8Bytes(new SessionPayload(expires, tokens), SessionJsonContext.Default.SessionPayload);
        var sealedBytes = new byte[NonceSize + TagSize + plain.Length];
        RandomNumberGenerator.Fill(sealedBytes.AsSpan(0, NonceSize));
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(sealedBytes.AsSpan(0, NonceSize), plain, sealedBytes.AsSpan(NonceSize + TagSize), sealedBytes.AsSpan(NonceSize, TagSize), Purpose);
        }

        context.Response.Cookies.Append(Name, Base64Url.EncodeToString(sealedBytes), options);
    }

    /// <summary>The current cookie's end, so adding an environment does not extend the session.</summary>
    private long? ExpiresOf(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(Name, out var value) || string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            var sealedBytes = Base64Url.DecodeFromChars(value);
            var plain = new byte[sealedBytes.Length - NonceSize - TagSize];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(sealedBytes.AsSpan(0, NonceSize), sealedBytes.AsSpan(NonceSize + TagSize), sealedBytes.AsSpan(NonceSize, TagSize), plain, Purpose);
            var expires = JsonSerializer.Deserialize(plain, SessionJsonContext.Default.SessionPayload)?.Expires;
            return expires > time.GetUtcNow().ToUnixTimeSeconds() ? expires : null;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException or ArgumentException)
        {
            return null;
        }
    }
}

internal sealed record SessionPayload(long Expires, Dictionary<string, string>? Tokens);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SessionPayload))]
internal sealed partial class SessionJsonContext : JsonSerializerContext;

/// <summary>
/// The environments, their nodes resolved at start, and a mesh client per environment and token, shared by the
/// requests of everyone signed in with that token and closed after <see cref="IdleTime"/> without use.
/// </summary>
public sealed class EnvironmentClients : IAsyncDisposable
{
    public static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, (EnvironmentOptions Options, NodeAddress[] Nodes)> environments;
    private readonly ConcurrentDictionary<(string Environment, string Token), Entry> clients = new();
    private readonly Timer sweeper;

    private EnvironmentClients(Dictionary<string, (EnvironmentOptions, NodeAddress[])> environments)
    {
        this.environments = environments;
        sweeper = new Timer(_ => Sweep(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>The environments as configured: names unique ignoring case, at least one endpoint each.</summary>
    /// <exception cref="InvalidOperationException">The configuration is not valid.</exception>
    public static async Task<EnvironmentClients> CreateAsync(ConfigAppOptions options)
    {
        if (options.Environments.Count == 0)
        {
            throw new InvalidOperationException("No environment: list them in ConfigApp:Environments (Name, Endpoints, UseTls).");
        }

        var environments = new Dictionary<string, (EnvironmentOptions, NodeAddress[])>(StringComparer.OrdinalIgnoreCase);
        foreach (var environment in options.Environments)
        {
            environment.Name = environment.Name.Trim();
            if (environment.Name.Length == 0 || environment.Endpoints.Count == 0)
            {
                throw new InvalidOperationException("Each environment needs a Name and at least one of its nodes in Endpoints.");
            }

            List<NodeAddress> nodes = [];
            foreach (var endpoint in environment.Endpoints)
            {
                nodes.Add(await NodeAddressResolver.ResolveAsync(endpoint).ConfigureAwait(false));
            }

            if (!environments.TryAdd(environment.Name, (environment, [.. nodes])))
            {
                throw new InvalidOperationException($"Two environments named '{environment.Name}'.");
            }
        }

        return new EnvironmentClients(environments);
    }

    /// <summary>The application's loggers, for the clients (set when the services are built).</summary>
    public ILoggerFactory? Loggers { get; set; }

    /// <summary>The environments, in the configured order.</summary>
    public IEnumerable<EnvironmentOptions> Environments => environments.Values.Select(e => e.Options);

    /// <summary>The environment named <paramref name="name"/> (ignoring case), or null.</summary>
    public EnvironmentOptions? Find(string? name) => name is not null && environments.TryGetValue(name, out var found) ? found.Options : null;

    /// <summary>The shared client of <paramref name="environment"/> for <paramref name="token"/> (empty: no token).</summary>
    public IMeshClient ClientFor(EnvironmentOptions environment, string token)
    {
        var entry = clients.GetOrAdd((environment.Name, token), key => new Entry(Create(key.Environment, key.Token)));
        Volatile.Write(ref entry.LastUsed, Environment.TickCount64);
        return entry.Client;
    }

    /// <summary>A client of its own, for a sign-in check, so a refused token does not stay in the pool.</summary>
    public MeshClient Probe(EnvironmentOptions environment, string token) => Create(environment.Name, token);

    private MeshClient Create(string environment, string token)
    {
        var (options, nodes) = environments[environment];
        return new MeshClient(nodes, new MeshClientOptions
        {
            UseTls = options.UseTls,
            Token = token.Length == 0 ? null : token,
            Datacenter = options.Datacenter,
            Rack = options.Rack,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            RequestTimeout = TimeSpan.FromSeconds(10),
            PoolSize = 2,
        }, Loggers?.CreateLogger<MeshClient>());
    }

    private void Sweep()
    {
        var now = Environment.TickCount64;
        foreach (var (key, entry) in clients)
        {
            if (now - Volatile.Read(ref entry.LastUsed) > IdleTime.TotalMilliseconds && clients.TryRemove(new KeyValuePair<(string, string), Entry>(key, entry)))
            {
                _ = entry.Client.DisposeAsync().AsTask();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await sweeper.DisposeAsync().ConfigureAwait(false);
        foreach (var entry in clients.Values)
        {
            await entry.Client.DisposeAsync().ConfigureAwait(false);
        }

        clients.Clear();
    }

    private sealed class Entry(MeshClient client)
    {
        public readonly MeshClient Client = client;
        public long LastUsed;
    }
}

/// <summary>A request needs a sign-in to its environment first (answered 401).</summary>
public sealed class SignInRequiredException(string environment)
    : Exception($"Sign in to '{environment}' first.")
{
    public string Environment { get; } = environment;
}

/// <summary>
/// The mesh client of a request: the environment named by its <c>env</c> query parameter, with the token its browser
/// signed in with.
/// </summary>
public sealed class ConfigSession(IHttpContextAccessor accessor, EnvironmentClients environments, SessionCookie cookie)
{
    private IMeshClient? mesh;

    /// <exception cref="ArgumentException">No <c>env</c>, or an unknown one (422).</exception>
    /// <exception cref="SignInRequiredException">Not signed in to that environment (401).</exception>
    public IMeshClient Mesh => mesh ??= Resolve();

    private IMeshClient Resolve()
    {
        var context = accessor.HttpContext ?? throw new InvalidOperationException("No request.");
        var name = context.Request.Query["env"].ToString();
        var environment = environments.Find(name) ?? throw new ArgumentException(
            name.Length == 0 ? "Name the environment (env=)." : $"No environment '{name}'.");
        return cookie.Read(context).TryGetValue(environment.Name, out var token)
            ? environments.ClientFor(environment, token)
            : throw new SignInRequiredException(environment.Name);
    }
}

/// <summary>Token text helpers.</summary>
internal static class Tokens
{
    /// <summary>Whether <paramref name="token"/> may go in a cookie and a handshake: printable ASCII, at most 200 characters.</summary>
    public static bool IsPlausible(string token) =>
        token.Length <= 200 && token.All(c => c is > ' ' and < (char)127) && Encoding.UTF8.GetByteCount(token) <= 200;
}
