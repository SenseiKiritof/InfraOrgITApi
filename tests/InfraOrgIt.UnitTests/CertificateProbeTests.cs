using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InfraOrgIt.Api.Features.Certificates;

namespace InfraOrgIt.UnitTests;

public sealed class CertificateProbeTests
{
    private static readonly DateTime Now = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Parses_pem_and_describes_the_leaf()
    {
        using var certificate = CreateCertificate("test.example");
        var pem = certificate.ExportCertificatePem();

        var parsed = CertificateProbe.ParsePem(pem);

        var leaf = Assert.Single(parsed);
        var result = CertificateProbe.Describe(leaf, [], true, "test.example");

        Assert.True(result.Reached);
        Assert.Null(result.Error);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant(),
            result.Thumbprint);
        Assert.Equal(64, result.Thumbprint!.Length);
        Assert.StartsWith("CN=test.example", result.Subject!);
        Assert.Contains("test.example", result.SubjectAlternativeNames!);
        Assert.Equal("RSA", result.KeyAlgorithm);
        Assert.True(result.HostnameValid);
        Assert.Contains("BEGIN CERTIFICATE", result.Pem!);
        Assert.Equal(
            certificate.NotAfter.ToUniversalTime(),
            result.NotAfter!.Value.ToUniversalTime());
    }

    [Fact]
    public void Parses_every_pem_block_of_a_chain()
    {
        using var leaf = CreateCertificate("chain.example");
        using var issuer = CreateCertificate("issuer.example");
        var pem = leaf.ExportCertificatePem() + "\n" + issuer.ExportCertificatePem();

        var parsed = CertificateProbe.ParsePem(pem);

        Assert.Equal(2, parsed.Count);
        Assert.Equal(CertificateProbe.ThumbprintOf(leaf),
            CertificateProbe.ThumbprintOf(parsed[0]));
    }

    [Fact]
    public void Matches_san_wildcard_and_rejects_other_hosts()
    {
        using var certificate = CreateCertificate("test.example", "*.wild.example");

        Assert.True(CertificateProbe.MatchesHostname(certificate, "test.example"));
        Assert.True(CertificateProbe.MatchesHostname(certificate, "TEST.Example."));
        Assert.True(CertificateProbe.MatchesHostname(certificate, "a.wild.example"));
        Assert.False(CertificateProbe.MatchesHostname(certificate, "a.b.wild.example"));
        Assert.False(CertificateProbe.MatchesHostname(certificate, "wild.example"));
        Assert.False(CertificateProbe.MatchesHostname(certificate, "other.example"));
    }

    [Fact]
    public void Matches_common_name_when_the_san_has_no_dns_names()
    {
        using var certificate = CreateCertificate("cn.example", withSan: false);

        Assert.True(CertificateProbe.MatchesHostname(certificate, "cn.example"));
        Assert.False(CertificateProbe.MatchesHostname(certificate, "other.example"));
    }

    [Fact]
    public void Matches_ip_san_entries()
    {
        using var certificate = CreateCertificate(
            "ip.example", ipAddress: IPAddress.Loopback);

        Assert.True(CertificateProbe.MatchesHostname(certificate, "127.0.0.1"));
        Assert.False(CertificateProbe.MatchesHostname(certificate, "127.0.0.2"));
    }

    [Fact]
    public void Probe_options_default_to_conservative_limits()
    {
        var options = new CertificateOptions();

        Assert.False(options.SshProbeEnabled);
        Assert.Equal([443, 8443], options.ProbeAllowedPorts);
        Assert.Equal(500, options.MaxProbeTargets);
        Assert.False(options.AllowLoopback);
        Assert.False(options.AllowLinkLocal);
    }

    [Fact]
    public void Only_allowlisted_ports_are_probed()
    {
        int[] allowed = [443, 8443];

        Assert.True(CertificateProbe.IsPortAllowed(443, allowed));
        Assert.True(CertificateProbe.IsPortAllowed(8443, allowed));
        Assert.False(CertificateProbe.IsPortAllowed(80, allowed));
        Assert.False(CertificateProbe.IsPortAllowed(8080, allowed));
    }

    [Fact]
    public void Blocks_loopback_link_local_and_unspecified_addresses()
    {
        Assert.True(CertificateProbe.IsAddressBlocked(
            IPAddress.Loopback, allowLoopback: false, allowLinkLocal: false));
        Assert.True(CertificateProbe.IsAddressBlocked(
            IPAddress.IPv6Loopback, allowLoopback: false, allowLinkLocal: false));
        Assert.True(CertificateProbe.IsAddressBlocked(
            IPAddress.Parse("169.254.169.254"), allowLoopback: false, allowLinkLocal: false));
        Assert.True(CertificateProbe.IsAddressBlocked(
            IPAddress.Parse("0.0.0.0"), allowLoopback: false, allowLinkLocal: false));
        Assert.True(CertificateProbe.IsAddressBlocked(
            IPAddress.IPv6Any, allowLoopback: false, allowLinkLocal: false));
        Assert.True(CertificateProbe.IsAddressBlocked(
            IPAddress.Parse("fe80::1"), allowLoopback: false, allowLinkLocal: false));
        Assert.True(CertificateProbe.IsAddressBlocked(
            IPAddress.Parse("224.0.0.1"), allowLoopback: false, allowLinkLocal: false));
        Assert.True(CertificateProbe.IsAddressBlocked(
            IPAddress.Parse("ff02::1"), allowLoopback: false, allowLinkLocal: false));
        Assert.False(CertificateProbe.IsAddressBlocked(
            IPAddress.Parse("8.8.8.8"), allowLoopback: false, allowLinkLocal: false));
    }

    [Fact]
    public void Allows_the_blocked_ranges_when_the_flags_are_set()
    {
        Assert.False(CertificateProbe.IsAddressBlocked(
            IPAddress.Loopback, allowLoopback: true, allowLinkLocal: false));
        Assert.False(CertificateProbe.IsAddressBlocked(
            IPAddress.Parse("169.254.169.254"), allowLoopback: false, allowLinkLocal: true));
        Assert.False(CertificateProbe.IsAddressBlocked(
            IPAddress.Parse("fe80::1"), allowLoopback: false, allowLinkLocal: true));
    }

    [Fact]
    public void Evaluates_target_status_from_validity_and_windows()
    {
        var baseResult = new CertificateProbeResult(
            true, null, "pem", "CN=a.example", "issuer", "01", "thumb",
            Now.AddDays(-1), Now.AddDays(60), "a.example", "RSA", true, true);

        Assert.Equal("Ok",
            CertificateProbe.EvaluateStatus(baseResult, Now, 30, 7));
        Assert.Equal("Expiring",
            CertificateProbe.EvaluateStatus(
                baseResult with { NotAfter = Now.AddDays(20) }, Now, 30, 7));
        Assert.Equal("Expiring",
            CertificateProbe.EvaluateStatus(
                baseResult with { NotAfter = Now.AddDays(5) }, Now, 30, 7));
        // The critical window alone flags a certificate even with a short warning.
        Assert.Equal("Expiring",
            CertificateProbe.EvaluateStatus(
                baseResult with { NotAfter = Now.AddDays(5) }, Now, 3, 7));
        Assert.Equal("Ok",
            CertificateProbe.EvaluateStatus(
                baseResult with { NotAfter = Now.AddDays(5) }, Now, 2, 3));
        Assert.Equal("Expired",
            CertificateProbe.EvaluateStatus(
                baseResult with { NotAfter = Now.AddDays(-1) }, Now, 30, 7));
        Assert.Equal("Expired",
            CertificateProbe.EvaluateStatus(
                baseResult with { NotBefore = Now.AddDays(1) }, Now, 30, 7));
        Assert.Equal("HostnameMismatch",
            CertificateProbe.EvaluateStatus(
                baseResult with { HostnameValid = false }, Now, 30, 7));
        Assert.Equal("Untrusted",
            CertificateProbe.EvaluateStatus(
                baseResult with { ChainValid = false }, Now, 30, 7));
        Assert.Equal("Unreachable",
            CertificateProbe.EvaluateStatus(
                baseResult with { Reached = false }, Now, 30, 7));
        Assert.Equal("NoCertificate",
            CertificateProbe.EvaluateStatus(
                baseResult with { NotAfter = null }, Now, 30, 7));
    }

    [Fact]
    public void Evaluates_inventory_status_from_expiry()
    {
        Assert.Equal("Valid", CertificateProbe.CertificateStatus(Now.AddDays(60), Now, 30));
        Assert.Equal("Expiring", CertificateProbe.CertificateStatus(Now.AddDays(10), Now, 30));
        Assert.Equal("Expired", CertificateProbe.CertificateStatus(Now.AddDays(-1), Now, 30));
        Assert.Equal("Unknown", CertificateProbe.CertificateStatus(null, Now, 30));
    }

    private static X509Certificate2 CreateCertificate(
        string commonName,
        string? extraDnsName = null,
        bool withSan = true,
        IPAddress? ipAddress = null)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            new X500DistinguishedName("CN=" + commonName),
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        if (withSan)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(commonName);
            if (extraDnsName is not null) san.AddDnsName(extraDnsName);
            if (ipAddress is not null) san.AddIpAddress(ipAddress);
            request.CertificateExtensions.Add(san.Build());
        }

        return request.CreateSelfSigned(Now.AddDays(-1), Now.AddDays(90));
    }
}
