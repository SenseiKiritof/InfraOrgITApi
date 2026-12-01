using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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

public sealed class CertificateInventoryTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;
    private readonly FakeProbe _probe = new();

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("CertificateInventoryTests");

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
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ICertificateProbe>();
                services.AddSingleton<ICertificateProbe>(_probe);
            });
        });
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Inventory_sync_builds_hosts_from_proxy_routes_and_application_environments()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedSourcesAsync(suffix);

        using var scope = _factory.Services.CreateScope();
        var inventory = scope.ServiceProvider
            .GetRequiredService<CertificateInventoryService>();
        var active = await inventory.SyncAsync(CancellationToken.None);
        Assert.True(active >= 2);

        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var proxyTarget = await db.CertificateTargets.AsNoTracking()
            .SingleAsync(x => x.Host == $"proxy-{suffix}.example");
        Assert.Equal(8443, proxyTarget.Port);
        Assert.Equal("ProxyRoute", proxyTarget.Source);
        Assert.Equal($"Cert Provider {suffix} / Cert Env {suffix}",
            proxyTarget.EnvironmentLabel);
        Assert.Equal(seeded.SourceServerId, proxyTarget.SourceServerId);
        Assert.Equal(seeded.ProviderEnvironmentId, proxyTarget.ProviderEnvironmentId);
        Assert.NotNull(proxyTarget.ProxyRouteId);
        Assert.True(proxyTarget.IsActive);
        Assert.Equal("Unknown", proxyTarget.CheckStatus);

        var appTarget = await db.CertificateTargets.AsNoTracking()
            .SingleAsync(x => x.Host == $"app-{suffix}.example");
        Assert.Equal(443, appTarget.Port);
        Assert.Equal("ApplicationEnvironment", appTarget.Source);
        Assert.Equal($"Cert Env {suffix}", appTarget.EnvironmentLabel);
        Assert.Null(appTarget.SourceServerId);
        Assert.NotNull(appTarget.ApplicationEnvironmentId);

        // The plain HTTP origin is not a TLS target.
        Assert.False(await db.CertificateTargets.AsNoTracking()
            .AnyAsync(x => x.Host == $"plain-{suffix}.example"));
    }

    [Fact]
    public async Task Refresh_runner_upserts_the_served_certificate_and_version()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await SeedSourcesAsync(suffix);

        using var scope = _factory.Services.CreateScope();
        var runner = scope.ServiceProvider
            .GetRequiredService<CertificateRefreshRunner>();
        await runner.RunAsync(CancellationToken.None);

        var host = $"proxy-{suffix}.example";
        Assert.Contains($"{host}:8443", _probe.Probed);

        using var check = _factory.Services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var target = await db.CertificateTargets
            .SingleAsync(x => x.Host == host && x.Port == 8443);

        Assert.NotNull(target.LastCheckedAt);
        Assert.Equal("Ok", target.CheckStatus);
        Assert.Equal("Unmanaged", target.MatchStatus);
        Assert.Null(target.LastError);
        Assert.NotNull(target.ServedCertificateId);
        Assert.NotNull(target.ServedPem);
        Assert.NotNull(target.ServedNotAfter);
        Assert.True(target.LastSeenAt is not null);

        var certificate = await db.Certificates
            .SingleAsync(x => x.Id == target.ServedCertificateId!.Value);
        Assert.Equal("Discovered", certificate.Source);
        Assert.Equal("Valid", certificate.Status);
        Assert.Equal(host, certificate.Name);
        Assert.Contains(host, certificate.SubjectAlternativeNames);
        Assert.Equal(64, certificate.Thumbprint.Length);

        var version = await db.CertificateVersions
            .SingleAsync(x => x.CertificateId == certificate.Id);
        Assert.Equal(certificate.Thumbprint, version.Thumbprint);
        Assert.Contains("BEGIN CERTIFICATE", version.Pem);
        Assert.Equal("Discovered", version.Source);
    }

    private async Task<SeededSources> SeedSourcesAsync(string suffix)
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
            VirtualHost = $"Proxy-{suffix}.Example.",
            ListenPort = 8443
        });

        var application = new Application
        {
            Name = "Cert App " + suffix,
            Description = "",
            BasePath = "/cert",
            ListeningOnPort = 8080
        };
        var plainApplication = new Application
        {
            Name = "Cert Plain " + suffix,
            Description = "",
            BasePath = "/cert-plain",
            ListeningOnPort = 8081
        };
        db.Applications.AddRange(application, plainApplication);
        await db.SaveChangesAsync();

        db.ApplicationEnvironments.Add(new ApplicationEnvironment
        {
            ApplicationId = application.Id,
            EnvironmentDefinitionId = environment.Id,
            Hostname = $"https://App-{suffix}.Example"
        });
        db.ApplicationEnvironments.Add(new ApplicationEnvironment
        {
            ApplicationId = plainApplication.Id,
            EnvironmentDefinitionId = environment.Id,
            Hostname = $"http://plain-{suffix}.example"
        });
        await db.SaveChangesAsync();

        return new SeededSources(providerEnvironment.Id, source.Id);
    }

    private sealed record SeededSources(int ProviderEnvironmentId, int SourceServerId);

    /// <summary>Self-signed certificate valid for the probed host; no network.</summary>
    private sealed class FakeProbe : ICertificateProbe
    {
        public List<string> Probed { get; } = [];

        public Task<CertificateProbeResult> ProbeAsync(
            CertificateTarget target, CancellationToken ct)
        {
            Probed.Add($"{target.Host}:{target.Port}");

            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                new X500DistinguishedName("CN=" + target.Host),
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(target.Host);
            request.CertificateExtensions.Add(san.Build());

            using var certificate = request.CreateSelfSigned(
                DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(90));
            return Task.FromResult(
                CertificateProbe.Describe(certificate, [], true, target.Host));
        }
    }
}
