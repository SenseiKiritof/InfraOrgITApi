using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Validation;

namespace InfraOrgIt.Api.Features.Haproxy;

public sealed record HaproxyCertificateInfo(
    string Subject,
    string Sha256,
    DateTime NotBefore,
    DateTime NotAfter,
    IReadOnlyList<string> San);

/// <summary>
/// Validates a combined HAProxy PEM: certificate and matching private key,
/// validity window, no encrypted key and the subject alternative names.
/// </summary>
public static class HaproxyCertificatePem
{
    private static bool PairMatches(X509Certificate2 certificate)
    {
        try
        {
            using var rsa = certificate.GetRSAPrivateKey();
            if (rsa is not null)
            {
                using var publicKey = certificate.GetRSAPublicKey();
                if (publicKey is null) return false;
                var privateParameters = rsa.ExportParameters(false);
                var publicParameters = publicKey.ExportParameters(false);
                return privateParameters.Modulus is not null &&
                       publicParameters.Modulus is not null &&
                       privateParameters.Modulus.SequenceEqual(
                           publicParameters.Modulus) &&
                       privateParameters.Exponent is not null &&
                       publicParameters.Exponent is not null &&
                       privateParameters.Exponent.SequenceEqual(
                           publicParameters.Exponent);
            }
            using var ecdsa = certificate.GetECDsaPrivateKey();
            if (ecdsa is not null)
            {
                using var publicKey = certificate.GetECDsaPublicKey();
                if (publicKey is null) return false;
                var privateParameters = ecdsa.ExportParameters(false);
                var publicParameters = publicKey.ExportParameters(false);
                return privateParameters.Q.X is not null &&
                       publicParameters.Q.X is not null &&
                       privateParameters.Q.X.SequenceEqual(publicParameters.Q.X) &&
                       privateParameters.Q.Y is not null &&
                       publicParameters.Q.Y is not null &&
                       privateParameters.Q.Y.SequenceEqual(publicParameters.Q.Y);
            }
        }
        catch (CryptographicException)
        {
            return false;
        }
        return false;
    }

    private static string? Block(string pem, string label)
    {
        var begin = $"-----BEGIN {label}-----";
        var end = $"-----END {label}-----";
        var start = pem.IndexOf(begin, StringComparison.Ordinal);
        if (start < 0) return null;
        var finish = pem.IndexOf(end, start, StringComparison.Ordinal);
        if (finish < 0) return null;
        return pem[start..(finish + end.Length)] + "\n";
    }

    public static HaproxyCertificateInfo Validate(string pem)
    {
        if (pem.Contains("ENCRYPTED PRIVATE KEY", StringComparison.Ordinal))
            throw Guard.Unprocessable(
                "La chiave privata cifrata non è supportata.");

        var certificatePem = Block(pem, "CERTIFICATE");
        var privateKeyPem = Block(pem, "PRIVATE KEY")
                            ?? Block(pem, "RSA PRIVATE KEY")
                            ?? Block(pem, "EC PRIVATE KEY");
        if (certificatePem is null || privateKeyPem is null)
            throw Guard.Unprocessable(
                "Il PEM deve contenere certificato e chiave privata.");

        X509Certificate2 certificate;
        try
        {
            certificate = X509Certificate2.CreateFromPem(
                certificatePem, privateKeyPem);
        }
        catch (Exception exception) when (exception is CryptographicException
                                              or ArgumentException
                                              or FormatException)
        {
            throw Guard.Unprocessable(
                "Certificato e chiave privata non corrispondono.");
        }

        if (!certificate.HasPrivateKey || !PairMatches(certificate))
            throw Guard.Unprocessable(
                "Il PEM deve contenere certificato e chiave privata corrispondenti.");
        var now = DateTime.UtcNow;
        if (certificate.NotAfter <= now)
            throw Guard.Unprocessable("Il certificato è scaduto.");
        if (certificate.NotBefore > now)
            throw Guard.Unprocessable(
                "Il certificato non è ancora valido.");

        var san = new List<string>();
        foreach (var extension in certificate.Extensions)
        {
            if (extension is not X509SubjectAlternativeNameExtension names)
                continue;
            san.AddRange(names.EnumerateDnsNames());
            san.AddRange(names.EnumerateIPAddresses().Select(x => x.ToString()));
        }
        if (san.Count == 0)
        {
            var commonName = certificate.GetNameInfo(
                X509NameType.DnsName, false);
            if (!string.IsNullOrWhiteSpace(commonName)) san.Add(commonName);
        }

        var sha256 = Convert.ToHexString(
            SHA256.HashData(certificate.RawData)).ToLowerInvariant();
        return new HaproxyCertificateInfo(
            certificate.Subject, sha256, certificate.NotBefore,
            certificate.NotAfter, san.Distinct().ToList());
    }
}
