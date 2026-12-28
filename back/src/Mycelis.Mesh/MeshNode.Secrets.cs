namespace Mycelis.Mesh;

/// <summary>Secret collections (<see cref="MeshSecrets"/>): the master seals values as it takes them, and opens them for readers.</summary>
public sealed partial class MeshNode
{
    private const string NoCertificate =
        "Secret collections (names starting with #) need the mesh's TLS certificate (Mesh:Tls): it wraps their key.";

    /// <summary>The mesh certificate's access to the key of secret collections, loaded at <see cref="Start"/>; null without TLS.</summary>
    private SecretKeys? secrets;

    /// <summary>
    /// On the controller, before an Add is proposed: the reason a secret collection can not be added, or null; with
    /// <paramref name="wrap"/> a new data key to add to the proposal when the mesh has none yet.
    /// </summary>
    private string? PrepareSecretCollection(string name, out SecretKeyWrap? wrap)
    {
        wrap = null;
        if (!MeshSecrets.IsSecret(name))
        {
            return null;
        }

        if (secrets is null)
        {
            return NoCertificate;
        }

        if (Metadata.SecretKeys.Count == 0)
        {
            try
            {
                wrap = secrets.CreateKey();
                return null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException)
            {
                return $"Can not make the key of secret collections: {ex.Message}";
            }
        }

        // The controller is not the one that encrypts, but a mesh whose nodes can not unwrap the key should not get more secrets.
        return secrets.Current(Metadata, out var error) is null ? $"Can not add a secret collection: {error}." : null;
    }

    /// <summary>
    /// <paramref name="change"/> with the values of its puts sealed if <paramref name="collection"/> is secret (else as
    /// is), or null with the reason (this node can not reach the key). Deletes and conditions are kept.
    /// </summary>
    private DataChange? Sealed(string collection, DataChange change, out string? error)
    {
        error = null;
        if (!MeshSecrets.IsSecret(collection) || change.Operations.All(o => o.Item is null))
        {
            return change;
        }

        if (Cipher(null, out error) is not { } cipher)
        {
            return null;
        }

        return new DataChange(
            change.Kind,
            [.. change.Operations.Select(o => o.Item is { } item
                ? DataOperation.Put(item with { Value = cipher.Seal(item.Key ?? "", item.Value) }, o.ExpectedVersion)
                : o)])
        {
            Stream = change.Stream,
        };
    }

    /// <summary>The entries with their values opened, for a secret collection (else as they are).</summary>
    /// <exception cref="InvalidOperationException">A value can not be opened: this node can not reach its key, or it was altered.</exception>
    private IReadOnlyList<DataEntry> Opened(string collection, IReadOnlyList<DataEntry> entries)
    {
        if (!MeshSecrets.IsSecret(collection) || entries.All(e => e.Item is null))
        {
            return entries;
        }

        return [.. entries.Select(e => Opened(collection, e)!)];
    }

    /// <inheritdoc cref="Opened(string, IReadOnlyList{DataEntry})"/>
    private DataEntry? Opened(string collection, DataEntry? entry)
    {
        if (entry?.Item is not { } item || !MeshSecrets.IsSecret(collection))
        {
            return entry;
        }

        if (!SecretCipher.TryKeyId(item.Value, out var keyId))
        {
            throw new InvalidOperationException($"{collection}: the value of '{entry.Key}' is not encrypted as a secret.");
        }

        if (Cipher(keyId.ToArray(), out var error) is not { } cipher)
        {
            throw new InvalidOperationException($"{collection}: can not read secrets: {error}.");
        }

        return entry with
        {
            Item = item with
            {
                Value = cipher.Open(item.Key ?? "", item.Value)
                    ?? throw new InvalidOperationException($"{collection}: the value of '{entry.Key}' does not decrypt (altered, or moved from another key)."),
            },
        };
    }

    /// <summary>The cipher of the key in use (<paramref name="keyId"/> null) or of the key that sealed a value, or null with the reason.</summary>
    private SecretCipher? Cipher(byte[]? keyId, out string? error)
    {
        if (secrets is null)
        {
            error = NoCertificate;
            return null;
        }

        return keyId is null ? secrets.Current(Metadata, out error) : secrets.Find(Metadata, keyId, out error);
    }
}
