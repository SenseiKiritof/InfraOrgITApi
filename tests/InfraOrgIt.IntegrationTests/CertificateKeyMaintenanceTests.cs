using System.Security.Cryptography;
using InfraOrgIt.Api.Features.Certificates;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Key-ring maintenance passes (rewrap after a rotation and bounded retention)
/// over a migrated MySQL database. The KEKs and the key material are generated
/// locally; no real host is contacted.
/// </summary>
public sealed class CertificateKeyMaintenanceTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey1 =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey2 =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)(x + 1)).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("CertKeyMaintenance");
        _factory = CreateFactory(_connectionString);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Rewrap_moves_the_stored_key_to_the_current_key_version()
    {
        using var rsa = RSA.Create(2048);
        var keyPem = rsa.ExportPkcs8PrivateKeyPem();
        var legacy = new CertificateKeyCipher(Options.Create(new CertificateOptions
        {
            CurrentKeyVersion = 1,
            KeyEncryptionKeys = { ["1"] = TestKey1, ["2"] = TestKey2 }
        }));
        var (ciphertext, version) = legacy.Encrypt(keyPem);
        Assert.Equal(1, version);

        int keyId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var (certificate, certificateVersion) = await SeedCertificateAsync(db);
            var key = new CertificateKey
            {
                CertificateId = certificate.Id,
                CertificateVersionId = certificateVersion.Id,
                Ciphertext = ciphertext,
                KeyVersion = 1,
                RetainUntil = DateTime.UtcNow.AddDays(30)
            };
            db.CertificateKeys.Add(key);
            await db.SaveChangesAsync();
            keyId = key.Id;
        }

        var runner = _factory.Services.GetRequiredService<CertificateKeyRewrapRunner>();
        await runner.RunAsync(CancellationToken.None);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var stored = await db.CertificateKeys.SingleAsync(x => x.Id == keyId);
            Assert.Equal(2, stored.KeyVersion);
            Assert.NotEqual(ciphertext, stored.Ciphertext);

            var cipher = _factory.Services.GetRequiredService<CertificateKeyCipher>();
            Assert.Equal(keyPem, cipher.Decrypt(stored.Ciphertext, stored.KeyVersion));
        }
    }

    [Fact]
    public async Task Cleanup_removes_expired_material_and_keeps_the_valid_key()
    {
        var now = DateTime.UtcNow;
        int expiredKeyId;
        int validKeyId;
        int expiredTokenId;
        int usedTokenId;
        int orderId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var (first, firstVersion) = await SeedCertificateAsync(db);
            var (second, secondVersion) = await SeedCertificateAsync(db);

            var expired = new CertificateKey
            {
                CertificateId = first.Id,
                CertificateVersionId = firstVersion.Id,
                Ciphertext = "expired-ciphertext",
                KeyVersion = 2,
                RetainUntil = now.AddDays(-1)
            };
            var valid = new CertificateKey
            {
                CertificateId = second.Id,
                CertificateVersionId = secondVersion.Id,
                Ciphertext = "valid-ciphertext",
                KeyVersion = 2,
                RetainUntil = now.AddDays(30)
            };
            db.CertificateKeys.AddRange(expired, valid);

            var expiredToken = new CertificateKeyExportToken
            {
                CertificateId = first.Id,
                UserName = "key.cleanup",
                TokenHash = new string('a', 64),
                ExpiresAt = now.AddDays(-1)
            };
            var usedToken = new CertificateKeyExportToken
            {
                CertificateId = first.Id,
                UserName = "key.cleanup",
                TokenHash = new string('b', 64),
                ExpiresAt = now.AddDays(1),
                UsedAt = now.AddDays(-2)
            };
            db.CertificateKeyExportTokens.AddRange(expiredToken, usedToken);

            var account = new AcmeAccount
            {
                DirectoryUrl = "https://acme.example/directory",
                Email = "admin@example.com",
                EncryptedAccountKey = "account-ciphertext",
                KeyVersion = 2
            };
            db.AcmeAccounts.Add(account);
            await db.SaveChangesAsync();

            var order = new AcmeOrder
            {
                CertificateId = first.Id,
                AcmeAccountId = account.Id,
                DirectoryUrl = account.DirectoryUrl,
                Email = account.Email,
                Domains = "host.example",
                Status = "Completed",
                EncryptedPrivateKey = "order-ciphertext",
                PrivateKeyKeyVersion = 2,
                CompletedAt = now.AddDays(-3)
            };
            db.AcmeOrders.Add(order);
            await db.SaveChangesAsync();

            expiredKeyId = expired.Id;
            validKeyId = valid.Id;
            expiredTokenId = expiredToken.Id;
            usedTokenId = usedToken.Id;
            orderId = order.Id;
        }

        var runner = _factory.Services.GetRequiredService<CertificateKeyCleanupRunner>();
        await runner.RunAsync(CancellationToken.None);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.False(await db.CertificateKeys.AnyAsync(x => x.Id == expiredKeyId));
            Assert.True(await db.CertificateKeys.AnyAsync(x => x.Id == validKeyId));
            Assert.False(await db.CertificateKeyExportTokens
                .AnyAsync(x => x.Id == expiredTokenId));
            Assert.False(await db.CertificateKeyExportTokens
                .AnyAsync(x => x.Id == usedTokenId));

            var stored = await db.AcmeOrders.SingleAsync(x => x.Id == orderId);
            Assert.Null(stored.EncryptedPrivateKey);
            Assert.Equal(0, stored.PrivateKeyKeyVersion);
        }
    }

    private static async Task<(Certificate Certificate, CertificateVersion Version)>
        SeedCertificateAsync(InfraOrgItDbContext db)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var certificate = new Certificate
        {
            Name = "Chiave " + suffix,
            Source = "Imported",
            Status = "Valid",
            Subject = "CN=host.example",
            Issuer = "CN=host.example",
            Thumbprint = suffix + Guid.NewGuid().ToString("N"),
            SubjectAlternativeNames = "host.example",
            KeyAlgorithm = "RSA",
            RenewalDays = 30
        };
        db.Certificates.Add(certificate);
        await db.SaveChangesAsync();

        var version = new CertificateVersion
        {
            CertificateId = certificate.Id,
            Pem = "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n",
            Thumbprint = certificate.Thumbprint,
            Subject = certificate.Subject,
            Issuer = certificate.Issuer,
            Source = "Imported"
        };
        db.CertificateVersions.Add(version);
        await db.SaveChangesAsync();
        return (certificate, version);
    }

    private static WebApplicationFactory<Program> CreateFactory(string connectionString) =>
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
            builder.UseSetting("Certificates:CurrentKeyVersion", "2");
            builder.UseSetting("Certificates:KeyEncryptionKeys:1", TestKey1);
            builder.UseSetting("Certificates:KeyEncryptionKeys:2", TestKey2);
            builder.UseSetting("Certificates:KeyRetentionDays", "30");
        });
}
