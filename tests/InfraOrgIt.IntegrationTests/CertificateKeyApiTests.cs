using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
/// Import and export of retained private keys over a migrated MySQL database.
/// The certificate material is generated locally; no real host is contacted.
/// </summary>
public sealed class CertificateKeyApiTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("CertificateKeyApiTests");
        _factory = CreateFactory(_connectionString, withKeyRing: true);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Import_with_private_key_stores_the_encrypted_key()
    {
        using var client = await ClientForAsync(_factory, "key.admin", systemAdmin: true);
        var response = await ImportAsync(client);

        var body = await ReadAsync(response);
        var id = body.GetProperty("id").GetInt32();
        Assert.True(body.GetProperty("hasPrivateKey").GetBoolean());
        Assert.True(body.GetProperty("hasStoredKey").GetBoolean());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.Equal(1, await db.Certificates.CountAsync());
        var stored = await db.CertificateKeys.SingleAsync(x => x.CertificateId == id);
        Assert.DoesNotContain("PRIVATE KEY", stored.Ciphertext);
        Assert.Equal(1, stored.KeyVersion);
        Assert.True((await db.Certificates.SingleAsync(x => x.Id == id)).HasPrivateKey);
    }

    [Fact]
    public async Task Export_returns_the_private_key_and_is_audited()
    {
        using var client = await ClientForAsync(_factory, "key.exporter", systemAdmin: true);
        var id = (await ReadAsync(await ImportAsync(client))).GetProperty("id").GetInt32();
        var token = await ExportTokenAsync(client, id);

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/api/certificates/{id}/private-key/export")
        {
            Content = JsonContent.Create(new { reason = "test" })
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        request.Headers.Add("X-Export-Token", token);
        var response = await client.SendAsync(request);

        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        Assert.Contains("PRIVATE KEY", text);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        using var second = new HttpRequestMessage(
            HttpMethod.Post, $"/api/certificates/{id}/private-key/export")
        {
            Content = JsonContent.Create(new { reason = "test" })
        };
        second.Headers.Add("X-CSRF-Token", "csrf");
        second.Headers.Add("Origin", "http://localhost:3000");
        second.Headers.Add("X-Export-Token", token);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(second)).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.True(await db.AuditEvents.AnyAsync(x =>
            x.Action == "certificate.key.export" && x.TargetId == id));
    }

    [Fact]
    public async Task Export_without_a_token_is_forbidden()
    {
        using var client = await ClientForAsync(_factory, "key.notoken", systemAdmin: true);
        var id = (await ReadAsync(await ImportAsync(client))).GetProperty("id").GetInt32();

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/api/certificates/{id}/private-key/export")
        {
            Content = JsonContent.Create(new { reason = "test" })
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Export_from_a_non_system_admin_is_forbidden()
    {
        using var admin = await ClientForAsync(_factory, "key.owner", systemAdmin: true);
        var id = (await ReadAsync(await ImportAsync(admin))).GetProperty("id").GetInt32();

        using var client = await ClientForAsync(_factory, "key.plain");
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/api/certificates/{id}/private-key/export")
        {
            Content = JsonContent.Create(new { reason = "test" })
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Import_with_private_key_without_the_key_ring_is_rejected()
    {
        var connectionString =
            await TestMySql.CreateDatabaseAsync("CertificateKeyNoRing");
        await using var factory = CreateFactory(connectionString, withKeyRing: false);
        using var client = await ClientForAsync(factory, "key.noring", systemAdmin: true);

        var response = await ImportAsync(client);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        bool withKeyRing) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:MySql", connectionString);
            builder.UseSetting("Auth:SecureCookies", "false");
            builder.UseSetting("Auth:BootstrapAdminUsername", "");
            builder.UseSetting("Oidc:Issuer", "http://localhost:8080/realms/test");
            builder.UseSetting("Oidc:ClientId", "test");
            builder.UseSetting("Oidc:ClientSecret", "test");
            builder.UseSetting("Oidc:RedirectUri", "http://localhost:3000/auth/callback");
            builder.UseSetting("Frontend:BaseUrl", "http://localhost:3000");
            builder.UseSetting("ServerAccess:CurrentKeyVersion", "1");
            builder.UseSetting("ServerAccess:CredentialKeys:1", TestCredentialKey);
            builder.UseSetting("ServerAccess:CommandTimeoutMinutes", "1");
            builder.UseSetting("Certificates:ProbeEnabled", "false");
            builder.UseSetting("Certificates:CurrentKeyVersion", "1");
            builder.UseSetting("Certificates:KeyRetentionDays", "30");
            if (withKeyRing)
                builder.UseSetting("Certificates:KeyEncryptionKeys:1", TestKey);
        });

    private static async Task<HttpResponseMessage> ImportAsync(HttpClient client)
    {
        var (certPem, keyPem) = CreateCertificateWithKey();
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Chiave host.example"), "name");
        form.Add(new StringContent("host.example"), "host");
        form.Add(new StringContent("443"), "port");
        form.Add(new StringContent(certPem), "pem");
        form.Add(new StringContent(keyPem), "privateKey");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/import") { Content = form };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        return await client.SendAsync(request);
    }

    private static async Task<string> ExportTokenAsync(HttpClient client, int id)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/certificates/{id}/private-key/export-token")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var body = await ReadAsync(await client.SendAsync(request));
        return body.GetProperty("token").GetString()!;
    }

    private static async Task<HttpClient> ClientForAsync(
        WebApplicationFactory<Program> factory,
        string username,
        bool systemAdmin = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var user = new User { Username = username, Name = "Test", Surname = "User" };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        if (systemAdmin)
        {
            var role = await db.Roles.SingleAsync(x => x.Name == "SystemAdmin");
            db.RoleUsers.Add(new RoleUser { RolesId = role.Id, UsersId = user.Id });
            await db.SaveChangesAsync();
        }

        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
            systemAdmin ? ["SystemAdmin"] : []));

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");
        return client;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonSerializer.Deserialize<JsonElement>(text,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static (string CertPem, string KeyPem) CreateCertificateWithKey()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=host.example", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("host.example");
        request.CertificateExtensions.Add(san.Build());

        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (certificate.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }
}
