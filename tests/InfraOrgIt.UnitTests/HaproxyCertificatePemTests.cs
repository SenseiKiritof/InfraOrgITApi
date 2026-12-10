using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Haproxy;

namespace InfraOrgIt.UnitTests;

public sealed class HaproxyCertificatePemTests
{
    [Fact]
    public void Accepts_a_valid_pair_and_reports_san_and_sha256()
    {
        var (pem, _) = CreateCertificate(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(30),
            "app.example", "www.app.example");

        var info = HaproxyCertificatePem.Validate(pem);

        Assert.Contains("app.example", info.San);
        Assert.Equal(64, info.Sha256.Length);
        Assert.True(info.NotAfter > DateTime.UtcNow);
    }

    [Fact]
    public void Rejects_a_certificate_without_matching_private_key()
    {
        var (certPemWithKey, _) = CreateCertificate(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(30),
            "app.example");
        var certPem = certPemWithKey[
            ..certPemWithKey.IndexOf("-----BEGIN PRIVATE KEY", StringComparison.Ordinal)];
        var pem = certPem + CreateKeyPem();

        Assert.Throws<ApiException>(() => HaproxyCertificatePem.Validate(pem));
    }

    [Fact]
    public void Rejects_an_expired_certificate()
    {
        var (pem, _) = CreateCertificate(
            DateTime.UtcNow.AddDays(-10), DateTime.UtcNow.AddDays(-1),
            "app.example");

        Assert.Throws<ApiException>(() => HaproxyCertificatePem.Validate(pem));
    }

    [Fact]
    public void Rejects_an_encrypted_private_key()
    {
        var (certPem, _) = CreateCertificate(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(30),
            "app.example");
        var pem = certPem +
                  "\n-----BEGIN ENCRYPTED PRIVATE KEY-----\nAAAA\n" +
                  "-----END ENCRYPTED PRIVATE KEY-----\n";

        Assert.Throws<ApiException>(() => HaproxyCertificatePem.Validate(pem));
    }

    private static (string Pem, X509Certificate2 Certificate) CreateCertificate(
        DateTime notBefore, DateTime notAfter, params string[] san)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=test.example", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        foreach (var name in san) names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(notBefore, notAfter);
        var pem = certificate.ExportCertificatePem() + "\n" +
                  rsa.ExportPkcs8PrivateKeyPem();
        return (pem, certificate);
    }

    private static string CreateKeyPem()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    }
}
