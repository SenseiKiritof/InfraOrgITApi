using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Self-signed certificate generation over a migrated MySQL database. No host
/// is contacted: the target host is a documentation name.
/// </summary>
public sealed class CertificateGenerateApiTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("CertificateGenerateApiTests");
        _factory = CreateFactory(_connectionString, withKeyRing: true);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Generate_stores_the_certificate_and_the_encrypted_key()
    {
        using var client = await ClientForAsync(_factory, "gen.admin", systemAdmin: true);

        var body = await ReadAsync(await GenerateAsync(client));
        var id = body.GetProperty("id").GetInt32();
        Assert.True(body.GetProperty("hasPrivateKey").GetBoolean());
        Assert.True(body.GetProperty("hasStoredKey").GetBoolean());
        Assert.Equal("Generated", body.GetProperty("source").GetString());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var certificate = await db.Certificates.SingleAsync(x => x.Id == id);
        Assert.Equal("Generated", certificate.Source);
        Assert.Equal(1, await db.CertificateKeys.CountAsync(x => x.CertificateId == id));
        var version = await db.CertificateVersions.SingleAsync(x => x.CertificateId == id);
        Assert.DoesNotContain("PRIVATE KEY", version.Pem);

        var download = await client.GetAsync($"/api/certificates/{id}/download");
        var pem = await download.Content.ReadAsStringAsync();
        Assert.True(download.IsSuccessStatusCode, pem);
        Assert.Contains("BEGIN CERTIFICATE", pem);
        Assert.DoesNotContain("PRIVATE KEY", pem);

        using var tokenRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/certificates/{id}/private-key/export-token")
        {
            Content = JsonContent.Create(new { })
        };
        tokenRequest.Headers.Add("X-CSRF-Token", "csrf");
        tokenRequest.Headers.Add("Origin", "http://localhost:3000");
        var tokenBody = await ReadAsync(await client.SendAsync(tokenRequest));
        var exportToken = tokenBody.GetProperty("token").GetString()!;

        using var exportRequest = new HttpRequestMessage(
            HttpMethod.Post, $"/api/certificates/{id}/private-key/export")
        {
            Content = JsonContent.Create(new { reason = "test" })
        };
        exportRequest.Headers.Add("X-CSRF-Token", "csrf");
        exportRequest.Headers.Add("Origin", "http://localhost:3000");
        exportRequest.Headers.Add("X-Export-Token", exportToken);
        var export = await client.SendAsync(exportRequest);
        var exportText = await export.Content.ReadAsStringAsync();
        Assert.True(export.IsSuccessStatusCode, exportText);
        Assert.Contains("PRIVATE KEY", exportText);
    }

    [Fact]
    public async Task Generate_from_a_non_system_admin_is_forbidden()
    {
        using var client = await ClientForAsync(_factory, "gen.plain");

        var response = await GenerateAsync(client);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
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

    private static async Task<HttpResponseMessage> GenerateAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/generate")
        {
            Content = JsonContent.Create(new
            {
                name = "Certificato host.example",
                commonName = "host.example",
                sans = new[] { "alt.example" },
                keyAlgorithm = "RSA",
                keySize = 2048,
                validityDays = 90,
                host = "host.example",
                port = 443,
                environment = "Test",
                owner = "team",
                notes = "generato dai test",
                autoRenew = true,
                renewalDays = 14
            })
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        return await client.SendAsync(request);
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
}
