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
/// Certificate API over a migrated MySQL database; the TLS probe is off and the
/// certificate material is generated locally.
/// </summary>
public sealed class CertificateApiTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("CertificateApiTests");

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
        });
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Overview_list_and_detail_are_readable()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedAsync(suffix);
        using var client = await ClientForAsync("cert.reader");

        var overview = await GetJsonAsync(client, "/api/certificates/overview");
        Assert.True(overview.GetProperty("totals").GetProperty("targets").GetInt32() >= 2);
        var targets = overview.GetProperty("targets");
        Assert.Equal("Ok", targets[0].GetProperty("checkStatus").GetString());
        Assert.Equal(seeded.TargetId, targets[0].GetProperty("id").GetInt32());

        var list = await GetJsonAsync(client,
            $"/api/certificates?search={Uri.EscapeDataString("Certificato " + suffix)}");
        var item = Assert.Single(list.EnumerateArray().ToList());
        Assert.Equal(seeded.CertificateId, item.GetProperty("id").GetInt32());
        Assert.Equal(1, item.GetProperty("targetCount").GetInt32());

        var detail = await GetJsonAsync(client, $"/api/certificates/{seeded.CertificateId}");
        Assert.Equal("Certificato " + suffix, detail.GetProperty("name").GetString());
        Assert.False(detail.GetProperty("hasPrivateKey").GetBoolean());
        Assert.True(detail.GetProperty("targets").GetArrayLength() >= 1);
        Assert.True(detail.GetProperty("versions").GetArrayLength() >= 1);

        var missing = await client.GetAsync("/api/certificates/999999");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Import_multipart_creates_imported_certificate_and_links_target()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await SeedAsync(suffix);
        using var client = await ClientForAsync("cert.admin", systemAdmin: true);

        using var certificate = CreateSelfSigned($"imported-{suffix}.example");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Importato " + suffix), "name");
        form.Add(new StringContent($"imported-{suffix}.example"), "host");
        form.Add(new StringContent("443"), "port");
        form.Add(new StringContent("Team " + suffix), "owner");
        form.Add(new StringContent(certificate.Pem), "pem");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/import") { Content = form };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var response = await client.SendAsync(request);

        var body = await ReadAsync(response);
        Assert.Equal("Imported", body.GetProperty("source").GetString());
        Assert.Equal("Team " + suffix, body.GetProperty("owner").GetString());
        var id = body.GetProperty("id").GetInt32();
        var linked = body.GetProperty("targets").EnumerateArray().ToList();
        Assert.Contains(linked, x => x.GetProperty("host").GetString() ==
            $"imported-{suffix}.example" &&
            x.GetProperty("certificateId").GetInt32() == id);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.True(await db.CertificateVersions
            .AnyAsync(x => x.CertificateId == id));
    }

    [Fact]
    public async Task Import_with_more_than_two_files_is_rejected()
    {
        using var client = await ClientForAsync("cert.import.files", systemAdmin: true);
        using var certificate = CreateSelfSigned("limit-files.example");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Limite file"), "name");
        for (var index = 0; index < 3; index++)
            form.Add(
                new ByteArrayContent(Encoding.UTF8.GetBytes(certificate.Pem)),
                $"file{index}",
                $"file{index}.pem");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/import") { Content = form };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Import_with_an_oversized_pem_is_rejected()
    {
        using var client = await ClientForAsync("cert.import.size", systemAdmin: true);
        using var certificate = CreateSelfSigned("limit-size.example");
        var padded = certificate.Pem + new string('A', 140 * 1024);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Limite dimensione"), "name");
        form.Add(new StringContent(padded), "pem");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/import") { Content = form };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Import_with_a_scripted_name_is_rejected()
    {
        using var client = await ClientForAsync("cert.import.xss", systemAdmin: true);
        using var certificate = CreateSelfSigned("xss-name.example");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("<img src=x onerror=window.__xss=1>"), "name");
        form.Add(new StringContent(certificate.Pem), "pem");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/import") { Content = form };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Adopt_target_with_served_certificate_sets_managed()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedAsync(suffix);
        using var client = await ClientForAsync("cert.adopter", systemAdmin: true);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/certificates/targets/{seeded.ServedTargetId}/adopt")
        {
            Content = JsonContent.Create(new { owner = "Team " + suffix })
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var body = await ReadAsync(await client.SendAsync(request));

        Assert.Equal("Managed", body.GetProperty("matchStatus").GetString());
        Assert.Equal(seeded.ServedCertificateId,
            body.GetProperty("certificateId").GetInt32());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var adopted = await db.Certificates.SingleAsync(x =>
            x.Id == seeded.ServedCertificateId);
        Assert.Equal("Imported", adopted.Source);
        Assert.Equal("Team " + suffix, adopted.Owner);
    }

    [Fact]
    public async Task Import_from_a_non_system_admin_is_forbidden()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await SeedAsync(suffix);
        using var client = await ClientForAsync("cert.plain");

        using var certificate = CreateSelfSigned($"denied-{suffix}.example");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(certificate.Pem), "pem");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/import") { Content = form };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Inspect_returns_suggested_host_and_does_not_persist()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var client = await ClientForAsync("cert.inspect", systemAdmin: true);
        using var certificate = CreateSelfSigned($"inspect-{suffix}.example");
        var thumbprint = CertificateProbe.ThumbprintOf(certificate.Certificate);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(certificate.Pem), "pem");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/inspect") { Content = form };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var body = await ReadAsync(await client.SendAsync(request));

        Assert.Equal($"inspect-{suffix}.example",
            body.GetProperty("suggestedHost").GetString());
        Assert.Contains($"inspect-{suffix}.example",
            body.GetProperty("subject").GetString());
        Assert.False(body.GetProperty("hasPrivateKey").GetBoolean());
        Assert.False(body.GetProperty("privateKeyMatches").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(
            body.GetProperty("thumbprint").GetString()));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.False(await db.Certificates.AnyAsync(x => x.Thumbprint == thumbprint));
    }

    [Fact]
    public async Task Inspect_validates_private_key_match()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var client = await ClientForAsync("cert.inspect.key", systemAdmin: true);
        using var certificate = CreateSelfSigned($"match-{suffix}.example");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(certificate.Pem), "pem");
        form.Add(new StringContent(
            CertificateKeyMaterial.ExportPrivateKeyPem(certificate.Certificate)),
            "privateKey");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/inspect") { Content = form };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var body = await ReadAsync(await client.SendAsync(request));

        Assert.True(body.GetProperty("hasPrivateKey").GetBoolean());
        Assert.True(body.GetProperty("privateKeyMatches").GetBoolean());

        using var other = CreateSelfSigned($"other-{suffix}.example");
        using var mismatchForm = new MultipartFormDataContent();
        mismatchForm.Add(new StringContent(certificate.Pem), "pem");
        mismatchForm.Add(new StringContent(
            CertificateKeyMaterial.ExportPrivateKeyPem(other.Certificate)),
            "privateKey");

        using var mismatchRequest = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/inspect") { Content = mismatchForm };
        mismatchRequest.Headers.Add("X-CSRF-Token", "csrf");
        mismatchRequest.Headers.Add("Origin", "http://localhost:3000");
        var mismatch = await ReadAsync(await client.SendAsync(mismatchRequest));

        Assert.False(mismatch.GetProperty("privateKeyMatches").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null,
            mismatch.GetProperty("privateKeyError").ValueKind);
    }

    [Fact]
    public async Task Inspect_from_a_non_system_admin_is_forbidden()
    {
        using var client = await ClientForAsync("cert.inspect.plain");
        using var certificate = CreateSelfSigned("inspect-denied.example");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(certificate.Pem), "pem");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/certificates/inspect") { Content = form };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Download_returns_the_public_pem_only()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedAsync(suffix);
        using var client = await ClientForAsync("cert.downloader");

        var response = await client.GetAsync(
            $"/api/certificates/{seeded.CertificateId}/download");
        Assert.True(response.IsSuccessStatusCode,
            await response.Content.ReadAsStringAsync());
        Assert.Equal("application/x-pem-file",
            response.Content.Headers.ContentType?.MediaType);

        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("-----BEGIN CERTIFICATE-----", text);
        Assert.DoesNotContain("PRIVATE KEY", text);
    }

    private async Task<Seeded> SeedAsync(string suffix)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var provider = new Provider { Name = "Cert Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Cert Env " + suffix,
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

        var source = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "cert-src-" + suffix,
            IpAddress = "203.0.113.10",
            Hostname = "cert-src.local"
        };
        var destination = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "cert-dst-" + suffix,
            IpAddress = "203.0.113.11",
            Hostname = "cert-dst.local"
        };
        db.Servers.AddRange(source, destination);
        await db.SaveChangesAsync();

        var connection = new ProxyConnection
        {
            SourceServerId = source.Id,
            TargetServerId = destination.Id,
            Direction = "Outgoing"
        };
        db.ProxyConnections.Add(connection);
        await db.SaveChangesAsync();

        db.ProxyRoutes.Add(new ProxyRoute
        {
            ProxyConnectionId = connection.Id,
            Route = "/cert-" + suffix,
            VirtualHost = $"proxy-{suffix}.example",
            ListenPort = 443
        });
        await db.SaveChangesAsync();

        using var certificate = CreateSelfSigned($"managed-{suffix}.example");
        var managed = new Certificate
        {
            Name = "Certificato " + suffix,
            Source = "Imported",
            Status = "Valid",
            Subject = certificate.Certificate.Subject,
            Issuer = certificate.Certificate.Issuer,
            SerialNumber = certificate.Certificate.SerialNumber,
            Thumbprint = CertificateProbe.ThumbprintOf(certificate.Certificate),
            NotBefore = certificate.Certificate.NotBefore.ToUniversalTime(),
            NotAfter = certificate.Certificate.NotAfter.ToUniversalTime(),
            SubjectAlternativeNames = $"managed-{suffix}.example",
            KeyAlgorithm = "RSA",
            RenewalDays = 30,
            EnvironmentLabel = "Cert Env " + suffix
        };
        db.Certificates.Add(managed);
        await db.SaveChangesAsync();

        db.CertificateVersions.Add(new CertificateVersion
        {
            CertificateId = managed.Id,
            Pem = certificate.Pem,
            Thumbprint = managed.Thumbprint,
            NotBefore = managed.NotBefore,
            NotAfter = managed.NotAfter,
            Issuer = managed.Issuer,
            Subject = managed.Subject,
            Source = "Imported"
        });
        await db.SaveChangesAsync();

        using var servedCertificate = CreateSelfSigned($"served-{suffix}.example");
        var observed = new Certificate
        {
            Name = "Osservato " + suffix,
            Source = "Discovered",
            Status = "Valid",
            Subject = servedCertificate.Certificate.Subject,
            Issuer = servedCertificate.Certificate.Issuer,
            SerialNumber = servedCertificate.Certificate.SerialNumber,
            Thumbprint = CertificateProbe.ThumbprintOf(servedCertificate.Certificate),
            NotBefore = servedCertificate.Certificate.NotBefore.ToUniversalTime(),
            NotAfter = servedCertificate.Certificate.NotAfter.ToUniversalTime(),
            SubjectAlternativeNames = $"served-{suffix}.example",
            KeyAlgorithm = "RSA"
        };
        db.Certificates.Add(observed);
        await db.SaveChangesAsync();

        var now = DateTime.UtcNow;
        var target = new CertificateTarget
        {
            Host = $"managed-{suffix}.example",
            Port = 443,
            Source = "ProxyRoute",
            CertificateId = managed.Id,
            ServedCertificateId = managed.Id,
            MatchStatus = "Managed",
            CheckStatus = "Ok",
            LastCheckedAt = now,
            ServedNotAfter = managed.NotAfter
        };
        var servedTarget = new CertificateTarget
        {
            Host = $"served-{suffix}.example",
            Port = 443,
            Source = "ApplicationEnvironment",
            ServedCertificateId = observed.Id,
            ServedPem = servedCertificate.Pem,
            MatchStatus = "Unmanaged",
            CheckStatus = "Ok",
            LastCheckedAt = now,
            ServedNotAfter = observed.NotAfter
        };
        db.CertificateTargets.AddRange(target, servedTarget);
        await db.SaveChangesAsync();

        return new Seeded(managed.Id, target.Id, servedTarget.Id, observed.Id);
    }

    private async Task<HttpClient> ClientForAsync(
        string username,
        bool systemAdmin = false)
    {
        using var scope = _factory.Services.CreateScope();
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

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");
        return client;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        return await ReadAsync(response);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonSerializer.Deserialize<JsonElement>(text,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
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
        return new SelfSigned(certificate.ExportCertificatePem(), certificate);
    }

    private sealed record Seeded(
        int CertificateId,
        int TargetId,
        int ServedTargetId,
        int ServedCertificateId);

    private sealed record SelfSigned(string Pem, X509Certificate2 Certificate)
        : IDisposable
    {
        public void Dispose() => Certificate.Dispose();
    }
}
