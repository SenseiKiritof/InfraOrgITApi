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
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// ACME order lifecycle over a migrated MySQL database. The provider is faked
/// and the certificate is generated locally, so no ACME directory is contacted.
/// </summary>
public sealed class AcmeOrderApiTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;
    private readonly FakeAcmeProvider _provider = new();
    private readonly FakeChallengePublisher _publisher = new();

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("AcmeOrderApiTests");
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
            builder.UseSetting("Certificates:KeyEncryptionKeys:1", TestKey);
            builder.UseSetting("Certificates:KeyRetentionDays", "30");
            builder.UseSetting("Certificates:Acme:DirectoryUrl",
                "https://acme.example/directory");
            builder.UseSetting("Certificates:Acme:Email", "admin@example.com");
            builder.UseSetting("Certificates:Acme:Publisher", "Manual");
            builder.UseSetting("Certificates:Acme:AutoValidate", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAcmeProvider>();
                services.AddSingleton<IAcmeProvider>(_provider);
                services.RemoveAll<IAcmeChallengePublisher>();
                services.AddSingleton<IAcmeChallengePublisher>(_publisher);
            });
        });
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Create_order_persists_the_certificate_the_order_and_the_challenge()
    {
        using var client = await ClientForAsync(_factory, "acme.admin", systemAdmin: true);

        var body = await ReadAsync(await CreateOrderAsync(client));

        Assert.Equal("Pending", body.GetProperty("status").GetString());
        Assert.Equal("host.example", body.GetProperty("domains").GetString());
        var challenges = body.GetProperty("challenges").EnumerateArray().ToList();
        Assert.Single(challenges);
        Assert.Equal("_acme-challenge.host.example",
            challenges[0].GetProperty("txtRecordName").GetString());
        Assert.Equal("txt-1", challenges[0].GetProperty("txtRecordValue").GetString());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var certificate = await db.Certificates.SingleAsync(
            x => x.Id == body.GetProperty("certificateId").GetInt32());
        Assert.Equal("Acme", certificate.Source);
        Assert.Equal(1, await db.AcmeOrders.CountAsync());
        Assert.Equal(1, await db.AcmeChallenges.CountAsync());
    }

    [Fact]
    public async Task Validate_issues_the_certificate_and_stores_an_encrypted_key()
    {
        using var client = await ClientForAsync(_factory, "acme.issuer", systemAdmin: true);
        var created = await ReadAsync(await CreateOrderAsync(client));
        var orderId = created.GetProperty("id").GetInt32();
        var certificateId = created.GetProperty("certificateId").GetInt32();

        var body = await ReadAsync(await SendAsync(client, HttpMethod.Post,
            $"/api/certificates/acme/orders/{orderId}/validate"));

        Assert.Equal("Completed", body.GetProperty("status").GetString());
        Assert.Equal(1, _publisher.Cleanups);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.Equal(1, await db.CertificateVersions.CountAsync(x =>
            x.CertificateId == certificateId));
        Assert.Equal(1, await db.CertificateKeys.CountAsync(x =>
            x.CertificateId == certificateId));

        var certificate = await db.Certificates.SingleAsync(x => x.Id == certificateId);
        Assert.True(certificate.HasPrivateKey);
        Assert.Equal("Acme", certificate.Source);
        Assert.Equal(_provider.Thumbprint, certificate.Thumbprint);

        var stored = await db.CertificateKeys.SingleAsync(x => x.CertificateId == certificateId);
        Assert.DoesNotContain("PRIVATE KEY", stored.Ciphertext);
        Assert.NotEmpty(stored.Ciphertext);
        Assert.Equal(1, stored.KeyVersion);

        var order = await db.AcmeOrders.SingleAsync(x => x.Id == orderId);
        Assert.Null(order.EncryptedPrivateKey);
        Assert.Equal(0, order.PrivateKeyKeyVersion);
    }

    [Fact]
    public async Task List_returns_the_orders()
    {
        using var client = await ClientForAsync(_factory, "acme.reader", systemAdmin: true);
        var created = await ReadAsync(await CreateOrderAsync(client));

        var body = await ReadAsync(await client.GetAsync("/api/certificates/acme/orders"));

        var orders = body.EnumerateArray().ToList();
        Assert.Single(orders);
        Assert.Equal(created.GetProperty("id").GetInt32(),
            orders[0].GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Create_and_validate_are_forbidden_for_a_non_system_admin()
    {
        using var admin = await ClientForAsync(_factory, "acme.owner", systemAdmin: true);
        var orderId = (await ReadAsync(await CreateOrderAsync(admin)))
            .GetProperty("id").GetInt32();

        using var client = await ClientForAsync(_factory, "acme.plain");

        var create = await CreateOrderAsync(client);
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);

        var validate = await SendAsync(client, HttpMethod.Post,
            $"/api/certificates/acme/orders/{orderId}/validate");
        Assert.Equal(HttpStatusCode.Forbidden, validate.StatusCode);

        var list = await client.GetAsync("/api/certificates/acme/orders");
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
    }

    [Fact]
    public async Task Cancel_marks_a_pending_order_as_cancelled()
    {
        using var client = await ClientForAsync(_factory, "acme.canceller", systemAdmin: true);
        await CreateOrderAsync(client);
        var second = await ReadAsync(await CreateOrderAsync(client));
        var orderId = second.GetProperty("id").GetInt32();

        var body = await ReadAsync(await SendAsync(client, HttpMethod.Post,
            $"/api/certificates/acme/orders/{orderId}/cancel"));

        Assert.Equal("Cancelled", body.GetProperty("status").GetString());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.Equal("Cancelled",
            (await db.AcmeOrders.SingleAsync(x => x.Id == orderId)).Status);
    }

    [Fact]
    public async Task Create_with_a_non_https_directory_is_unprocessable()
    {
        using var client = await ClientForAsync(_factory, "acme.insecure", systemAdmin: true);

        var response = await SendAsync(client, HttpMethod.Post,
            "/api/certificates/acme/orders",
            new
            {
                domains = new[] { "host.example" },
                directoryUrl = "http://acme.example/directory",
                email = "admin@example.com",
                challengeType = "Dns01"
            });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, _provider.CreateOrderCalls);
    }

    [Fact]
    public async Task Create_for_a_non_acme_certificate_is_unprocessable()
    {
        using var client = await ClientForAsync(_factory, "acme.foreign", systemAdmin: true);
        int certificateId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var certificate = new Certificate
            {
                Name = "imported.example",
                Source = "Imported",
                Status = "Valid"
            };
            db.Certificates.Add(certificate);
            await db.SaveChangesAsync();
            certificateId = certificate.Id;
        }

        var response = await SendAsync(client, HttpMethod.Post,
            "/api/certificates/acme/orders",
            new
            {
                certificateId,
                domains = new[] { "host.example" },
                directoryUrl = "https://acme.example/directory",
                email = "admin@example.com",
                challengeType = "Dns01"
            });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, _provider.CreateOrderCalls);
    }

    private static Task<HttpResponseMessage> CreateOrderAsync(HttpClient client) =>
        SendAsync(client, HttpMethod.Post, "/api/certificates/acme/orders",
            new
            {
                domains = new[] { "host.example" },
                directoryUrl = "https://acme.example/directory",
                email = "admin@example.com",
                challengeType = "Dns01",
                autoRenew = true
            });

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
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

    private sealed class FakeAcmeProvider : IAcmeProvider
    {
        private readonly string _certificatePem;
        private readonly string _keyPem;

        public FakeAcmeProvider()
        {
            (_certificatePem, _keyPem) = CreateCertificate();
            using var certificate = X509Certificate2.CreateFromPem(_certificatePem);
            Thumbprint = CertificateProbe.ThumbprintOf(certificate);
        }

        public string Thumbprint { get; }

        public int CreateOrderCalls { get; private set; }

        public Task<string> EnsureAccountAsync(
            string directoryUrl,
            string email,
            string? existingAccountKeyPem,
            CancellationToken ct) =>
            Task.FromResult(existingAccountKeyPem ?? _keyPem);

        public Task<AcmeOrderCreated> CreateOrderAsync(
            string directoryUrl,
            string accountKeyPem,
            IReadOnlyList<string> domains,
            CancellationToken ct)
        {
            Assert.NotEmpty(accountKeyPem);
            CreateOrderCalls++;
            return Task.FromResult(new AcmeOrderCreated(
                "https://acme.example/order/1",
                _keyPem,
                "RSA",
                [
                    new AcmeChallengeInfo("host.example", "Dns01", "token-1", "key-1",
                        "_acme-challenge.host.example", "txt-1")
                ]));
        }

        public Task<AcmeIssuedCertificate> ValidateAndIssueAsync(
            string directoryUrl,
            string accountKeyPem,
            string orderUrl,
            string privateKeyPem,
            IReadOnlyList<string> domains,
            CancellationToken ct)
        {
            using var certificate = X509Certificate2.CreateFromPem(_certificatePem);
            return Task.FromResult(new AcmeIssuedCertificate(
                _certificatePem,
                privateKeyPem,
                certificate.Subject,
                certificate.Issuer,
                certificate.SerialNumber,
                Thumbprint,
                CertificateProbe.DnsNames(certificate) ?? "host.example",
                CertificateProbe.KeyAlgorithmOf(certificate),
                certificate.NotBefore.ToUniversalTime(),
                certificate.NotAfter.ToUniversalTime()));
        }

        private static (string CertificatePem, string KeyPem) CreateCertificate()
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

    private sealed class FakeChallengePublisher : IAcmeChallengePublisher
    {
        public int Publishes { get; private set; }

        public int Cleanups { get; private set; }

        public Task PublishAsync(AcmeChallenge challenge, CancellationToken ct)
        {
            Publishes++;
            return Task.CompletedTask;
        }

        public Task CleanupAsync(AcmeChallenge challenge, CancellationToken ct)
        {
            Cleanups++;
            return Task.CompletedTask;
        }
    }
}
