using InfraOrgIt.Api.Features.Certificates;
using System.Security.Cryptography.X509Certificates;

namespace InfraOrgIt.UnitTests;

public sealed class CertificateFactoryTests
{
    [Fact]
    public void Generates_an_rsa_certificate_with_the_dns_names()
    {
        var generated = CertificateFactory.Generate(
            "host.example", ["alt.example"], "RSA", 2048, 90);
        using var certificate = generated.Certificate;

        Assert.Equal("RSA", generated.KeyAlgorithm);
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", generated.PublicPem);
        Assert.DoesNotContain("PRIVATE KEY", generated.PublicPem);
        Assert.Contains("PRIVATE KEY", generated.PrivateKeyPem);
        Assert.Contains("CN=host.example", generated.Subject);
        Assert.Equal(64, generated.Thumbprint.Length);
        Assert.Equal("host.example,alt.example", generated.SubjectAlternativeNames);
        Assert.NotNull(certificate.GetRSAPrivateKey());
        Assert.True(certificate.NotAfter.ToUniversalTime() > DateTime.UtcNow);

        var paired = CertificateKeyMaterial.TryCreateWithKey(
            generated.PublicPem, generated.PrivateKeyPem, out var certificateWithKey, out var error);
        using var owned = certificateWithKey;

        Assert.True(paired);
        Assert.Null(error);
    }

    [Fact]
    public void Generates_an_ecdsa_certificate()
    {
        var generated = CertificateFactory.Generate(
            "host.example", [], "ECDSA", 256, 30);
        using var certificate = generated.Certificate;

        Assert.Equal("ECDSA", generated.KeyAlgorithm);
        Assert.Equal("host.example", generated.SubjectAlternativeNames);
        Assert.NotNull(certificate.GetECDsaPrivateKey());

        var paired = CertificateKeyMaterial.TryCreateWithKey(
            generated.PublicPem, generated.PrivateKeyPem, out var certificateWithKey, out _);
        using var owned = certificateWithKey;

        Assert.True(paired);
    }

    [Fact]
    public void Rejects_wildcards()
    {
        Assert.Throws<ArgumentException>(
            () => CertificateFactory.Generate("*.example", [], "RSA", 2048, 30));
        Assert.Throws<ArgumentException>(
            () => CertificateFactory.Generate(
                "host.example", ["*.example"], "RSA", 2048, 30));
    }

    [Fact]
    public void Rejects_an_invalid_name()
    {
        Assert.Throws<ArgumentException>(
            () => CertificateFactory.Generate("bad host!", [], "RSA", 2048, 30));
    }
}
