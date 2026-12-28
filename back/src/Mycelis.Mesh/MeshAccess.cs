using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Mycelis.Mesh;

/// <summary>What a client may do in a mesh with an access list (<see cref="MeshAccess"/>), each role including the ones below.</summary>
public enum AccessRole : byte
{
    /// <summary>Nothing but the topology (no token, or a token the mesh does not know).</summary>
    None = 0,

    /// <summary>Metadata, reads and product requests that only read.</summary>
    Read = 1,

    /// <summary>Data changes and feeds.</summary>
    Write = 2,

    /// <summary>Adding, removing and renaming collections, stopping and starting nodes, and the access list itself.</summary>
    Admin = 3,
}

/// <summary>One identity of a mesh's access list: its name and role (its token is never stored, only a salted hash).</summary>
/// <param name="Version">The version of the change that last set it, for conditional changes.</param>
public sealed record AccessIdentity(string Name, AccessRole Role, long Version);

/// <summary>
/// A mesh's access list: the identities allowed to use it, each with a role for the whole mesh, kept in the reserved
/// collection <see cref="Collection"/> (one item per identity: its name, role and a salted SHA-256 hash of its token).
/// <list type="bullet">
/// <item>While the list is empty (or the collection does not exist), the mesh is open: every client is admin.</item>
/// <item>Otherwise a client gives its token when it connects (<see cref="MeshClientOptions.Token"/>), and the node it
/// connects to checks every request against the token's role; peers trust each other (the mesh's certificate with TLS).
/// A request beyond the role is answered "forbidden" (<see cref="MeshAccessDeniedException"/>). The topology needs
/// no token.</item>
/// <item>Tokens are made here (<see cref="CreateToken"/>: 256 random bits) and shown once; a fast hash is enough for them.
/// Without TLS (<see cref="MeshOptions.Tls"/>) a token travels in clear: the nodes warn.</item>
/// <item>The master refuses a change that leaves identities but no admin. Names starting with <c>$</c> are reserved:
/// only this collection can be added, and it can not be renamed nor removed.</item>
/// <item>A node that does not know the list yet (its copy not synced, or its metadata behind a peer's) refuses every
/// request but the topology. <see cref="MeshOptions.OpenAccess"/> makes one node ignore the list, for recovery.</item>
/// </list>
/// </summary>
public static class MeshAccess
{
    /// <summary>The reserved collection that holds the access list.</summary>
    public const string Collection = "$access";

    /// <summary>The start of every token: a token is this and 43 characters (base64url of 32 random bytes).</summary>
    public const string TokenPrefix = "myc_";

    /// <summary>Longest identity name, in characters.</summary>
    public const int MaxNameLength = 128;

    private const int SaltSize = 16;

    /// <summary>Whether <paramref name="collection"/> is reserved for the mesh (its name starts with <c>$</c>).</summary>
    public static bool IsReserved(string collection) => collection.StartsWith('$');

    /// <summary>A new random token.</summary>
    public static string CreateToken() => TokenPrefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>The stored value of an identity with <paramref name="role"/> and <paramref name="token"/>: role, salt and hash.</summary>
    public static byte[] Entry(AccessRole role, string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        return Format(role, salt, Hash(salt, Encoding.UTF8.GetBytes(token)));
    }

    /// <summary>The role named <paramref name="text"/> (read, write or admin, case ignored).</summary>
    /// <exception cref="FormatException">Not a role.</exception>
    public static AccessRole ParseRole(string text) => text.Trim().ToLowerInvariant() switch
    {
        "read" => AccessRole.Read,
        "write" => AccessRole.Write,
        "admin" => AccessRole.Admin,
        _ => throw new FormatException($"'{text}' is not a role: read, write or admin."),
    };

    /// <summary>Why <paramref name="name"/> can not name an identity, or null.</summary>
    public static string? CheckName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "An identity needs a name."
        : name.Trim() != name ? "An identity's name has no leading or trailing space."
        : name.Length > MaxNameLength ? $"An identity's name has at most {MaxNameLength} characters."
        : name.Any(char.IsControl) ? "An identity's name has no control characters."
        : null;

