using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Self-signed certificate produced in memory, with its public PEM and the
/// exportable private key. The caller owns <see cref="Certificate"/>.
/// </summary>
public sealed record GeneratedCertificate(
    X509Certificate2 Certificate,
    string PublicPem,
    string PrivateKeyPem,
    string Subject,
    string Issuer,
    string SerialNumber,
    string Thumbprint,
    string SubjectAlternativeNames,
    string KeyAlgorithm,
    DateTime NotBefore,
    DateTime NotAfter);

/// <summary>
/// Generates a self-signed leaf for a hostname (no ACME, no CSR). Names are
/// validated with the same rules as the probe; wildcards are refused. Never
/// logs key material.
/// </summary>
public static class CertificateFactory
{
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    public static GeneratedCertificate Generate(
        string commonName,
        IReadOnlyList<string> sans,
        string keyAlgorithm,
        int keySize,
        int validityDays)
    {
        var cn = NormalizeName(commonName);
        var names = new List<string> { cn };
        foreach (var san in sans)
        {
            var name = NormalizeName(san);
            if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name);
        }

        var algorithm = keyAlgorithm?.Trim().ToUpperInvariant();
        if (algorithm is not ("RSA" or "ECDSA"))
            throw new ArgumentException("L'algoritmo della chiave deve essere RSA o ECDSA.");
        if (algorithm == "RSA" && keySize is not (2048 or 3072 or 4096))
            throw new ArgumentException(
                "Per RSA la dimensione della chiave deve essere 2048, 3072 o 4096.");
        var notBefore = DateTime.UtcNow.Subtract(ClockSkew);
        var notAfter = DateTime.UtcNow.AddDays(Math.Clamp(validityDays, 1, 3650));

        using var rsa = algorithm == "RSA" ? RSA.Create(keySize) : null;
        using var ecdsa = algorithm == "ECDSA"
            ? ECDsa.Create(CurveFor(keySize))
            : null;

        var request = rsa is not null
            ? new CertificateRequest(
                new X500DistinguishedName($"CN={cn}"), rsa,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            : new CertificateRequest(
                new X500DistinguishedName($"CN={cn}"), ecdsa!,
                HashAlgorithmName.SHA256);

        var sanBuilder = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var address))
                sanBuilder.AddIpAddress(address);
            else
                sanBuilder.AddDnsName(name);
        }

        request.CertificateExtensions.Add(sanBuilder.Build());
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));

        var certificate = request.CreateSelfSigned(notBefore, notAfter);
        try
        {
            return new GeneratedCertificate(
                certificate,
                certificate.ExportCertificatePem(),
                CertificateKeyMaterial.ExportPrivateKeyPem(certificate),
                CertificateProbe.Clip(certificate.Subject, 500) ?? "",
                CertificateProbe.Clip(certificate.Issuer, 500) ?? "",
                CertificateProbe.Clip(certificate.SerialNumber, 100) ?? "",
                CertificateProbe.ThumbprintOf(certificate),
                string.Join(',', names),
                rsa is not null ? "RSA" : "ECDSA",
                notBefore,
                notAfter);
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    private static ECCurve CurveFor(int keySize) => keySize switch
    {
        256 => ECCurve.NamedCurves.nistP256,
        384 => ECCurve.NamedCurves.nistP384,
        _ => throw new ArgumentException(
            "Per ECDSA la dimensione della chiave deve essere 256 o 384.")
    };

    private static string NormalizeName(string? value)
    {
        if (value is not null && value.Contains('*'))
            throw new ArgumentException("I nomi con carattere jolly non sono supportati.");
        var host = CertificateProbe.NormalizeHost(value)
            ?? throw new ArgumentException($"Il nome '{value}' non è valido.");
        return host;
    }
}
