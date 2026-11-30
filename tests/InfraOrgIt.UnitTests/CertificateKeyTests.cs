using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InfraOrgIt.Api.Features.Certificates;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.UnitTests;

public sealed class CertificateKeyTests
{
    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    [Fact]
    public void Pairs_a_certificate_with_its_private_key()
    {
        var (certPem, keyPem) = CreateCertificateWithKey();

        var created = CertificateKeyMaterial.TryCreateWithKey(
            certPem, keyPem, out var certificate, out var error);

        using var owned = certificate;
        Assert.True(created);
        Assert.Null(error);
        Assert.NotNull(owned);
    }

    [Fact]
    public void Rejects_a_private_key_of_another_certificate()
    {
        var (certPem, _) = CreateCertificateWithKey();
        using var other = RSA.Create(2048);
        var otherKeyPem = other.ExportPkcs8PrivateKeyPem();

        var created = CertificateKeyMaterial.TryCreateWithKey(
            certPem, otherKeyPem, out var certificate, out var error);

        using var owned = certificate;
        Assert.False(created);
        Assert.Null(owned);
        Assert.NotNull(error);
    }

    [Fact]
    public void Extracts_and_exports_the_private_key_pem()
    {
        var (certPem, keyPem) = CreateCertificateWithKey();
        var combined = certPem.TrimEnd() + "\n" + keyPem;

        var extracted = CertificateKeyMaterial.ExtractPrivateKeyPem(combined);

        Assert.NotNull(extracted);
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", extracted);
        Assert.Contains("PRIVATE KEY", extracted);

        Assert.True(CertificateKeyMaterial.TryCreateWithKey(
            certPem, keyPem, out var certificate, out _));
        using var owned = certificate;
        var exported = CertificateKeyMaterial.ExportPrivateKeyPem(owned!);
        Assert.Contains("PRIVATE KEY", exported);
    }

    [Fact]
    public void Cipher_round_trips_and_reports_key_availability()
    {
        var cipher = CreateCipher();

        var (ciphertext, version) = cipher.Encrypt("super-secret");

        Assert.True(cipher.CanEncrypt);
        Assert.Equal(1, version);
        Assert.NotEqual("super-secret", ciphertext);
        Assert.Equal("super-secret", cipher.Decrypt(ciphertext, version));
    }

    [Fact]
    public void Cipher_without_the_key_ring_cannot_encrypt()
    {
        var cipher = new CertificateKeyCipher(Options.Create(new CertificateOptions()));

        Assert.False(cipher.CanEncrypt);
    }

    [Fact]
    public void Cipher_rejects_a_missing_key_version()
    {
        var cipher = CreateCipher();
        var (ciphertext, _) = cipher.Encrypt("super-secret");

        Assert.Throws<InvalidOperationException>(
            () => cipher.Decrypt(ciphertext, 2));
    }

    private static CertificateKeyCipher CreateCipher() => new(
        Options.Create(new CertificateOptions
        {
            CurrentKeyVersion = 1,
            KeyEncryptionKeys = new Dictionary<string, string> { ["1"] = TestKey },
            KeyRetentionDays = 30
        }));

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
