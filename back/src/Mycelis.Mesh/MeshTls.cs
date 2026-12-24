using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Mycelis.Mesh;

/// <summary>
/// TLS for the whole mesh (section <c>Mesh:Tls</c>): set on every node or on none. Every node holds the same PFX
/// certificate and accepts a peer only if it presents exactly that certificate, in both directions (the dialing node
/// presents it as a client certificate). Clients must then connect with TLS (<see cref="MeshClientOptions.UseTls"/>);
/// they do not check the node's certificate.
/// </summary>
public sealed class MeshTlsOptions
{
    /// <summary>
    /// Path of the PFX (PKCS #12) file holding the mesh's certificate and its private key (relative paths start at the
    /// executable's folder); none = no TLS.
    /// </summary>
    public string? Certificate { get; set; }

    /// <summary>Password of the PFX file, if any (prefer an environment variable: <c>Mesh__Tls__Password</c>).</summary>
    public string? Password { get; set; }
}

/// <summary>
/// The TLS side of a node's connections (<see cref="MeshTlsOptions"/>), and the client's. Only the certificate itself
/// identifies a node: chain, host name and validity dates are not checked (a self-signed certificate is expected, and
/// one certificate shared by every node would stop the whole mesh at once when it expires).
/// </summary>
internal sealed class MeshTls : IDisposable
{
    /// <summary>First two bytes of a TLS handshake record: content type 22 (handshake), then major version 3.</summary>
    private const byte HandshakeRecord = 0x16;
    private const byte MajorVersion = 0x03;

    private readonly X509Certificate2 certificate;
    private readonly byte[] hash;
    private readonly SslStreamCertificateContext context;

    private MeshTls(X509Certificate2 certificate)
    {
        this.certificate = certificate;
        hash = certificate.GetCertHash(HashAlgorithmName.SHA256);
        context = SslStreamCertificateContext.Create(certificate, additionalCertificates: null, offline: true);
    }

    /// <summary>The node's TLS, or null when <see cref="MeshTlsOptions.Certificate"/> is not set.</summary>
    /// <exception cref="InvalidOperationException">The file can not be read, or holds no private key.</exception>
    public static MeshTls? Create(MeshTlsOptions? options)
    {
        if (string.IsNullOrWhiteSpace(options?.Certificate))
        {
            return null;
        }

        X509Certificate2 certificate;
        try
        {
            // Windows' TLS (SChannel) can not use an ephemeral key: there the key goes to a temporary key file,
            // removed when the certificate is disposed (when the node stops).
            certificate = X509CertificateLoader.LoadPkcs12FromFile(
                Path.GetFullPath(options.Certificate, AppContext.BaseDirectory), options.Password,
                OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Can not load the mesh certificate '{options.Certificate}' (Mesh:Tls): {ex.Message}", ex);
        }

        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException($"The mesh certificate '{options.Certificate}' (Mesh:Tls) has no private key.");
        }

        return new MeshTls(certificate);
    }

    /// <summary>When the certificate expires (logged at start: every node holds the same one).</summary>
    public DateTime NotAfter => certificate.NotAfter;

    /// <summary>SHA-256 of the certificate, in hexadecimal (logged at start, to compare nodes).</summary>
    public string Thumbprint => Convert.ToHexString(hash);

    /// <summary>Whether <paramref name="presented"/> is exactly the mesh's certificate.</summary>
    public bool IsMeshCertificate(X509Certificate? presented) =>
        presented is not null && presented.GetCertHash(HashAlgorithmName.SHA256).AsSpan().SequenceEqual(hash);

    /// <summary>
    /// The node's side of an accepted TLS connection. A client certificate is asked for, and accepted only if it is
    /// the mesh's; a client presents none, so whether a peer did is checked after its handshake frame
    /// (<see cref="IsMeshCertificate"/> on <see cref="SslStream.RemoteCertificate"/>).
    /// </summary>
    public async Task<SslStream> AcceptAsync(NetworkStream inner, CancellationToken cancellationToken)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = context,
                    ClientCertificateRequired = true,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, presented, _, _) => presented is null || IsMeshCertificate(presented),
                },
                cancellationToken).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A node's side of a connection it dials: it presents the mesh's certificate and accepts only that one.</summary>
    public async Task<SslStream> ConnectAsync(NetworkStream inner, NodeAddress peer, CancellationToken cancellationToken)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = peer.Address.ToString(),
                    ClientCertificates = [certificate],
                    // Always this one: Windows would otherwise offer only certificates from issuers the server trusts.
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, presented, _, _) => IsMeshCertificate(presented),
                },
                cancellationToken).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A client's side (<see cref="MeshClientOptions.UseTls"/>): encrypted, the node's certificate not checked.</summary>
    public static async Task<SslStream> ConnectAsClientAsync(NetworkStream inner, NodeAddress node, CancellationToken cancellationToken)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = node.Address.ToString(),
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                },
                cancellationToken).ConfigureAwait(false);
            return ssl;
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw new IOException($"TLS handshake with {node} failed ({ex.Message}); does the mesh use TLS (Mesh:Tls)?", ex);
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Whether an accepted connection starts with a TLS handshake (looked at without reading it): true, false for a
    /// plain handshake frame, null if it closed first. Two bytes, since a plain frame's first byte (its length) may be
    /// 0x16 too, but its second one is then 0.
    /// </summary>
    public static async Task<bool?> StartsWithTlsAsync(Socket socket, CancellationToken cancellationToken)
    {
        var first = new byte[2];
        while (true)
        {
            var received = await socket.ReceiveAsync(first, SocketFlags.Peek, cancellationToken).ConfigureAwait(false);
            if (received == 0)
            {
                return null;
            }

            if (first[0] != HandshakeRecord)
            {
                return false;
            }

            if (received == 2)
            {
                return first[1] == MajorVersion;
            }

            // Only the first byte has arrived: a peek would return at once again.
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose() => certificate.Dispose();
}
