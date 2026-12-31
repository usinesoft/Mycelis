using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Mycelis.Mesh;

/// <summary>
/// Secret collections: a collection whose name starts with <c>#</c> holds its values encrypted everywhere they are
/// kept (store, files, replicas, sync); only the master decrypts them, for readers and the product's hooks. Keys and
/// indexes stay in clear.
/// <list type="bullet">
/// <item>The values are encrypted with a random data key (AES-256-GCM), made by the controller when the first secret
/// collection is added. The metadata holds it only wrapped with the mesh's TLS certificate (RSA-OAEP, or ECDH with an
/// ephemeral key for an EC certificate), so every node, which holds the same certificate, can unwrap it in memory,
/// and nothing new has to be distributed. Secret collections therefore need <c>Mesh:Tls</c>.</item>
/// <item>Replacing the certificate: <see cref="AddCertificateAsync"/> wraps the data key for the new one too (the
/// controller unwraps it with the certificate in use and wraps it with the new one's public key: only the public part
/// is sent), then every node switches to the new PFX, then <see cref="RemoveCertificateAsync"/> drops the old wrap.
/// The data key and the values do not change.</item>
/// <item>Encryption is deterministic (the nonce is derived from the item's key and value, SIV-like): the same value
/// under the same key gives the same bytes, so a feed of unchanged content is still Unchanged. The item's key is
/// authenticated with the value: a value can not be moved to another key.</item>
/// </list>
/// </summary>
public static class MeshSecrets
{
    /// <summary>The first character of a secret collection's name.</summary>
    public const char Prefix = '#';

    /// <summary>Whether <paramref name="collection"/> is a secret collection (its name starts with <c>#</c>).</summary>
    public static bool IsSecret(string collection) => collection.StartsWith(Prefix);

    /// <summary>The certificates the data key is wrapped for (SHA-256, hexadecimal, as nodes log theirs at start), with the key ids.</summary>
    public static async Task<IReadOnlyList<SecretKeyInfo>> ListAsync(IMeshClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var metadata = await client.GetMetadataAsync(cancellationToken).ConfigureAwait(false);
        return [.. metadata.SecretKeys.Select(k => new SecretKeyInfo(Convert.ToHexString(k.KeyId), Convert.ToHexString(k.Certificate)))];
    }

    /// <summary>
    /// Wraps the data key of secret collections for <paramref name="certificate"/> too (only its public part is sent),
    /// so nodes that switch to it still reach the secrets. False if it was already wrapped for it.
    /// </summary>
    /// <exception cref="InvalidOperationException">Refused, with the reason: e.g. no secret collection yet, a mesh without TLS, a key neither RSA nor EC.</exception>
    public static async Task<bool> AddCertificateAsync(IMeshClient client, X509Certificate2 certificate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(certificate);
        var result = await client.ChangeCollectionAsync(CollectionChange.AddSecretCertificate(certificate.RawData), cancellationToken).ConfigureAwait(false);
        return result.Status != CollectionChangeStatus.AlreadyExists && Check(result);
    }

    /// <summary>Drops the data key wrapped for the certificate <paramref name="certificateHash"/> (its SHA-256, hexadecimal): do it once every node uses the new one.</summary>
    /// <exception cref="ArgumentException">Not a SHA-256, or no key is wrapped for that certificate.</exception>
    /// <exception cref="InvalidOperationException">Refused: the nodes still use that certificate.</exception>
    public static async Task RemoveCertificateAsync(IMeshClient client, string certificateHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        byte[] hash;
        try
        {
            hash = Convert.FromHexString(certificateHash.Replace(":", "", StringComparison.Ordinal).Trim());
        }
        catch (FormatException)
        {
            hash = [];
        }

        if (hash.Length != SecretKeyWrap.CertificateSize)
        {
            throw new ArgumentException($"'{certificateHash}' is not a certificate's SHA-256 (64 hexadecimal digits).", nameof(certificateHash));
        }

        var result = await client.ChangeCollectionAsync(CollectionChange.RemoveSecretCertificate(hash), cancellationToken).ConfigureAwait(false);
        if (result.Status == CollectionChangeStatus.NotFound)
        {
            throw new ArgumentException($"The key of secret collections is not wrapped for the certificate {Convert.ToHexString(hash)}.", nameof(certificateHash));
        }

        Check(result);
    }

