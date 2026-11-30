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

/// <summary>
/// Automatic ACME renewal over a migrated MySQL database. The provider is
/// faked, so no ACME directory is contacted.
/// </summary>
public sealed class AcmeRenewalTests
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    [Fact]
    public async Task Renewal_creates_one_pending_order_and_skips_while_it_is_pending()
    {
        var provider = new FakeAcmeProvider();
        var publisher = new FakeChallengePublisher();
        await using var factory = await CreateFactoryAsync(
            "Manual", autoValidate: false, provider, publisher);

        int expiringId;
        int ineligibleId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var expiring = SeedCertificate("host.example", "Acme", autoRenew: true);
            var disabled = SeedCertificate("disabled.example", "Acme", autoRenew: false);
            var imported = SeedCertificate("imported.example", "Imported", autoRenew: true);
            db.Certificates.AddRange(expiring, disabled, imported);
            await db.SaveChangesAsync();
            expiringId = expiring.Id;
            ineligibleId = disabled.Id;
        }

        var runner = factory.Services.GetRequiredService<AcmeRenewalRunner>();
        await runner.RunAsync(CancellationToken.None);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var order = await db.AcmeOrders.SingleAsync();
            Assert.Equal(expiringId, order.CertificateId);
            Assert.Equal("Pending", order.Status);
            Assert.Equal("host.example", order.Domains);
            Assert.Equal(0, await db.AcmeOrders.CountAsync(x => x.CertificateId == ineligibleId));
        }

        await runner.RunAsync(CancellationToken.None);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.Equal(1, await db.AcmeOrders.CountAsync());
            Assert.Equal(0, publisher.Publishes);
        }
    }

    [Fact]
    public async Task Renewal_with_auto_validate_completes_the_order_and_stores_the_version()
    {
        var provider = new FakeAcmeProvider();
        var publisher = new FakeChallengePublisher();
        await using var factory = await CreateFactoryAsync(
            "Webhook", autoValidate: true, provider, publisher);

        int certificateId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var certificate = SeedCertificate("host.example", "Acme", autoRenew: true);
            db.Certificates.Add(certificate);
            await db.SaveChangesAsync();
            certificateId = certificate.Id;
        }

        var runner = factory.Services.GetRequiredService<AcmeRenewalRunner>();
        await runner.RunAsync(CancellationToken.None);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var order = await db.AcmeOrders.SingleAsync(x => x.CertificateId == certificateId);
            Assert.Equal("Completed", order.Status);
            Assert.Equal(1, await db.CertificateVersions.CountAsync(x =>
                x.CertificateId == certificateId));
            Assert.Equal(1, await db.CertificateKeys.CountAsync(x =>
                x.CertificateId == certificateId));

            var certificate = await db.Certificates.SingleAsync(x => x.Id == certificateId);
            Assert.True(certificate.HasPrivateKey);
            Assert.Equal(provider.Thumbprint, certificate.Thumbprint);
            Assert.Equal(1, publisher.Publishes);
        }
    }

    private static Certificate SeedCertificate(
        string name,
        string source,
        bool autoRenew) =>
        new()
        {
            Name = name,
            Source = source,
            Status = "Expiring",
            SubjectAlternativeNames = name,
            NotAfter = DateTime.UtcNow.AddDays(10),
            AutoRenew = autoRenew,
            RenewalDays = 30
        };

    private static async Task<WebApplicationFactory<Program>> CreateFactoryAsync(
        string publisherName,
        bool autoValidate,
        IAcmeProvider provider,
        IAcmeChallengePublisher publisher)
    {
        var connectionString = await TestMySql.CreateDatabaseAsync("AcmeRenewalTests");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
            builder.UseSetting("Certificates:KeyEncryptionKeys:1", TestKey);
            builder.UseSetting("Certificates:KeyRetentionDays", "30");
            builder.UseSetting("Certificates:Acme:DirectoryUrl",
                "https://acme.example/directory");
            builder.UseSetting("Certificates:Acme:Email", "admin@example.com");
            builder.UseSetting("Certificates:Acme:Publisher", publisherName);
            builder.UseSetting("Certificates:Acme:AutoValidate",
                autoValidate ? "true" : "false");
            builder.UseSetting("Certificates:Acme:RenewalEnabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAcmeProvider>();
                services.AddSingleton(provider);
                services.RemoveAll<IAcmeChallengePublisher>();
                services.AddSingleton(publisher);
            });
        });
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

        public Task PublishAsync(AcmeChallenge challenge, CancellationToken ct)
        {
            Publishes++;
            return Task.CompletedTask;
        }

        public Task CleanupAsync(AcmeChallenge challenge, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
