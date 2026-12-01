using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Certificates;

namespace InfraOrgIt.UnitTests;

/// <summary>
/// Combined PEM built for a deploy: leaf, private key and chain, in the order
/// HAProxy expects. The material is generated locally; no host is contacted.
/// </summary>
public sealed class CertificateDeploymentTests
{
    [Fact]
    public void Combined_pem_contains_leaf_key_and_chain_in_order()
    {
        var (leafPem, keyPem) = CreateSelfSigned("host.example");
        var (chainPem, _) = CreateSelfSigned("Fake Chain CA");

        var combined = CertificateDeploymentService.BuildCombinedPem(
            leafPem + "\n" + chainPem, keyPem);

        var blocks = CertificateProbe.ExtractPemBlocks(combined);
        Assert.Equal(2, blocks.Count);
        Assert.Equal(
            CertificateProbe.ExtractPemBlocks(leafPem).Single(), blocks[0]);
        Assert.Equal(
            CertificateProbe.ExtractPemBlocks(chainPem).Single(), blocks[1]);

        var leafIndex = combined.IndexOf(blocks[0], StringComparison.Ordinal);
        var keyIndex = combined.IndexOf(
            "-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal);
        var chainIndex = combined.IndexOf(blocks[1], StringComparison.Ordinal);
        Assert.True(leafIndex < keyIndex, "La foglia deve precedere la chiave.");
        Assert.True(keyIndex < chainIndex, "La chiave deve precedere la catena.");
        Assert.EndsWith("\n", combined);

        var extracted = CertificateKeyMaterial.ExtractPrivateKeyPem(combined);
        Assert.NotNull(extracted);
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", extracted);
        Assert.EndsWith("-----END PRIVATE KEY-----", extracted);
    }

    [Fact]
    public void Pem_without_a_certificate_is_rejected()
    {
        using var rsa = RSA.Create(2048);
        var keyPem = rsa.ExportPkcs8PrivateKeyPem();

        var exception = Assert.Throws<ApiException>(
            () => CertificateDeploymentService.BuildCombinedPem(keyPem, keyPem));

        Assert.Equal(422, exception.StatusCode);
    }

    private static (string CertPem, string KeyPem) CreateSelfSigned(string commonName)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("host.example");
        request.CertificateExtensions.Add(san.Build());

        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (certificate.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }
}
