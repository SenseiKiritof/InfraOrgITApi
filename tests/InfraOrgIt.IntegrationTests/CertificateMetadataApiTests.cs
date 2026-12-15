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
/// Editing the metadata of a certificate (owner, notes, auto-renew and renewal
/// window) over a migrated MySQL database: partial updates keep untouched
/// fields, changes are audited and only a system administrator can write.
/// </summary>
public sealed class CertificateMetadataApiTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("CertificateMetadataApi");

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
            builder.UseSetting("ServerAccess:CommandTimeoutMinutes", "1");
            builder.UseSetting("Certificates:ProbeEnabled", "false");
            builder.UseSetting("Certificates:CurrentKeyVersion", "1");
            builder.UseSetting("Certificates:KeyRetentionDays", "30");
            builder.UseSetting("Certificates:KeyEncryptionKeys:1", TestKey);
        });
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Put_updates_metadata_and_audits_the_change()
    {
        var id = await SeedCertificateAsync("old-owner", "old note");
        using var admin = await ClientForAsync("meta.admin", systemAdmin: true);

        var response = await SendAsync(admin, HttpMethod.Put, $"/api/certificates/{id}",
            new { owner = "team-tls", notes = "renew in spring", autoRenew = true, renewalDays = 45 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("team-tls", body.GetProperty("owner").GetString());
        Assert.Equal("renew in spring", body.GetProperty("notes").GetString());
        Assert.True(body.GetProperty("autoRenew").GetBoolean());
        Assert.Equal(45, body.GetProperty("renewalDays").GetInt32());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var stored = await db.Certificates.SingleAsync(x => x.Id == id);
        Assert.Equal("team-tls", stored.Owner);
        Assert.Equal("renew in spring", stored.Notes);
        Assert.True(stored.AutoRenew);
        Assert.Equal(45, stored.RenewalDays);
        Assert.True(await db.AuditEvents.AnyAsync(x =>
            x.TargetType == "Certificate" && x.TargetId == id &&
            x.Action == "certificate.update"));
    }

    [Fact]
    public async Task Put_with_null_fields_keeps_existing_values()
    {
        var id = await SeedCertificateAsync("keep-owner", "keep note");
        using var admin = await ClientForAsync("meta.keep", systemAdmin: true);

        var response = await SendAsync(admin, HttpMethod.Put, $"/api/certificates/{id}",
            new { renewalDays = 60 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("keep-owner", body.GetProperty("owner").GetString());
        Assert.Equal("keep note", body.GetProperty("notes").GetString());
        Assert.False(body.GetProperty("autoRenew").GetBoolean());
        Assert.Equal(60, body.GetProperty("renewalDays").GetInt32());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var stored = await db.Certificates.SingleAsync(x => x.Id == id);
        Assert.Equal("keep-owner", stored.Owner);
        Assert.Equal("keep note", stored.Notes);
        Assert.Equal(60, stored.RenewalDays);
    }

    [Fact]
    public async Task Put_rejects_a_non_positive_renewal_window()
    {
        var id = await SeedCertificateAsync("bad-owner", "bad note");
        using var admin = await ClientForAsync("meta.bad", systemAdmin: true);

        var response = await SendAsync(admin, HttpMethod.Put, $"/api/certificates/{id}",
            new { owner = "changed", renewalDays = 0 });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var stored = await db.Certificates.SingleAsync(x => x.Id == id);
        Assert.Equal("bad-owner", stored.Owner);
        Assert.Equal(30, stored.RenewalDays);
    }

    [Fact]
    public async Task Put_from_a_non_system_admin_is_forbidden()
    {
        var id = await SeedCertificateAsync("plain-owner", "plain note");
        using var plain = await ClientForAsync("meta.plain");

        var response = await SendAsync(plain, HttpMethod.Put, $"/api/certificates/{id}",
            new { owner = "nope" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var stored = await db.Certificates.SingleAsync(x => x.Id == id);
        Assert.Equal("plain-owner", stored.Owner);
    }

    [Fact]
    public async Task Put_on_a_missing_certificate_is_not_found()
    {
        using var admin = await ClientForAsync("meta.missing", systemAdmin: true);

        var response = await SendAsync(admin, HttpMethod.Put, "/api/certificates/999999",
            new { owner = "nope" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task<int> SeedCertificateAsync(string owner, string notes)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var certificate = new Certificate
        {
            Name = "meta-" + Guid.NewGuid().ToString("N")[..8],
            Source = "Imported",
            Status = "Valid",
            Subject = "CN=meta.example",
            Issuer = "CN=meta.example",
            SerialNumber = "01",
            Thumbprint = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            SubjectAlternativeNames = "meta.example",
            KeyAlgorithm = "RSA",
            HasPrivateKey = false,
            Owner = owner,
            Notes = notes,
            AutoRenew = false,
            RenewalDays = 30
        };
        db.Certificates.Add(certificate);
        await db.SaveChangesAsync();
        return certificate.Id;
    }

    private async Task<HttpClient> ClientForAsync(
        string username, bool systemAdmin = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var user = await db.Users.SingleOrDefaultAsync(x => x.Username == username);
        if (user is null)
        {
            user = new User { Username = username, Name = "Test", Surname = "User" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        if (systemAdmin)
        {
            var role = await db.Roles.SingleAsync(x => x.Name == "SystemAdmin");
            var assigned = await db.RoleUsers.AnyAsync(
                x => x.RolesId == role.Id && x.UsersId == user.Id);
            if (!assigned)
            {
                db.RoleUsers.Add(new RoleUser { RolesId = role.Id, UsersId = user.Id });
                await db.SaveChangesAsync();
            }
        }

        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
            systemAdmin ? ["SystemAdmin"] : []));

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonSerializer.Deserialize<JsonElement>(text,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
}
