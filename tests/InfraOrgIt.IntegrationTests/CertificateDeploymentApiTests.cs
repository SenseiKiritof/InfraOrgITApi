using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
/// Certificate deploy over a migrated MySQL database. The executor is faked so
/// no HAProxy instance is contacted; every host is a documentation name.
/// </summary>
public sealed class CertificateDeploymentApiTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("CertificateDeployApi");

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
                services.AddScoped<ICertificateDeploymentExecutor, FakeDeploymentExecutor>();
            });
        });
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Create_deployment_lists_it_on_the_certificate_detail()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("deploy.admin", systemAdmin: true);

        var created = await CreateDeploymentAsync(admin, seeded.CertificateId,
            seeded.HaproxyInstanceId);

        var body = await ReadAsync(created);
        Assert.Equal("HaproxyStorage", body.GetProperty("kind").GetString());
        Assert.Equal("haproxy-test.pem",
            body.GetProperty("storageName").GetString());
        Assert.Equal("haproxy-test", body.GetProperty("target").GetString());
        Assert.Equal("Pending", body.GetProperty("status").GetString());

        var detail = await ReadAsync(
            await admin.GetAsync($"/api/certificates/{seeded.CertificateId}"));
        var deployments = detail.GetProperty("deployments").EnumerateArray().ToList();
        Assert.Single(deployments);
        Assert.Equal(body.GetProperty("id").GetInt32(),
            deployments[0].GetProperty("id").GetInt32());
        Assert.Equal("haproxy-test.pem",
            deployments[0].GetProperty("storageName").GetString());
    }

    [Theory]
    [InlineData("../../evil")]
    [InlineData("/etc/passwd")]
    [InlineData(".hidden")]
    public async Task Storage_name_with_a_path_is_rejected(string storageName)
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync(
            "deploy.storage." + Guid.NewGuid().ToString("N")[..8], systemAdmin: true);

        var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/certificates/{seeded.CertificateId}/deployments", new
            {
                kind = "HaproxyStorage",
                haproxyInstanceId = seeded.HaproxyInstanceId,
                storageName
            });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Plain_storage_name_is_kept_as_is()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("deploy.storage.ok", systemAdmin: true);

        var body = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            $"/api/certificates/{seeded.CertificateId}/deployments", new
            {
                kind = "HaproxyStorage",
                haproxyInstanceId = seeded.HaproxyInstanceId,
                storageName = "ok.pem"
            }));

        Assert.Equal("ok.pem", body.GetProperty("storageName").GetString());
    }

    [Fact]
    public async Task Storage_name_falls_back_to_a_safe_file_name_for_a_traversal_name()
    {
        var seeded = await SeedAsync("..");
        using var admin = await ClientForAsync("deploy.traversal", systemAdmin: true);

        var body = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            $"/api/certificates/{seeded.CertificateId}/deployments", new
            {
                kind = "HaproxyStorage",
                haproxyInstanceId = seeded.HaproxyInstanceId
            }));

        Assert.Equal("certificate", body.GetProperty("storageName").GetString());
    }

    [Fact]
    public async Task Deploy_is_allowed_for_a_server_admin_of_the_environment()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("deploy.owner", systemAdmin: true);
        using var deployer = await ClientForAsync("deploy.manager");

        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "deploy.manager", "ServerAdmin", deployer);

        var deploymentId = (await ReadAsync(await CreateDeploymentAsync(
            admin, seeded.CertificateId, seeded.HaproxyInstanceId)))
            .GetProperty("id").GetInt32();

        var response = await SendAsync(deployer, HttpMethod.Post,
            $"/api/certificates/{seeded.CertificateId}/deployments/{deploymentId}/deploy");

        var body = await ReadAsync(response);
        Assert.Equal("Ok", body.GetProperty("status").GetString());
        Assert.Equal("deploy.manager",
            body.GetProperty("lastDeployedBy").GetString());
        Assert.NotEqual(JsonValueKind.Null,
            body.GetProperty("lastDeployedAt").ValueKind);
    }

    [Fact]
    public async Task Deploy_without_the_server_admin_role_is_forbidden()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("deploy.owner2", systemAdmin: true);
        using var plain = await ClientForAsync("deploy.plain");

        var deploymentId = (await ReadAsync(await CreateDeploymentAsync(
            admin, seeded.CertificateId, seeded.HaproxyInstanceId)))
            .GetProperty("id").GetInt32();

        var response = await SendAsync(plain, HttpMethod.Post,
            $"/api/certificates/{seeded.CertificateId}/deployments/{deploymentId}/deploy");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Delete_removes_the_deployment_from_the_detail()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("deploy.remover", systemAdmin: true);

        var deploymentId = (await ReadAsync(await CreateDeploymentAsync(
            admin, seeded.CertificateId, seeded.HaproxyInstanceId)))
            .GetProperty("id").GetInt32();

        var deleted = await SendAsync(admin, HttpMethod.Delete,
            $"/api/certificates/{seeded.CertificateId}/deployments/{deploymentId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var detail = await ReadAsync(
            await admin.GetAsync($"/api/certificates/{seeded.CertificateId}"));
        Assert.Empty(detail.GetProperty("deployments").EnumerateArray());
    }

    private async Task<SeededDeployment> SeedAsync(
        string certificateName = "Certificato host.example")
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var provider = new Provider { Name = "Deploy Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Deploy Env " + suffix,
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
            Name = "deploy-srv-" + suffix,
            IpAddress = "203.0.113.10",
            Hostname = "host.example"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();

        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            Name = "haproxy-test",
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

        var (pem, notBefore, notAfter, thumbprint) = CreateCertificate();
        var now = DateTime.UtcNow;
        var certificate = new Certificate
        {
            Name = certificateName,
            Source = "Imported",
            Status = CertificateProbe.CertificateStatus(notAfter, now, 30),
            Subject = "CN=host.example",
            Issuer = "CN=host.example",
            SerialNumber = "01",
            Thumbprint = thumbprint,
            NotBefore = notBefore,
            NotAfter = notAfter,
            SubjectAlternativeNames = "host.example",
            KeyAlgorithm = "RSA",
            HasPrivateKey = false
        };
        db.Certificates.Add(certificate);
        await db.SaveChangesAsync();

        db.CertificateVersions.Add(new CertificateVersion
        {
            CertificateId = certificate.Id,
            Pem = pem,
            Thumbprint = thumbprint,
            NotBefore = notBefore,
            NotAfter = notAfter,
            Issuer = certificate.Issuer,
            Subject = certificate.Subject,
            Source = certificate.Source
        });
        await db.SaveChangesAsync();

        return new SeededDeployment(
            certificate.Id, instance.Id, providerEnvironment.Id, server.Id);
    }

    private async Task AssignEnvironmentRoleAsync(
        HttpClient admin, int environmentId, string username, string role,
        HttpClient? targetClient = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var user = await db.Users.SingleAsync(x => x.Username == username);
        var group = new Group { Name = "Gruppo " + Guid.NewGuid().ToString("N")[..8] };
        db.Groups.Add(group);
        await db.SaveChangesAsync();

        db.GroupUsers.Add(new GroupUser { GroupsId = group.Id, UsersId = user.Id });
        var dbRole = await db.Roles.SingleAsync(x => x.Name == role);
        await db.SaveChangesAsync();

        var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/provider-environments/{environmentId}/group-roles",
            new { groupId = group.Id, roleId = dbRole.Id });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        if (targetClient is not null)
            await RefreshSessionAsync(targetClient, username);
    }

    private async Task RefreshSessionAsync(HttpClient client, string username)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var roles = await db.Users.Where(x => x.Username == username)
            .SelectMany(x => x.Roles.Select(role => role.Name))
            .ToListAsync();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf", roles));
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");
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

    private static Task<HttpResponseMessage> CreateDeploymentAsync(
        HttpClient client, int certificateId, int haproxyInstanceId) =>
        SendAsync(client, HttpMethod.Post,
            $"/api/certificates/{certificateId}/deployments", new
            {
                kind = "HaproxyStorage",
                haproxyInstanceId,
                storageName = "haproxy-test.pem"
            });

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

    private static (string Pem, DateTime NotBefore, DateTime NotAfter, string Thumbprint)
        CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=host.example", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("host.example");
        request.CertificateExtensions.Add(san.Build());

        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (certificate.ExportCertificatePem(),
            certificate.NotBefore.ToUniversalTime(),
            certificate.NotAfter.ToUniversalTime(),
            CertificateProbe.ThumbprintOf(certificate));
    }

    private sealed record SeededDeployment(
        int CertificateId,
        int HaproxyInstanceId,
        int ProviderEnvironmentId,
        int ServerId);

    /// <summary>
    /// Stands in for the HAProxy upload: marks the deploy as successful on the
    /// tracked entity instead of contacting a Data Plane API.
    /// </summary>
    private sealed class FakeDeploymentExecutor(InfraOrgItDbContext db)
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

        public Task RemoveFromStorageAsync(
            int haproxyInstanceId,
            string storageName,
            ClaimsPrincipal user,
            CancellationToken ct) => Task.CompletedTask;
    }
}