    /// <summary>
    /// A certificate's public part from a file: DER or PEM (<c>.cer</c>, <c>.crt</c>, <c>.pem</c>), or a PFX
    /// (<c>.pfx</c>, <c>.p12</c>) opened with <paramref name="password"/>, its private key left aside.
    /// </summary>
    /// <exception cref="IOException">The file can not be read, or is no certificate.</exception>
    public static X509Certificate2 ReadCertificate(string path, string? password = null)
    {
        try
        {
            var extension = Path.GetExtension(path);
            if (extension.Equals(".pfx", StringComparison.OrdinalIgnoreCase) || extension.Equals(".p12", StringComparison.OrdinalIgnoreCase))
            {
                using var pfx = X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.EphemeralKeySet);
                return X509CertificateLoader.LoadCertificate(pfx.RawData);
            }

            return X509CertificateLoader.LoadCertificateFromFile(path);
        }
        catch (CryptographicException ex)
        {
            throw new IOException($"'{path}' is not a certificate{(password is null ? "" : " or the password is wrong")}: {ex.Message}", ex);
        }
    }

    private static bool Check(CollectionChangeResult result) => result.Status switch
    {
        CollectionChangeStatus.Done => true,
        CollectionChangeStatus.InvalidSettings => throw new InvalidOperationException(result.Message ?? "Refused."),
        _ => throw new MeshClientException($"The certificate change was not applied: {result.Status}."),
    };
}

/// <summary>The data key of secret collections (its id) wrapped for a certificate (its SHA-256), both in hexadecimal.</summary>
public sealed record SecretKeyInfo(string KeyId, string Certificate);

/// <summary>
/// The data key of secret collections, wrapped for one certificate: the key's id (8 bytes, derived from the key), the
/// certificate's SHA-256, and the wrapped key.
/// </summary>
public sealed class SecretKeyWrap(byte[] keyId, byte[] certificate, byte[] wrapped)
{
    public const int KeyIdSize = 8;
    public const int CertificateSize = 32;

    public byte[] KeyId { get; } = keyId;

    public byte[] Certificate { get; } = certificate;

    public byte[] Wrapped { get; } = wrapped;

    internal bool IsValid => KeyId.Length == KeyIdSize && Certificate.Length == CertificateSize && Wrapped.Length is > 0 and <= ushort.MaxValue;
}

/// <summary>Encrypts and decrypts the values of secret collections with one data key. Thread-safe.</summary>
internal sealed class SecretCipher
{
    private const byte Format = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 1 + SecretKeyWrap.KeyIdSize + NonceSize + TagSize;

    private readonly byte[] valueKey;
    private readonly byte[] nonceKey;

    public SecretCipher(byte[] dataKey)
    {
        valueKey = HMACSHA256.HashData(dataKey, "mycelis-secrets-value"u8);
        nonceKey = HMACSHA256.HashData(dataKey, "mycelis-secrets-nonce"u8);
        KeyId = IdOf(dataKey);
    }

    public byte[] KeyId { get; }

    public static byte[] IdOf(byte[] dataKey) => HMACSHA256.HashData(dataKey, "mycelis-secrets-id"u8)[..SecretKeyWrap.KeyIdSize];

    /// <summary>Format (1), key id, nonce, tag, then the encrypted value; the item's key is authenticated with it.</summary>
    public byte[] Seal(string key, ReadOnlySpan<byte> value)
    {
        var keyBytes = Encoding.UTF8.GetBytes(key);
        var sealedValue = new byte[HeaderSize + value.Length];
        sealedValue[0] = Format;
        KeyId.CopyTo(sealedValue, 1);
        var nonce = sealedValue.AsSpan(1 + SecretKeyWrap.KeyIdSize, NonceSize);
        using (var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, nonceKey))
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, keyBytes.Length);
            mac.AppendData(length);
            mac.AppendData(keyBytes);
            mac.AppendData(value);
            Span<byte> hash = stackalloc byte[32];
            mac.GetHashAndReset(hash);
            hash[..NonceSize].CopyTo(nonce);
        }

        using var aes = new AesGcm(valueKey, TagSize);
        aes.Encrypt(nonce, value, sealedValue.AsSpan(HeaderSize), sealedValue.AsSpan(1 + SecretKeyWrap.KeyIdSize + NonceSize, TagSize), keyBytes);
        return sealedValue;
    }

    /// <summary>The id of the key that sealed <paramref name="sealedValue"/>, or false if it is not a sealed value.</summary>
    public static bool TryKeyId(ReadOnlySpan<byte> sealedValue, out ReadOnlySpan<byte> keyId)
    {
        keyId = sealedValue.Length >= HeaderSize && sealedValue[0] == Format ? sealedValue.Slice(1, SecretKeyWrap.KeyIdSize) : default;
        return !keyId.IsEmpty;
    }

    /// <summary>The value, or null if it was not sealed by this key for <paramref name="key"/> (or was altered).</summary>
    public byte[]? Open(string key, ReadOnlySpan<byte> sealedValue)
    {
        if (!TryKeyId(sealedValue, out var id) || !id.SequenceEqual(KeyId))
        {
            return null;
        }

        var value = new byte[sealedValue.Length - HeaderSize];
        try
        {
            using var aes = new AesGcm(valueKey, TagSize);
            aes.Decrypt(
                sealedValue.Slice(1 + SecretKeyWrap.KeyIdSize, NonceSize), sealedValue[HeaderSize..],
                sealedValue.Slice(1 + SecretKeyWrap.KeyIdSize + NonceSize, TagSize), value, Encoding.UTF8.GetBytes(key));
            return value;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }
}

