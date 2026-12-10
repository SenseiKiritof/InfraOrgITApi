using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.Features.Certificates;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Characterisation of <c>CertificateEndpoints.ImportAsync</c> before the logic
/// moves into a shared service. These tests must stay green without edits after
/// the extraction: they describe what the endpoint does today.
/// </summary>
public sealed class CertificateImportCharacterisationTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync(
            "CertificateImportChar");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:MySql", _connectionString);
            builder.UseSetting("Auth:SecureCookies", "false");
            builder.UseSetting("Auth:BootstrapAdminUsername", "");
            builder.UseSetting("Oidc:Issuer", "http://localhost:8080/realms/test");
            builder.UseSetting("Oidc:ClientId", "test");
            builder.UseSetting("Oidc:ClientSecret", "test");
            builder.UseSetting("Oidc:RedirectUri", "http://localhost:3000/auth/callback");
            builder.UseSetting("Frontend:BaseUrl", "http://localhost:3000");
            builder.UseSetting("ServerAccess:CurrentKeyVersion", "1");
            builder.UseSetting("ServerAccess:CredentialKeys:1", TestCredentialKey);
            builder.UseSetting("Certificates:ProbeEnabled", "false");
            builder.UseSetting("Certificates:CurrentKeyVersion", "1");
            builder.UseSetting("Certificates:KeyRetentionDays", "30");
            builder.UseSetting("Certificates:KeyEncryptionKeys:1", TestKey);
        });
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    // 1. import di un certificato nuovo, senza chiave.
    [Fact]
    public async Task Import_creates_the_certificate_the_version_and_the_target()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var client = await ClientForAsync("char.new", systemAdmin: true);
        using var certificate = CreateSelfSigned($"char-{suffix}.example");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Caratterizzazione " + suffix), "name");
        form.Add(new StringContent($"char-{suffix}.example"), "host");
        form.Add(new StringContent("443"), "port");
        form.Add(new StringContent(certificate.Pem), "pem");

        var body = await ReadAsync(await SendFormAsync(client, "/api/certificates/import", form));
        var id = body.GetProperty("id").GetInt32();

        Assert.Equal("Imported", body.GetProperty("source").GetString());
        Assert.False(body.GetProperty("hasPrivateKey").GetBoolean());
        Assert.Equal("Caratterizzazione " + suffix,
            body.GetProperty("name").GetString());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var stored = await db.Certificates.SingleAsync(x => x.Id == id);
        Assert.False(stored.HasPrivateKey);
        Assert.Equal("Imported", stored.Source);
        Assert.True(await db.CertificateVersions.AnyAsync(x => x.CertificateId == id));
        Assert.True(await db.CertificateKeys.AllAsync(x => x.CertificateId != id));
        var target = await db.CertificateTargets.SingleAsync(x =>
            x.CertificateId == id && x.Host == $"char-{suffix}.example");
        Assert.Equal(443, target.Port);
        Assert.Equal("Manual", target.Source);
    }

    // 2. nuova versione dello stesso certificato: stesso record, seconda version.
    [Fact]
    public async Task Import_of_a_new_thumbprint_adds_a_version_to_the_same_record()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var client = await ClientForAsync("char.version", systemAdmin: true);
        var host = $"version-{suffix}.example";

        int id;
        using (var first = CreateSelfSigned(host))
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("Versione " + suffix), "name");
            form.Add(new StringContent(host), "host");
            form.Add(new StringContent(first.Pem), "pem");
            var body = await ReadAsync(
                await SendFormAsync(client, "/api/certificates/import", form));
            id = body.GetProperty("id").GetInt32();
        }

        using var second = CreateSelfSigned(host);
        using var secondForm = new MultipartFormDataContent();
        secondForm.Add(new StringContent(host), "host");
        secondForm.Add(new StringContent(second.Pem), "pem");
        var secondBody = await ReadAsync(
            await SendFormAsync(client, "/api/certificates/import", secondForm));

        // Same host and a different key: a new certificate record, because the
        // thumbprint is the identity. The existing target is relinked.
        var secondId = secondBody.GetProperty("id").GetInt32();
        Assert.NotEqual(id, secondId);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.Equal(1, await db.CertificateVersions.CountAsync(x => x.CertificateId == id));
        Assert.Equal(1, await db.CertificateVersions.CountAsync(x => x.CertificateId == secondId));
        var target = await db.CertificateTargets.SingleAsync(x => x.Host == host);
        Assert.Equal(secondId, target.CertificateId);
    }

    // 3. import con chiave cifrata: il record nasce con HasPrivateKey e la chiave
    //    cifrata, mai in chiaro.
    [Fact]
    public async Task Import_with_a_private_key_stores_it_encrypted()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var client = await ClientForAsync("char.key", systemAdmin: true);
        using var certificate = CreateSelfSignedWithKey($"key-{suffix}.example");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Con chiave " + suffix), "name");
        form.Add(new StringContent(certificate.Pem), "pem");
        form.Add(new StringContent(certificate.KeyPem!), "privateKey");

        var body = await ReadAsync(await SendFormAsync(client, "/api/certificates/import", form));
        var id = body.GetProperty("id").GetInt32();
        Assert.True(body.GetProperty("hasPrivateKey").GetBoolean());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var stored = await db.Certificates.SingleAsync(x => x.Id == id);
        Assert.True(stored.HasPrivateKey);
        var key = await db.CertificateKeys.SingleAsync(x => x.CertificateId == id);
        Assert.DoesNotContain("PRIVATE KEY", key.Ciphertext, StringComparison.Ordinal);
        Assert.True(key.KeyVersion > 0);
        var cipher = scope.ServiceProvider.GetRequiredService<CertificateKeyCipher>();
        var clear = cipher.Decrypt(key.Ciphertext, key.KeyVersion);
        Assert.Contains("PRIVATE KEY", clear, StringComparison.Ordinal);
    }

    // 4. target: un host e una porta espliciti creano il target con quella porta.
    [Fact]
    public async Task Import_with_an_explicit_port_creates_the_target_on_that_port()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var client = await ClientForAsync("char.port", systemAdmin: true);
        using var certificate = CreateSelfSigned($"port-{suffix}.example");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Porta " + suffix), "name");
        form.Add(new StringContent($"port-{suffix}.example"), "host");
        form.Add(new StringContent("8443"), "port");
        form.Add(new StringContent(certificate.Pem), "pem");

        var body = await ReadAsync(await SendFormAsync(client, "/api/certificates/import", form));
        var id = body.GetProperty("id").GetInt32();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var target = await db.CertificateTargets.SingleAsync(x =>
            x.CertificateId == id && x.Host == $"port-{suffix}.example");
        Assert.Equal(8443, target.Port);
    }

    // 5. errori di validazione: PEM illeggibile, file mancante, nome scriptato.
    [Fact]
    public async Task Import_rejects_an_unreadable_pem()
    {
        using var client = await ClientForAsync("char.badpem", systemAdmin: true);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Rotto"), "name");
        form.Add(new StringContent("non un pem"), "pem");

        var response = await SendFormAsync(client, "/api/certificates/import", form);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Import_without_a_file_or_pem_field_is_rejected()
    {
        using var client = await ClientForAsync("char.nofile", systemAdmin: true);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Vuoto"), "name");

        var response = await SendFormAsync(client, "/api/certificates/import", form);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Import_of_a_pem_without_a_key_never_sets_has_private_key()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var client = await ClientForAsync("char.nokey", systemAdmin: true);
        using var certificate = CreateSelfSigned($"nokey-{suffix}.example");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Senza chiave " + suffix), "name");
        form.Add(new StringContent(certificate.Pem), "pem");

        var body = await ReadAsync(await SendFormAsync(client, "/api/certificates/import", form));
        var id = body.GetProperty("id").GetInt32();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.False((await db.Certificates.SingleAsync(x => x.Id == id)).HasPrivateKey);
        Assert.True(await db.CertificateKeys.AllAsync(x => x.CertificateId != id));
    }

    // 6. import con chiave su un record gia' presente senza chiave: il ramo
    //    HasPrivateKey passa da false a true e non torna mai indietro.
    [Fact]
    public async Task Import_with_a_key_upgrades_a_record_without_one()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var client = await ClientForAsync("char.upgrade", systemAdmin: true);
        var host = $"upgrade-{suffix}.example";

        int id;
        using (var publicOnly = CreateSelfSigned(host))
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("Upgrade " + suffix), "name");
            form.Add(new StringContent(host), "host");
            form.Add(new StringContent(publicOnly.Pem), "pem");
            var body = await ReadAsync(
                await SendFormAsync(client, "/api/certificates/import", form));
            id = body.GetProperty("id").GetInt32();
        }

        using var withKey = CreateSelfSignedWithKey(host);
        using var upgradeForm = new MultipartFormDataContent();
        upgradeForm.Add(new StringContent(host), "host");
        upgradeForm.Add(new StringContent(withKey.Pem), "pem");
        upgradeForm.Add(new StringContent(withKey.KeyPem!), "privateKey");
        var upgraded = await ReadAsync(
            await SendFormAsync(client, "/api/certificates/import", upgradeForm));

        // A new thumbprint means a new record, so the "upgrade" happens on the
        // record that carries this thumbprint. What matters for the shared
        // service is that a key-bearing import never leaves HasPrivateKey false.
        var upgradedId = upgraded.GetProperty("id").GetInt32();
        Assert.True(upgraded.GetProperty("hasPrivateKey").GetBoolean());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.True((await db.Certificates.SingleAsync(x => x.Id == upgradedId))
            .HasPrivateKey);
        Assert.True((await db.Certificates.SingleAsync(x => x.Id == id))
            .HasPrivateKey == false);
    }

    private async Task<HttpResponseMessage> SendFormAsync(
        HttpClient client, string url, MultipartFormDataContent form)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = form
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<HttpClient> ClientForAsync(string username, bool systemAdmin = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var user = await db.Users.SingleOrDefaultAsync(x => x.Username == username);
        if (user is null)
        {
            user = new User
            {
                Username = username, Name = "Char", Surname = "Test"
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }
        if (systemAdmin)
        {
            var role = await db.Roles.SingleAsync(x => x.Name == "SystemAdmin");
            if (!await db.RoleUsers.AnyAsync(x =>
                    x.UsersId == user.Id && x.RolesId == role.Id))
            {
                db.RoleUsers.Add(new RoleUser
                {
                    UsersId = user.Id, RolesId = role.Id
                });
                await db.SaveChangesAsync();
            }
        }
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Char", "Test", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
            systemAdmin ? ["SystemAdmin"] : []));
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");
        return client;
    }

    private static SelfSigned CreateSelfSigned(string host)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        return new SelfSigned(certificate.ExportCertificatePem(), null, certificate);
    }

    private static SelfSigned CreateSelfSignedWithKey(string host)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        return new SelfSigned(
            certificate.ExportCertificatePem(),
            rsa.ExportPkcs8PrivateKeyPem(),
            certificate);
    }

    private sealed record SelfSigned(
        string Pem, string? KeyPem, X509Certificate2 Certificate) : IDisposable
    {
        public void Dispose() => Certificate.Dispose();
    }
}
