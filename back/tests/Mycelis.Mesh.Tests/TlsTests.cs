using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Mycelis.Mesh.Tests;

[CancelAfter(30_000)]
public class TlsTests
{
    private const string Password = "test";
    private string folder = null!;
    private MeshTlsOptions meshCertificate = null!;
    private MeshTlsOptions otherCertificate = null!;

    [OneTimeSetUp]
    public void CreateCertificates()
    {
        folder = Path.Combine(Path.GetTempPath(), "mycelis-tls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        meshCertificate = new MeshTlsOptions { Certificate = CreateCertificate("mesh"), Password = Password };
        otherCertificate = new MeshTlsOptions { Certificate = CreateCertificate("other"), Password = Password };
    }

    [OneTimeTearDown]
    public void DeleteCertificates() => Directory.Delete(folder, recursive: true);

    /// <summary>A self-signed certificate in a PFX file, as an operator would make one for the mesh.</summary>
    private string CreateCertificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=mycelis-{name}", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var path = Path.Combine(folder, name + ".pfx");
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, Password));
        return path;
    }

    private static DataItem Item(string key, string value) => new(key, [], Encoding.UTF8.GetBytes(value));

    [Test]
    public async Task A_mesh_with_TLS_elects_a_controller_and_serves_TLS_clients(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3, tls: [meshCertificate, meshCertificate, meshCertificate]);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);

        await using var client = new MeshClient([mesh[2].Self], new MeshClientOptions { UseTls = true, HealthCheckInterval = TimeSpan.Zero });
        var added = await client.ChangeCollectionAsync(CollectionChange.Add("orders"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 0), cancellationToken);
        var put = await client.PutAsync("orders", Item("a", "1"), cancellationToken);
        var read = await client.GetOneAsync("orders", "a", cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("orders") == 1), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh.Nodes.Select(n => n.UsesTls), Is.All.True);
            Assert.That((added.Status, put.Status), Is.EqualTo((CollectionChangeStatus.Done, DataChangeStatus.Done)));
            Assert.That(Encoding.UTF8.GetString(read.Items.Single().Value), Is.EqualTo("1"));
        }
    }

    [Test]
    public async Task A_client_without_TLS_is_refused_by_a_mesh_with_TLS_and_told_why(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1, tls: [meshCertificate]);
        mesh.StartAll();
        await using var plain = new MeshClient([mesh[0].Self], new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });

        Assert.That(async () => await plain.GetTopologyAsync(cancellationToken),
            Throws.InstanceOf<MeshClientException>().With.Message.Contains("This mesh uses TLS"));
    }

    [Test]
    public async Task A_TLS_client_is_refused_by_a_mesh_without_TLS(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(1);
        mesh.StartAll();
        await using var secure = new MeshClient([mesh[0].Self], new MeshClientOptions { UseTls = true, HealthCheckInterval = TimeSpan.Zero });

        Assert.That(async () => await secure.GetTopologyAsync(cancellationToken),
            Throws.InstanceOf<MeshClientException>().With.Message.Contains("TLS handshake"));
    }

    [Test]
    public async Task Nodes_connect_only_with_the_same_certificate(CancellationToken cancellationToken)
    {
        // Ranks 0 and 1 share the mesh's certificate; rank 2 has another one, rank 3 no TLS.
        await using var mesh = TestMesh.Create(4, tls: [meshCertificate, meshCertificate, otherCertificate, null]);
        mesh.StartAll();
        await TestMesh.WaitUntilAsync(() => mesh[0].ConnectedPeers.Contains(mesh[1].Self), cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken); // Every node retried its connects every 50 ms meanwhile.

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mesh[0].ConnectedPeers, Is.EquivalentTo(new[] { mesh[1].Self }));
            Assert.That(mesh[1].ConnectedPeers, Is.EquivalentTo(new[] { mesh[0].Self }));
            Assert.That(mesh[2].ConnectedPeers, Is.Empty, "another certificate");
            Assert.That(mesh[3].ConnectedPeers, Is.Empty, "no TLS");
        }
    }

    [Test]
    public async Task A_TLS_connection_without_the_certificate_can_not_pose_as_a_node(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(2, tls: [meshCertificate, meshCertificate]);
        mesh[0].Start(); // Rank 1 stays down: its address is free to impersonate.

        using var socket = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        await socket.ConnectAsync(mesh[0].Self.ToEndPoint(), cancellationToken);
        await using var stream = await MeshTls.ConnectAsClientAsync(socket.GetStream(), mesh[0].Self, cancellationToken);
        await MessageFraming.WriteAsync(stream, Handshake.Create(mesh[1].Self), cancellationToken);
        var read = await stream.ReadAsync(new byte[16], cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(read, Is.Zero, "the node closed the connection");
            Assert.That(mesh[0].ConnectedPeers, Is.Empty);
        }
    }

    [Test]
    public async Task A_plain_handshake_starting_with_0x16_is_not_taken_for_TLS(CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        async Task<bool?> SeenAsync(byte[] first)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            using var accepted = await listener.AcceptTcpClientAsync(cancellationToken);
            await client.GetStream().WriteAsync(first, cancellationToken);
            return await MeshTls.StartsWithTlsAsync(accepted.Client, cancellationToken);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await SeenAsync([0x16, 0x00, 0x00, 0x00, .. new byte[22]]), Is.False, "a 22-byte frame: length 0x16, then 0");
            Assert.That(await SeenAsync([0x16, 0x03, 0x01, 0x00, 0x05]), Is.True, "a TLS handshake record");
            Assert.That(await SeenAsync([0x04, 0x00, 0x00, 0x00, .. "MYCM"u8.ToArray()]), Is.False);
        }
    }
}