/// <summary>
/// A node's access to the data key of secret collections: the mesh certificate (loaded again, its key exportable, so
/// an EC key can do ECDH) and the keys unwrapped so far.
/// </summary>
internal sealed class SecretKeys : IDisposable
{
    private const byte RsaWrap = 1;
    private const byte EcWrap = 2;
    private const int DataKeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly X509Certificate2 certificate;
    private readonly ConcurrentDictionary<string, SecretCipher> ciphers = new(StringComparer.Ordinal);

    private SecretKeys(X509Certificate2 certificate)
    {
        this.certificate = certificate;
        CertificateHash = certificate.GetCertHash(HashAlgorithmName.SHA256);
    }

    public byte[] CertificateHash { get; }

    /// <summary>The node's keys, or null without a mesh certificate.</summary>
    /// <exception cref="InvalidOperationException">The certificate can not be read.</exception>
    public static SecretKeys? Create(MeshTlsOptions? options)
    {
        if (string.IsNullOrWhiteSpace(options?.Certificate))
        {
            return null;
        }

        try
        {
            return new SecretKeys(X509CertificateLoader.LoadPkcs12FromFile(
                Path.GetFullPath(options.Certificate, AppContext.BaseDirectory), options.Password,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet));
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Can not load the mesh certificate '{options.Certificate}' (Mesh:Tls): {ex.Message}", ex);
        }
    }

    /// <summary>A new random data key, wrapped for this node's certificate.</summary>
    /// <exception cref="InvalidOperationException">The certificate's key is neither RSA nor EC.</exception>
    public SecretKeyWrap CreateKey()
    {
        var dataKey = RandomNumberGenerator.GetBytes(DataKeySize);
        var wrap = Wrap(dataKey, certificate);
        ciphers[Convert.ToHexString(wrap.KeyId)] = new SecretCipher(dataKey);
        return wrap;
    }

