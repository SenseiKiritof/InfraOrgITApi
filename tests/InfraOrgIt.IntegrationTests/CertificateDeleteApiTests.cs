using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.Features.Certificates;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Deleting a certificate over a migrated MySQL database: the row and every
/// child go away, the targets keep existing with a null link, and the removal
/// is audited. The deploy executor is faked, no host is contacted.
/// </summary>
public sealed class CertificateDeleteApiTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("CertificateDeleteApi");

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
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ICertificateDeploymentExecutor>();
                services.AddScoped<ICertificateDeploymentExecutor, NoopDeploymentExecutor>();
            });
        });
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Delete_removes_the_certificate_with_its_children()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("delete.admin", systemAdmin: true);
        var id = await CreateCertificateAsync(admin, seeded);

        Assert.True(await ChildCountAsync(id) > 0);

        var response = await SendAsync(admin, HttpMethod.Delete, $"/api/certificates/{id}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.GetAsync($"/api/certificates/{id}")).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.False(await db.Certificates.AnyAsync(x => x.Id == id));
        Assert.False(await db.CertificateVersions.AnyAsync(x => x.CertificateId == id));
        Assert.False(await db.CertificateKeys.AnyAsync(x => x.CertificateId == id));
        Assert.False(await db.CertificateDeployments.AnyAsync(x => x.CertificateId == id));
        Assert.False(await db.CertificateKeyExportTokens.AnyAsync(x => x.CertificateId == id));
        Assert.False(await db.AcmeOrders.AnyAsync(x => x.CertificateId == id));

        var target = await db.CertificateTargets
            .SingleAsync(x => x.Id == seeded.TargetId);
        Assert.Null(target.CertificateId);

        Assert.True(await db.AuditEvents.AnyAsync(x =>
            x.TargetType == "Certificate" && x.TargetId == id &&
            x.Action == "certificate.delete"));
    }

    [Fact]
    public async Task Delete_removes_the_manual_target_created_with_the_certificate()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("delete.target", systemAdmin: true);
        var host = $"manual-{seeded.Suffix}.example";

        var generated = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            "/api/certificates/generate", new
            {
                name = "Certificato target manuale",
                commonName = host,
                sans = new[] { host },
                keyAlgorithm = "RSA",
                keySize = 2048,
                validityDays = 30,
                host,
                port = 443,
                autoRenew = false
            }));
        var id = generated.GetProperty("id").GetInt32();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var target = await db.CertificateTargets.SingleAsync(x => x.Host == host);
            Assert.Equal(id, target.CertificateId);
            Assert.Equal("Manual", target.Source);
        }

        var response = await SendAsync(admin, HttpMethod.Delete, $"/api/certificates/{id}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.False(await db.CertificateTargets.AnyAsync(x => x.Host == host));
        }
    }

    [Fact]
    public async Task Delete_of_a_missing_certificate_is_not_found()
    {
        using var admin = await ClientForAsync("delete.missing", systemAdmin: true);

        var response = await SendAsync(admin, HttpMethod.Delete,
            "/api/certificates/999999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.Contains("Permissions-Policy"));
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
        Assert.True(response.Headers.Contains("X-Content-Type-Options"));
        Assert.True(response.Headers.Contains("X-Frame-Options"));
    }

    [Fact]
    public async Task Malformed_json_returns_a_problem_with_security_headers()
    {
        using var admin = await ClientForAsync("delete.badjson", systemAdmin: true);

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/generate")
        {
            Content = new StringContent("{", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var response = await admin.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json",
            response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("bad_request", text);
        Assert.True(response.Headers.Contains("Permissions-Policy"));
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
        Assert.True(response.Headers.Contains("X-Content-Type-Options"));
    }

    [Fact]
    public async Task Delete_from_a_non_system_admin_is_forbidden()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("delete.owner", systemAdmin: true);
        var id = await CreateCertificateAsync(admin, seeded);

        using var plain = await ClientForAsync("delete.plain");
        var response = await SendAsync(plain, HttpMethod.Delete, $"/api/certificates/{id}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.True(await db.Certificates.AnyAsync(x => x.Id == id));
    }

    /// <summary>
    /// Generates a certificate through the API and adds the children the delete
    /// must cascade: a deploy, an export token and an ACME order.
    /// </summary>
    private async Task<int> CreateCertificateAsync(HttpClient admin, SeededDelete seeded)
    {
        var generated = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            "/api/certificates/generate", new
            {
                name = "Certificato delete",
                commonName = "delete.example",
                sans = new[] { "delete.example" },
                keyAlgorithm = "RSA",
                keySize = 2048,
                validityDays = 30,
                host = $"delete-{seeded.Suffix}.example",
                port = 443,
                autoRenew = false
            }));
        var id = generated.GetProperty("id").GetInt32();

        var deployment = await SendAsync(admin, HttpMethod.Post,
            $"/api/certificates/{id}/deployments", new
            {
                kind = "HaproxyStorage",
                haproxyInstanceId = seeded.HaproxyInstanceId,
                storageName = "delete.pem"
            });
        Assert.Equal(HttpStatusCode.OK, deployment.StatusCode);

        var token = await SendAsync(admin, HttpMethod.Post,
            $"/api/certificates/{id}/private-key/export-token", new { });
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var account = new AcmeAccount
        {
            DirectoryUrl = "https://acme.example/directory",
            Email = "acme@example.com",
            EncryptedAccountKey = "encrypted",
            KeyVersion = 1
        };
        db.AcmeAccounts.Add(account);
        await db.SaveChangesAsync();

        db.AcmeOrders.Add(new AcmeOrder
        {
            CertificateId = id,
            AcmeAccountId = account.Id,
            DirectoryUrl = account.DirectoryUrl,
            Email = account.Email,
            Domains = "delete.example",
            Status = "Pending"
        });
        await db.SaveChangesAsync();

        return id;
    }

    private async Task<int> ChildCountAsync(int certificateId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        return await db.CertificateVersions.CountAsync(x => x.CertificateId == certificateId) +
               await db.CertificateKeys.CountAsync(x => x.CertificateId == certificateId) +
               await db.CertificateDeployments.CountAsync(x => x.CertificateId == certificateId) +
               await db.CertificateKeyExportTokens.CountAsync(x => x.CertificateId == certificateId);
    }

    private async Task<SeededDelete> SeedAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var provider = new Provider { Name = "Delete Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Delete Env " + suffix,
            Description = ""
        };
        db.Providers.Add(provider);
        db.EnvironmentDefinitions.Add(environment);
        await db.SaveChangesAsync();

        var providerEnvironment = new ProviderEnvironment
        {
            ProviderId = provider.Id,
            EnvironmentDefinitionId = environment.Id
        };
        db.ProviderEnvironments.Add(providerEnvironment);
        await db.SaveChangesAsync();

        var server = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "delete-srv-" + suffix,
            IpAddress = "203.0.113.10",
            Hostname = "delete-srv.example"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();

        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            Name = "haproxy-delete",
            BaseUrl = "http://127.0.0.1:5555",
            Transport = "Direct",
            ApiHost = "127.0.0.1",
            ApiPort = 5555,
            ApiVersion = "auto",
            MonitoringChoice = "Enabled",
            DiscoverySource = "Auto",
            DiscoveryStatus = "Ready"
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();

        var target = new CertificateTarget
        {
            Host = $"delete-{suffix}.example",
            Port = 443,
            Source = "ProxyRoute",
            MatchStatus = "Unknown",
            CheckStatus = "Unknown"
        };
        db.CertificateTargets.Add(target);
        await db.SaveChangesAsync();

        return new SeededDelete(suffix, instance.Id, target.Id);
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

    private sealed record SeededDelete(string Suffix, int HaproxyInstanceId, int TargetId);

    private sealed class NoopDeploymentExecutor(InfraOrgItDbContext db)
        : ICertificateDeploymentExecutor
    {
        public async Task<CertificateDeployment> ExecuteAsync(
            CertificateDeployment deployment,
            ClaimsPrincipal user,
            CancellationToken ct)
        {
            deployment.Status = "Ok";
            deployment.LastDeployedAt = DateTime.UtcNow;
            deployment.LastDeployedBy = user.Identity?.Name;
            await db.SaveChangesAsync(ct);
            return deployment;
        }

        /// <summary>Records the call so a test can assert the removal happened.</summary>
        public List<(int InstanceId, string StorageName)> Removals { get; } = [];

        public Task RemoveFromStorageAsync(
            int haproxyInstanceId,
            string storageName,
            ClaimsPrincipal user,
            CancellationToken ct)
        {
            Removals.Add((haproxyInstanceId, storageName));
            return Task.CompletedTask;
        }
    }
}
