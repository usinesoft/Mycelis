using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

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
            catch (Exception ex) when (ex is InvalidOperationException or CryptographicException)
            {
                return $"Can not make the key of secret collections: {ex.Message}";
            }
        }

        // The controller is not the one that encrypts, but a mesh whose nodes can not unwrap the key should not get more secrets.
        return secrets.Current(Metadata, out var error) is null ? $"Can not add a secret collection: {error}." : null;
    }

    /// <summary>
    /// The controller's side of a certificate change (under <see cref="changeGate"/>): add the data key wrapped for a
    /// new certificate, or drop the wraps of an old one, as a committed metadata change.
    /// </summary>
    private async Task<CollectionChangeResult> ApplyCertificateChangeAsync(CollectionChange change, CancellationToken cancellationToken)
    {
        var current = Metadata;
        var (status, keys, reason) = PrepareCertificateChange(current, change);
        if (keys is null)
        {
            if (reason is not null)
            {
                logger.LogWarning("{Operation} refused: {Reason}", change.Operation, reason);
            }

            return new CollectionChangeResult(status, current.Version, Self, reason);
        }

        var proposed = current.WithSecretKeys(keys);
        var outcome = await CommitAsync(proposed, cancellationToken).ConfigureAwait(false);
        if (outcome != CollectionChangeStatus.Done)
        {
            logger.LogWarning("{Operation} not applied: {Outcome}", change.Operation, outcome);
            return new CollectionChangeResult(outcome, Metadata.Version, outcome == CollectionChangeStatus.NoQuorum ? Self : null);
        }

        logger.LogInformation("Metadata v{Version}: {Operation} {Certificate}", proposed.Version, change.Operation, CertificateHashOf(change));
        return new CollectionChangeResult(CollectionChangeStatus.Done, proposed.Version, Self);
    }

    private static string CertificateHashOf(CollectionChange change)
    {
        if (change.Operation == CollectionOperation.RemoveSecretCertificate)
        {
            return Convert.ToHexString(change.Certificate ?? []);
        }

        using var certificate = X509CertificateLoader.LoadCertificate(change.Certificate ?? []);
        return Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    /// <summary>
    /// The secret keys a certificate change leads to, or null with the status and, for InvalidSettings, the reason.
    /// <list type="bullet">
    /// <item>Add: every data key gets a wrap for the new certificate, made with its public key from the key this node
    /// unwraps with its own certificate; AlreadyExists when every key has one.</item>
    /// <item>Remove: the wraps for that certificate go (NotFound when there is none), never those of the certificate
    /// this node uses, and only if every data key keeps a wrap for it: the nodes must still reach every key.</item>
    /// </list>
    /// </summary>
    private (CollectionChangeStatus Status, List<SecretKeyWrap>? Keys, string? Reason) PrepareCertificateChange(MeshMetadata current, CollectionChange change)
    {
        if (secrets is null)
        {
            return (CollectionChangeStatus.InvalidSettings, null, NoCertificate);
        }

        if (current.SecretKeys.Count == 0)
        {
            return (CollectionChangeStatus.InvalidSettings, null,
                "The mesh has no key for secret collections yet (it is made with the first # collection): there is nothing to wrap.");
        }

        var keyIds = current.SecretKeys.Select(k => k.KeyId).DistinctBy(Convert.ToHexString).ToList();
        if (change.Operation == CollectionOperation.RemoveSecretCertificate)
        {
            var hash = change.Certificate ?? [];
            if (!current.SecretKeys.Any(k => k.Certificate.AsSpan().SequenceEqual(hash)))
            {
                return (CollectionChangeStatus.NotFound, null, null);
            }

            if (hash.AsSpan().SequenceEqual(secrets.CertificateHash))
            {
                return (CollectionChangeStatus.InvalidSettings, null,
                    $"The nodes use the certificate {Convert.ToHexString(hash)}: switch every node to the new certificate first, then remove the old one.");
            }

            var kept = current.SecretKeys.Where(k => !k.Certificate.AsSpan().SequenceEqual(hash)).ToList();
            var orphan = keyIds.FirstOrDefault(id => !kept.Any(k => k.KeyId.AsSpan().SequenceEqual(id) && k.Certificate.AsSpan().SequenceEqual(secrets.CertificateHash)));
            return orphan is null
                ? (CollectionChangeStatus.Done, kept, null)
                : (CollectionChangeStatus.InvalidSettings, null,
                    $"The key {Convert.ToHexString(orphan)} of secret collections would no longer be wrapped for the certificate the nodes use ({Convert.ToHexString(secrets.CertificateHash)}).");
        }

        X509Certificate2 target;
        try
        {
            target = X509CertificateLoader.LoadCertificate(change.Certificate ?? []);
        }
        catch (CryptographicException ex)
        {
            return (CollectionChangeStatus.InvalidSettings, null, $"Not a certificate (DER): {ex.Message}");
        }

        using (target)
        {
            var targetHash = target.GetCertHash(HashAlgorithmName.SHA256);
            List<SecretKeyWrap> keys = [.. current.SecretKeys];
            foreach (var id in keyIds.Where(id => !current.SecretKeys.Any(k => k.KeyId.AsSpan().SequenceEqual(id) && k.Certificate.AsSpan().SequenceEqual(targetHash))))
            {
                try
                {
                    if (secrets.Rewrap(current, id, target, out var error) is not { } wrap)
                    {
                        return (CollectionChangeStatus.InvalidSettings, null, $"Can not wrap the key of secret collections for the new certificate: {error}.");
                    }

                    keys.Add(wrap);
                }
                catch (Exception ex) when (ex is InvalidOperationException or CryptographicException)
                {
                    return (CollectionChangeStatus.InvalidSettings, null, $"Can not wrap the key of secret collections for the new certificate: {ex.Message}");
                }
            }

            return keys.Count == current.SecretKeys.Count ? (CollectionChangeStatus.AlreadyExists, null, null) : (CollectionChangeStatus.Done, keys, null);
        }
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
