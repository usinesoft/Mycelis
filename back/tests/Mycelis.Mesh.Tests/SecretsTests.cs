using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Mycelis.Mesh.Tests;

/// <summary>Secret collections (<see cref="MeshSecrets"/>): values encrypted with a data key wrapped by the mesh certificate.</summary>
[CancelAfter(60_000)]
public class SecretsTests
{
    private const string Password = "test-password";
    private string folder = null!;
    private readonly Dictionary<string, MeshTlsOptions> certificates = [];

    [OneTimeSetUp]
    public void CreateCertificates()
    {
        folder = Path.Combine(Path.GetTempPath(), "mycelis-secrets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using (var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            certificates["ec"] = Save("ec", new CertificateRequest("CN=mycelis-ec", ec, HashAlgorithmName.SHA256));
        }

        using var rsa = RSA.Create(2048);
        certificates["rsa"] = Save("rsa", new CertificateRequest("CN=mycelis-rsa", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [OneTimeTearDown]
    public void DeleteCertificates() => Directory.Delete(folder, recursive: true);

    private MeshTlsOptions Save(string name, CertificateRequest request)
    {
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var path = Path.Combine(folder, name + ".pfx");
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, Password));
        return new MeshTlsOptions { Certificate = path, Password = Password };
    }

    private static DataItem Item(string key, string value) => new(key, [], Encoding.UTF8.GetBytes(value));

    private static MeshClient Client(params NodeAddress[] nodes) =>
        new(nodes, new MeshClientOptions { UseTls = true, HealthCheckInterval = TimeSpan.Zero, RequestTimeout = TimeSpan.FromSeconds(3) });

    private async Task<TestMesh> StartAsync(string kind, CancellationToken cancellationToken, string? storageRoot = null)
    {
        var tls = certificates[kind];
        var mesh = TestMesh.Create(3, storageRoot, tls: [tls, tls, tls]);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await mesh.WaitUntilAllActiveAsync(cancellationToken);
        return mesh;
    }

    [TestCase("ec")]
    [TestCase("rsa")]
    public async Task A_secret_collection_is_encrypted_on_every_node_and_read_in_clear(string kind, CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync(kind, cancellationToken);
        await using var client = Client(mesh[1].Self);

        var added = await client.ChangeCollectionAsync(CollectionChange.Add("#db"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("#db") == 0), cancellationToken);
        var put = await client.PutAsync("#db", Item("password", "s3cret"), cancellationToken);
        var read = await client.GetOneAsync("#db", "password", cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("#db") == 1), cancellationToken);
        var stored = mesh.Nodes.Select(n => n.GetStoredEntry("#db", "password")!.Item!.Value).ToList();
        var opened = mesh.Nodes.Select(n => Encoding.UTF8.GetString(n.GetItem("#db", "password")?.Value ?? [])).ToList();
        var unchanged = await client.FeedAsync("#db", [Item("password", "s3cret")], cancellationToken);
        var second = await client.ChangeCollectionAsync(CollectionChange.Add("#other"), cancellationToken);
        var toPlain = await client.ChangeCollectionAsync(CollectionChange.Rename("#db", "db"), cancellationToken);
        var renamed = await client.ChangeCollectionAsync(CollectionChange.Rename("#db", "#database"), cancellationToken);
        await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.Metadata.Contains("#database")), cancellationToken);
        var afterRename = await client.GetOneAsync("#database", "password", cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((added.Status, put.Status, read.Status), Is.EqualTo((CollectionChangeStatus.Done, DataChangeStatus.Done, DataChangeStatus.Done)));
            Assert.That(Encoding.UTF8.GetString(read.Items.Single().Value), Is.EqualTo("s3cret"));
            Assert.That(stored, Has.All.Matches<byte[]>(v => !Encoding.UTF8.GetString(v ?? []).Contains("s3cret") && v?.Length > 6), "kept encrypted everywhere");
            Assert.That(stored.Select(Convert.ToHexString).Distinct().Count(), Is.EqualTo(1), "replicas keep the master's bytes");
            Assert.That(opened, Is.All.EqualTo("s3cret"),
                "every node opens it with the same certificate");
            Assert.That(mesh.Nodes.Select(n => n.Metadata.SecretKeys.Count), Is.All.EqualTo(1), "one key, made with the first secret collection");
            Assert.That(unchanged.Status, Is.EqualTo(DataChangeStatus.Unchanged), "sealing is deterministic");
            Assert.That(second.Status, Is.EqualTo(CollectionChangeStatus.Done));
            Assert.That(toPlain.Status, Is.EqualTo(CollectionChangeStatus.InvalidName), "a secret collection stays secret");
            Assert.That(renamed.Status, Is.EqualTo(CollectionChangeStatus.Done));
            Assert.That(Encoding.UTF8.GetString(afterRename.Items.Single().Value), Is.EqualTo("s3cret"));
        }
    }

    [Test]
    public async Task Without_TLS_a_secret_collection_is_refused_and_a_plain_one_can_not_become_secret(CancellationToken cancellationToken)
    {
        await using var mesh = TestMesh.Create(3);
        mesh.StartAll();
        await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
        await using var client = new MeshClient([mesh[0].Self], new MeshClientOptions { HealthCheckInterval = TimeSpan.Zero });

        var secret = await client.ChangeCollectionAsync(CollectionChange.Add("#db"), cancellationToken);
        await client.ChangeCollectionAsync(CollectionChange.Add("db"), cancellationToken);
        var toSecret = await client.ChangeCollectionAsync(CollectionChange.Rename("db", "#db"), cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secret.Status, Is.EqualTo(CollectionChangeStatus.InvalidSettings));
            Assert.That(secret.Message, Does.Contain("Mesh:Tls"));
            Assert.That(toSecret.Status, Is.EqualTo(CollectionChangeStatus.InvalidName));
            Assert.That(mesh.Nodes.Select(n => n.Metadata.SecretKeys.Count), Is.All.Zero);
        }
    }

    [Test]
    public async Task A_new_master_and_a_node_restarted_from_its_files_read_the_secrets(CancellationToken cancellationToken)
    {
        var root = Directory.CreateTempSubdirectory("mycelis-secrets-").FullName;
        try
        {
            await using var mesh = await StartAsync("ec", cancellationToken, root);
            int master;
            await using (var client = Client(mesh[0].Self))
            {
                await client.ChangeCollectionAsync(CollectionChange.Add("#db"), cancellationToken);
                await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("#db") == 0), cancellationToken);
                await client.PutAsync("#db", Item("password", "s3cret"), cancellationToken);
                await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("#db") == 1), cancellationToken);
                var address = mesh[0].Metadata.MasterOf("#db");
                master = Enumerable.Range(0, 3).First(i => mesh[i].Self == address);
            }

            var saved = Directory.GetFiles(root, "metadata.json", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
            await mesh.StopAsync(master);

            // Another node takes the collection over and serves it.
            var others = Enumerable.Range(0, 3).Where(i => i != master).Select(i => mesh[i].Self).ToArray();
            await using var survivor = Client(others);
            string? value = null;
            while (value is null)
            {
                var read = await survivor.GetOneAsync("#db", "password", cancellationToken);
                value = read is { Status: DataChangeStatus.Done, Items: [var item] } ? Encoding.UTF8.GetString(item.Value) : null;
                await Task.Delay(value is null ? 100 : 0, cancellationToken);
            }

            mesh.StartAgain(master);
            await TestMesh.WaitUntilAsync(() => mesh[master].GetDataVersion("#db") == 1, cancellationToken);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(saved, Has.Count.EqualTo(3).And.All.Contains("secretKeys"));
                Assert.That(value, Is.EqualTo("s3cret"));
                Assert.That(Encoding.UTF8.GetString(mesh[master].GetItem("#db", "password")!.Value), Is.EqualTo("s3cret"),
                    "the key comes back with the metadata from its files");
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestCase("ec", "rsa")]
    [TestCase("rsa", "ec")]
    public async Task Replacing_the_certificate_keeps_the_secrets(string from, string to, CancellationToken cancellationToken)
    {
        var root = Directory.CreateTempSubdirectory("mycelis-secrets-").FullName;
        try
        {
            await using var mesh = await StartAsync(from, cancellationToken, root);
            using var old = MeshSecrets.ReadCertificate(certificates[from].Certificate!, Password);
            using var next = MeshSecrets.ReadCertificate(certificates[to].Certificate!, Password);
            var oldHash = Convert.ToHexString(old.GetCertHash(HashAlgorithmName.SHA256));
            var nextHash = Convert.ToHexString(next.GetCertHash(HashAlgorithmName.SHA256));
            IReadOnlyList<SecretKeyInfo> before, during;
            bool added, again;
            InvalidOperationException? removeInUse;
            await using (var client = Client(mesh[1].Self))
            {
                await client.ChangeCollectionAsync(CollectionChange.Add("#db"), cancellationToken);
                await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("#db") == 0), cancellationToken);
                await client.PutAsync("#db", Item("password", "s3cret"), cancellationToken);
                await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.GetDataVersion("#db") == 1), cancellationToken);
                before = await MeshSecrets.ListAsync(client, cancellationToken);
                removeInUse = await Assert.ThrowsAsync<InvalidOperationException>(() => MeshSecrets.RemoveCertificateAsync(client, oldHash, cancellationToken));
                added = await MeshSecrets.AddCertificateAsync(client, next, cancellationToken);
                again = await MeshSecrets.AddCertificateAsync(client, next, cancellationToken);
                await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.Metadata.SecretKeys.Count == 2), cancellationToken);
                during = await MeshSecrets.ListAsync(client, cancellationToken);
            }

            // Every node switches to the new certificate (TLS: all at once), with its files.
            for (var i = 0; i < 3; i++)
            {
                await mesh.StopAsync(i);
            }

            for (var i = 0; i < 3; i++)
            {
                mesh.SetTls(i, certificates[to]);
                mesh.StartAgain(i);
            }

            await mesh.WaitForControllerAsync(mesh[0], cancellationToken);
            await using var after = Client(mesh[2].Self);
            string? value = null;
            while (value is null)
            {
                var read = await after.GetOneAsync("#db", "password", cancellationToken);
                value = read is { Status: DataChangeStatus.Done, Items: [var item] } ? Encoding.UTF8.GetString(item.Value) : null;
                await Task.Delay(value is null ? 100 : 0, cancellationToken);
            }

            var put = await after.PutAsync("#db", Item("user", "admin"), cancellationToken);
            await MeshSecrets.RemoveCertificateAsync(after, oldHash.ToLowerInvariant(), cancellationToken);
            await TestMesh.WaitUntilAsync(() => mesh.Nodes.All(n => n.Metadata.SecretKeys.Count == 1), cancellationToken);
            var remaining = await MeshSecrets.ListAsync(after, cancellationToken);
            var removeAgain = await Assert.ThrowsAsync<ArgumentException>(() => MeshSecrets.RemoveCertificateAsync(after, oldHash, cancellationToken));
            var user = await after.GetOneAsync("#db", "user", cancellationToken);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(before.Select(k => k.Certificate), Is.EqualTo(new[] { oldHash }));
                Assert.That(removeInUse?.Message, Does.Contain("switch every node"), "the certificate in use keeps its wrap");
                Assert.That((added, again), Is.EqualTo((true, false)));
                Assert.That(during.Select(k => k.Certificate), Is.EqualTo(new[] { oldHash, nextHash }));
                Assert.That(during.Select(k => k.KeyId).Distinct().Count(), Is.EqualTo(1), "the same data key, wrapped twice");
                Assert.That(value, Is.EqualTo("s3cret"), "the nodes on the new certificate read the old values");
                Assert.That(put.Status, Is.EqualTo(DataChangeStatus.Done));
                Assert.That(remaining.Select(k => k.Certificate), Is.EqualTo(new[] { nextHash }));
                Assert.That(remaining.Single().KeyId, Is.EqualTo(before.Single().KeyId));
                Assert.That(removeAgain?.Message, Does.Contain("not wrapped"));
                Assert.That(Encoding.UTF8.GetString(user.Items.Single().Value), Is.EqualTo("admin"));
                Assert.That(mesh.Nodes.Select(n => Encoding.UTF8.GetString(n.GetItem("#db", "password")?.Value ?? [])), Is.All.EqualTo("s3cret"));
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task A_certificate_change_is_refused_without_a_key_or_with_a_bad_certificate(CancellationToken cancellationToken)
    {
        await using var mesh = await StartAsync("ec", cancellationToken);
        await using var client = Client(mesh[0].Self);
        using var rsa = MeshSecrets.ReadCertificate(certificates["rsa"].Certificate!, Password);

        var noKey = await Assert.ThrowsAsync<InvalidOperationException>(() => MeshSecrets.AddCertificateAsync(client, rsa, cancellationToken));
        await client.ChangeCollectionAsync(CollectionChange.Add("#db"), cancellationToken);
        var garbage = await client.ChangeCollectionAsync(CollectionChange.AddSecretCertificate([1, 2, 3]), cancellationToken);
        var badHash = await Assert.ThrowsAsync<ArgumentException>(() => MeshSecrets.RemoveCertificateAsync(client, "not-a-hash", cancellationToken));
        var unknown = await Assert.ThrowsAsync<ArgumentException>(() => MeshSecrets.RemoveCertificateAsync(client, new string('A', 64), cancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(noKey?.Message, Does.Contain("no key"));
            Assert.That(garbage.Status, Is.EqualTo(CollectionChangeStatus.InvalidSettings));
            Assert.That(garbage.Message, Does.Contain("Not a certificate"));
            Assert.That(badHash?.Message, Does.Contain("SHA-256"));
            Assert.That(unknown?.Message, Does.Contain("not wrapped"));
            Assert.That(mesh.Nodes.Select(n => n.Metadata.SecretKeys.Count), Is.All.EqualTo(1));
        }
    }

    [Test]
    public void A_sealed_value_opens_only_under_its_key_and_unaltered()
    {
        var cipher = new SecretCipher(RandomNumberGenerator.GetBytes(32));
        var other = new SecretCipher(RandomNumberGenerator.GetBytes(32));
        var value = "s3cret"u8.ToArray();
        var sealedValue = cipher.Seal("password", value);
        var altered = (byte[])sealedValue.Clone();
        altered[^1] ^= 1;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cipher.Open("password", sealedValue), Is.EqualTo(value));
            Assert.That(cipher.Seal("password", value), Is.EqualTo(sealedValue), "deterministic");
            Assert.That(cipher.Seal("user", value), Is.Not.EqualTo(sealedValue), "the item's key changes the bytes");
            Assert.That(cipher.Open("user", sealedValue), Is.Null, "a value moved to another key does not open");
            Assert.That(cipher.Open("password", altered), Is.Null);
            Assert.That(other.Open("password", sealedValue), Is.Null, "another data key");
            Assert.That(cipher.Open("password", cipher.Seal("password", [])), Is.Empty);
        }
    }
}