    /// <summary>The identities of the mesh, by name (none: the mesh is open).</summary>
    public static async Task<IReadOnlyList<AccessIdentity>> ListAsync(IMeshClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var metadata = await client.GetMetadataAsync(cancellationToken).ConfigureAwait(false);
        if (!metadata.Contains(Collection))
        {
            return [];
        }

        var all = await RetryAsync(() => client.GetAllAsync(Collection, cancellationToken), r => r.Status, cancellationToken).ConfigureAwait(false);
        Check(all.Status, null);
        return [.. all.Entries
            .Select(e => TryParse(e.Item!.Value, out var role, out _, out _) ? new AccessIdentity(e.Key, role, e.Version) : null)
            .OfType<AccessIdentity>()
            .OrderBy(i => i.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Adds the identity <paramref name="name"/> with <paramref name="role"/> and returns its token, which is stored
    /// nowhere: give it to its user now. The first identity must be an admin (the mesh is closed from then on).
    /// </summary>
    /// <exception cref="ArgumentException">An invalid name, or an identity of that name exists.</exception>
    /// <exception cref="InvalidOperationException">Refused, e.g. a first identity that is not an admin.</exception>
    public static async Task<string> AddAsync(IMeshClient client, string name, AccessRole role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (CheckName(name) is { } invalid)
        {
            throw new ArgumentException(invalid, nameof(name));
        }

        ValidRole(role);
        var metadata = await client.GetMetadataAsync(cancellationToken).ConfigureAwait(false);
        if (!metadata.Contains(Collection))
        {
            var added = await client.ChangeCollectionAsync(CollectionChange.Add(Collection), cancellationToken).ConfigureAwait(false);
            if (added.Status is not (CollectionChangeStatus.Done or CollectionChangeStatus.AlreadyExists))
            {
                throw new MeshClientException($"Could not create the access list: {added.Status}.");
            }
        }

        var token = CreateToken();
        await PutAsync(client, name, Entry(role, token), DataOperation.Absent, cancellationToken).ConfigureAwait(false);
        return token;
    }

    /// <summary>Gives the identity <paramref name="name"/> a new role (its token stays valid).</summary>
    /// <exception cref="ArgumentException">No such identity.</exception>
    /// <exception cref="InvalidOperationException">Refused: it would leave no admin.</exception>
    public static async Task SetRoleAsync(IMeshClient client, string name, AccessRole role, CancellationToken cancellationToken = default)
    {
        ValidRole(role);
        var (value, version) = await ReadAsync(client, name, cancellationToken).ConfigureAwait(false);
        TryParse(value, out _, out var salt, out var hash);
        await PutAsync(client, name, Format(role, salt, hash), version, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gives the identity <paramref name="name"/> a new token, same role, and returns it: the old one stops working.</summary>
    /// <exception cref="ArgumentException">No such identity.</exception>
    public static async Task<string> RenewAsync(IMeshClient client, string name, CancellationToken cancellationToken = default)
    {
        var (value, version) = await ReadAsync(client, name, cancellationToken).ConfigureAwait(false);
        TryParse(value, out var role, out _, out _);
        var token = CreateToken();
        await PutAsync(client, name, Entry(role, token), version, cancellationToken).ConfigureAwait(false);
        return token;
    }

    /// <summary>Removes the identity <paramref name="name"/>; removing the last one opens the mesh again.</summary>
    /// <exception cref="ArgumentException">No such identity.</exception>
    /// <exception cref="InvalidOperationException">Refused: it would leave identities but no admin.</exception>
    public static async Task RemoveAsync(IMeshClient client, string name, CancellationToken cancellationToken = default)
    {
        var (_, version) = await ReadAsync(client, name, cancellationToken).ConfigureAwait(false);
        var result = await RetryAsync(
            () => client.ApplyAsync(Collection, [DataOperation.Delete(name, version)], cancellationToken), r => r.Status, cancellationToken).ConfigureAwait(false);
        Check(result.Status, result.Message);
    }

    private static async Task<(byte[] Value, long Version)> ReadAsync(IMeshClient client, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var metadata = await client.GetMetadataAsync(cancellationToken).ConfigureAwait(false);
        if (metadata.Contains(Collection))
        {
            var one = await RetryAsync(() => client.GetOneAsync(Collection, name, cancellationToken), r => r.Status, cancellationToken).ConfigureAwait(false);
            Check(one.Status, null);
            if (one.Entries is [{ Item: { } item } entry] && TryParse(item.Value, out _, out _, out _))
            {
                return (item.Value, entry.Version);
            }
        }

        throw new ArgumentException($"No identity '{name}'.", nameof(name));
    }

    private static async Task PutAsync(IMeshClient client, string name, byte[] value, long expectedVersion, CancellationToken cancellationToken)
    {
        var result = await RetryAsync(
            () => client.ApplyAsync(Collection, [DataOperation.Put(new DataItem(name, [], value), expectedVersion)], cancellationToken),
            r => r.Status,
            cancellationToken).ConfigureAwait(false);
        if (result.Status == DataChangeStatus.Conflict)
        {
            throw expectedVersion == DataOperation.Absent
                ? new ArgumentException($"An identity '{name}' exists already.", nameof(name))
                : new InvalidOperationException($"'{name}' was changed meanwhile: try again.");
        }

        Check(result.Status, result.Message);
    }

    /// <summary>Retries while the collection's master takes it over (just added, or its master moved) or a node does not know the list yet: a few seconds.</summary>
    private static async Task<T> RetryAsync<T>(Func<Task<T>> request, Func<T, DataChangeStatus> status, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            T result;
            try
            {
                result = await request().ConfigureAwait(false);
            }
            catch (MeshAccessDeniedException ex) when (ex.NotKnownYet && attempt < 50)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (attempt >= 50 || status(result) is not (DataChangeStatus.UnknownCollection or DataChangeStatus.NotMaster or DataChangeStatus.Unreachable))
            {
                return result;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void Check(DataChangeStatus status, string? message)
    {
        switch (status)
        {
            case DataChangeStatus.Done or DataChangeStatus.Unchanged or DataChangeStatus.NotReplicated:
                return;
            case DataChangeStatus.Rejected:
                throw new InvalidOperationException(message ?? "Refused.");
            default:
                throw new MeshClientException($"The access list could not be read or changed: {status}.");
        }
    }

    private static void ValidRole(AccessRole role)
    {
        if (role is not (AccessRole.Read or AccessRole.Write or AccessRole.Admin))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "A role is read, write or admin.");
        }
    }

    internal static byte[] Hash(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> token)
    {
        var buffer = new byte[salt.Length + token.Length];
        salt.CopyTo(buffer);
        token.CopyTo(buffer.AsSpan(salt.Length));
        return SHA256.HashData(buffer);
    }

    private static byte[] Format(AccessRole role, byte[] salt, byte[] hash) =>
        Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{role.ToString().ToLowerInvariant()}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}"));

    /// <summary>Reads a stored value: <c>role:salt:hash</c> (salt and hash in base64, the hash a SHA-256).</summary>
    internal static bool TryParse(ReadOnlySpan<byte> value, out AccessRole role, out byte[] salt, out byte[] hash)
    {
        role = AccessRole.None;
        salt = hash = [];
        var parts = Encoding.UTF8.GetString(value).Split(':');
        if (parts.Length != 3)
        {
            return false;
        }

        try
        {
            role = ParseRole(parts[0]);
            salt = Convert.FromBase64String(parts[1]);
            hash = Convert.FromBase64String(parts[2]);
            return salt.Length >= 8 && hash.Length == SHA256.HashSizeInBytes;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Why the access list may not hold <paramref name="items"/> (each a name and its stored value), or null: every value
    /// well formed, every name valid, and an admin among them unless there are none.
    /// </summary>
    internal static string? CheckList(IEnumerable<(string Name, byte[] Value)> items)
    {
        var any = false;
        var admin = false;
        foreach (var (name, value) in items)
        {
            if (CheckName(name) is { } invalid)
            {
                return invalid;
            }

            if (!TryParse(value, out var role, out _, out _))
            {
                return $"'{name}': not an access entry (role:salt:hash).";
            }

            any = true;
            admin |= role == AccessRole.Admin;
        }

        return any && !admin ? "The access list needs an admin while it has identities: the first identity must be an admin, and the last admin goes only with everyone else (which opens the mesh again)." : null;
    }
}

/// <summary>A node refused a request: the client's token is missing, unknown, or its role is not enough.</summary>
public sealed class MeshAccessDeniedException(string message, bool notKnownYet = false) : MeshClientException(message)
{
    /// <summary>
    /// The node does not know the access list yet (just created, being synced, or its metadata behind): the same
    /// request may succeed in a moment or on another node. The client tries its other nodes, the
    /// <see cref="MeshAccess"/> helpers retry.
    /// </summary>
    public bool NotKnownYet { get; } = notKnownYet;
}

/// <summary>
/// One state of a node's access list, immutable: what it was built from (to see when it is out of date) and the
/// identities, or open (every client admin), or closed (the list is not known yet: nothing but the topology).
/// </summary>
internal sealed class AccessList
{
    private readonly (string Name, AccessRole Role, byte[] Salt, byte[] Hash)[] identities;

    private AccessList(object? source, long version, bool synced, MeshMetadata? metadata, (string, AccessRole, byte[], byte[])[] identities, AccessKind kind)
    {
        Source = source;
        Version = version;
        Synced = synced;
        Metadata = metadata;
        this.identities = identities;
        Kind = kind;
    }

    public enum AccessKind
    {
        Open,
        Closed,
        Enforced,
    }

    /// <summary>For tests and <see cref="MeshOptions.OpenAccess"/>: every client is admin.</summary>
    public static AccessList AlwaysOpen { get; } = new(null, 0, true, null, [], AccessKind.Open);

    public AccessKind Kind { get; }

    /// <summary>The collection's state it was read from (null: no such collection).</summary>
    public object? Source { get; }

    public long Version { get; }

    public bool Synced { get; }

    /// <summary>The metadata it was built for, when there was no collection (null otherwise).</summary>
    public MeshMetadata? Metadata { get; }

    public int Count => identities.Length;

    public static AccessList Open(MeshMetadata metadata) => new(null, 0, true, metadata, [], AccessKind.Open);

    public static AccessList Closed(object? source, long version, bool synced, MeshMetadata? metadata) => new(source, version, synced, metadata, [], AccessKind.Closed);

    public static AccessList Of(object source, long version, IEnumerable<DataEntry> items)
    {
        List<(string, AccessRole, byte[], byte[])> list = [];
        foreach (var entry in items)
        {
            if (entry.Item is { } item && MeshAccess.TryParse(item.Value, out var role, out var salt, out var hash))
            {
                list.Add((entry.Key, role, salt, hash));
            }
        }

        return new(source, version, true, null, [.. list], list.Count == 0 ? AccessKind.Open : AccessKind.Enforced);
    }

    /// <summary>The role of a client that gave <paramref name="token"/> (null: none) when it connected.</summary>
    public AccessRole RoleOf(byte[]? token)
    {
        switch (Kind)
        {
            case AccessKind.Open:
                return AccessRole.Admin;
            case AccessKind.Closed:
                return AccessRole.None;
        }

        if (token is null)
        {
            return AccessRole.None;
        }

        foreach (var (_, role, salt, hash) in identities)
        {
            if (CryptographicOperations.FixedTimeEquals(MeshAccess.Hash(salt, token), hash))
            {
                return role;
            }
        }

        return AccessRole.None;
    }

    /// <summary>Why a client with <paramref name="token"/> and <paramref name="role"/> may not do what needs <paramref name="needed"/>.</summary>
    public string Refusal(byte[]? token, AccessRole role, AccessRole needed) =>
        Kind == AccessKind.Closed ? "This node does not know the mesh's access list yet: try again in a moment, or another node."
        : token is null ? "This mesh has an access list: connect with a token (MeshClientOptions.Token, --token or MYCELIS_TOKEN)."
        : role == AccessRole.None ? "The token is not valid in this mesh (unknown, renewed or removed)."
        : $"Your token's role is {role.ToString().ToLowerInvariant()}: this needs {needed.ToString().ToLowerInvariant()}.";
}