    /// <summary>Wraps <paramref name="dataKey"/> for <paramref name="target"/>, with its public key only.</summary>
    public static SecretKeyWrap Wrap(byte[] dataKey, X509Certificate2 target)
    {
        var keyId = SecretCipher.IdOf(dataKey);
        var hash = target.GetCertHash(HashAlgorithmName.SHA256);
        using (var rsa = target.GetRSAPublicKey())
        {
            if (rsa is not null)
            {
                return new SecretKeyWrap(keyId, hash, [RsaWrap, .. rsa.Encrypt(dataKey, RSAEncryptionPadding.OaepSHA256)]);
            }
        }

        using var ecdsa = target.GetECDsaPublicKey()
            ?? throw new InvalidOperationException("Secret collections need a mesh certificate with an RSA or EC key.");
        using var recipient = ECDiffieHellman.Create(ecdsa.ExportParameters(false));
        using var ephemeral = ECDiffieHellman.Create(ecdsa.ExportParameters(false).Curve);
        var kek = ephemeral.DeriveKeyFromHash(recipient.PublicKey, HashAlgorithmName.SHA256, "mycelis-secrets-wrap"u8.ToArray(), null);
        var publicKey = ephemeral.PublicKey.ExportSubjectPublicKeyInfo();
        var wrapped = new byte[1 + sizeof(ushort) + publicKey.Length + NonceSize + TagSize + DataKeySize];
        wrapped[0] = EcWrap;
        BinaryPrimitives.WriteUInt16LittleEndian(wrapped.AsSpan(1), (ushort)publicKey.Length);
        publicKey.CopyTo(wrapped, 1 + sizeof(ushort));
        var nonce = wrapped.AsSpan(1 + sizeof(ushort) + publicKey.Length, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(kek, TagSize);
        aes.Encrypt(nonce, dataKey, wrapped.AsSpan(wrapped.Length - DataKeySize), wrapped.AsSpan(wrapped.Length - DataKeySize - TagSize, TagSize), keyId);
        return new SecretKeyWrap(keyId, hash, wrapped);
    }

    /// <summary>
    /// The data key <paramref name="keyId"/>, unwrapped with this node's certificate, wrapped again for
    /// <paramref name="target"/> (its public key only), or null with the reason.
    /// </summary>
    /// <exception cref="InvalidOperationException">The target's key is neither RSA nor EC.</exception>
    public SecretKeyWrap? Rewrap(MeshMetadata metadata, ReadOnlySpan<byte> keyId, X509Certificate2 target, out string? error)
    {
        var id = Convert.ToHexString(keyId);
        foreach (var wrap in metadata.SecretKeys)
        {
            if (wrap.KeyId.AsSpan().SequenceEqual(keyId) && wrap.Certificate.AsSpan().SequenceEqual(CertificateHash))
            {
                if (Unwrap(wrap) is not { } dataKey || !SecretCipher.IdOf(dataKey).AsSpan().SequenceEqual(keyId))
                {
                    error = $"this node can not unwrap the key {id} with its certificate";
                    return null;
                }

                error = null;
                return Wrap(dataKey, target);
            }
        }

        error = $"the key {id} is not wrapped for this node's certificate ({Convert.ToHexString(CertificateHash)})";
        return null;
    }

    /// <summary>The cipher of the data key in use (the metadata's first), or null with the reason.</summary>
    public SecretCipher? Current(MeshMetadata metadata, out string? error) =>
        metadata.SecretKeys.Count == 0
            ? Fail("the mesh has no key for secret collections yet", out error)
            : Find(metadata, metadata.SecretKeys[0].KeyId, out error);

    /// <summary>The cipher of the data key <paramref name="keyId"/>, or null with the reason.</summary>
    public SecretCipher? Find(MeshMetadata metadata, ReadOnlySpan<byte> keyId, out string? error)
    {
        var id = Convert.ToHexString(keyId);
        if (ciphers.TryGetValue(id, out var cipher))
        {
            error = null;
            return cipher;
        }

        foreach (var wrap in metadata.SecretKeys)
        {
            if (wrap.KeyId.AsSpan().SequenceEqual(keyId) && wrap.Certificate.AsSpan().SequenceEqual(CertificateHash))
            {
                if (Unwrap(wrap) is not { } dataKey || !SecretCipher.IdOf(dataKey).AsSpan().SequenceEqual(keyId))
                {
                    return Fail($"this node can not unwrap the key {id} of secret collections with its certificate", out error);
                }

                error = null;
                return ciphers.GetOrAdd(id, _ => new SecretCipher(dataKey));
            }
        }

        return Fail($"the key {id} of secret collections is not wrapped for this node's certificate ({Convert.ToHexString(CertificateHash)})", out error);
    }

    private static SecretCipher? Fail(string reason, out string? error)
    {
        error = reason;
        return null;
    }

    private byte[]? Unwrap(SecretKeyWrap wrap)
    {
        try
        {
            var wrapped = wrap.Wrapped.AsSpan();
            switch (wrapped[0])
            {
                case RsaWrap:
                    using (var rsa = certificate.GetRSAPrivateKey())
                    {
                        return rsa?.Decrypt(wrapped[1..].ToArray(), RSAEncryptionPadding.OaepSHA256);
                    }

                case EcWrap when wrapped.Length > 1 + sizeof(ushort):
                    using (var ecdsa = certificate.GetECDsaPrivateKey())
                    {
                        if (ecdsa is null)
                        {
                            return null;
                        }

                        var length = BinaryPrimitives.ReadUInt16LittleEndian(wrapped[1..]);
                        if (wrapped.Length != 1 + sizeof(ushort) + length + NonceSize + TagSize + DataKeySize)
                        {
                            return null;
                        }

                        using var own = ECDiffieHellman.Create(ecdsa.ExportParameters(true));
                        using var sender = ECDiffieHellman.Create();
                        sender.ImportSubjectPublicKeyInfo(wrapped.Slice(1 + sizeof(ushort), length), out _);
                        var kek = own.DeriveKeyFromHash(sender.PublicKey, HashAlgorithmName.SHA256, "mycelis-secrets-wrap"u8.ToArray(), null);
                        var dataKey = new byte[DataKeySize];
                        using var aes = new AesGcm(kek, TagSize);
                        aes.Decrypt(
                            wrapped.Slice(1 + sizeof(ushort) + length, NonceSize), wrapped[^DataKeySize..],
                            wrapped.Slice(wrapped.Length - DataKeySize - TagSize, TagSize), dataKey, wrap.KeyId);
                        return dataKey;
                    }

                default:
                    return null;
            }
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Dispose() => certificate.Dispose();
}
