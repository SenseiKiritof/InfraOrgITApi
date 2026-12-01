using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Certificates;

namespace InfraOrgIt.UnitTests;

/// <summary>
/// PEM files and remote paths used by the file deploy kinds. The material is
/// generated locally; no host is contacted.
/// </summary>
public sealed class CertificateDeploymentPathTests
{
    [Fact]
    public void Haproxy_pem_contains_leaf_key_and_chain_in_order()
    {
        var (leafPem, keyPem) = CreateSelfSigned("host.example");
        var (chainPem, _) = CreateSelfSigned("Fake Chain CA");

        var pem = CertificateDeploymentService.BuildHaproxyPem(
            leafPem + "\n" + chainPem, keyPem);

        var blocks = CertificateProbe.ExtractPemBlocks(pem);
        Assert.Equal(2, blocks.Count);
        Assert.Equal(CertificateProbe.ExtractPemBlocks(leafPem).Single(), blocks[0]);
        Assert.Equal(CertificateProbe.ExtractPemBlocks(chainPem).Single(), blocks[1]);

        var leafIndex = pem.IndexOf(blocks[0], StringComparison.Ordinal);
        var keyIndex = pem.IndexOf(
            "-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal);
        var chainIndex = pem.IndexOf(blocks[1], StringComparison.Ordinal);
        Assert.True(leafIndex < keyIndex, "La foglia deve precedere la chiave.");
        Assert.True(keyIndex < chainIndex, "La chiave deve precedere la catena.");
        Assert.EndsWith("\n", pem);
    }

    [Fact]
    public void Nginx_cert_pem_is_leaf_then_chain_without_the_key()
    {
        var (leafPem, _) = CreateSelfSigned("host.example");
        var (chainPem, _) = CreateSelfSigned("Fake Chain CA");

        var pem = CertificateDeploymentService.BuildNginxCertPem(
            leafPem + "\n" + chainPem);

        var blocks = CertificateProbe.ExtractPemBlocks(pem);
        Assert.Equal(2, blocks.Count);
        Assert.Equal(CertificateProbe.ExtractPemBlocks(leafPem).Single(), blocks[0]);
        Assert.Equal(CertificateProbe.ExtractPemBlocks(chainPem).Single(), blocks[1]);
        Assert.DoesNotContain("PRIVATE KEY", pem, StringComparison.Ordinal);
        Assert.EndsWith("\n", pem);
    }

    [Fact]
    public void Nginx_cert_pem_without_a_chain_holds_only_the_leaf()
    {
        var (leafPem, _) = CreateSelfSigned("host.example");

        var pem = CertificateDeploymentService.BuildNginxCertPem(leafPem);

        var blocks = CertificateProbe.ExtractPemBlocks(pem);
        Assert.Single(blocks);
        Assert.Equal(CertificateProbe.ExtractPemBlocks(leafPem).Single(), blocks[0]);
    }

    [Fact]
    public void Split_public_pem_returns_leaf_and_chain()
    {
        var (leafPem, _) = CreateSelfSigned("host.example");
        var (chainPem, _) = CreateSelfSigned("Fake Chain CA");

        var (leaf, chain) = CertificateDeploymentService.SplitPublicPem(
            leafPem + "\n" + chainPem);

        Assert.Equal(CertificateProbe.ExtractPemBlocks(leafPem).Single(), leaf);
        Assert.Equal(CertificateProbe.ExtractPemBlocks(chainPem).Single(), chain);
    }

    [Fact]
    public void Split_public_pem_rejects_text_without_a_certificate()
    {
        var exception = Assert.Throws<ApiException>(
            () => CertificateDeploymentService.SplitPublicPem("not a pem"));

        Assert.Equal(422, exception.StatusCode);
    }

    [Theory]
    [InlineData("/etc/ssl/./certs//x.pem", "/etc/ssl/certs/x.pem")]
    [InlineData("/etc/ssl/x.pem", "/etc/ssl/x.pem")]
    public void Deploy_path_is_normalized(string value, string expected)
    {
        Assert.Equal(expected, CertificateEndpoints.DeployPath(value, "path"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("etc/ssl/x.pem")]
    [InlineData("/etc/../x.pem")]
    [InlineData(null)]
    public void Deploy_path_rejects_relative_or_traversing_values(string? value)
    {
        var exception = Assert.Throws<ApiException>(
            () => CertificateEndpoints.DeployPath(value, "path"));

        Assert.Equal(422, exception.StatusCode);
    }

    [Fact]
    public void Deploy_path_rejects_values_longer_than_500_characters()
    {
        var exception = Assert.Throws<ApiException>(
            () => CertificateEndpoints.DeployPath("/" + new string('a', 500), "path"));

        Assert.Equal(422, exception.StatusCode);
    }

    [Theory]
    [InlineData("/etc/ssl/certs/x.pem")]
    [InlineData("/etc/nginx/certs/x.key")]
    [InlineData("/etc/haproxy/certs/x.pem")]
    public void Deploy_path_inside_an_allowed_root_is_accepted(string value)
    {
        var roots = new CertificateOptions().AllowedDeploymentRoots;

        Assert.Equal(value, CertificateDeploymentPaths.EnsureAllowed(value, roots));
    }

    [Theory]
    [InlineData("/etc/nginx-backup/x.pem")]
    [InlineData("/etc/haproxy")]
    [InlineData("/root/x.pem")]
    [InlineData("/etc/../etc/ssl/x.pem")]
    [InlineData("etc/ssl/x.pem")]
    public void Deploy_path_outside_an_allowed_root_is_rejected(string value)
    {
        var roots = new CertificateOptions().AllowedDeploymentRoots;

        var exception = Assert.Throws<ApiException>(
            () => CertificateDeploymentPaths.EnsureAllowed(value, roots));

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
