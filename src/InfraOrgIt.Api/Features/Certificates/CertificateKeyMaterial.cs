using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Helpers to pair a certificate with its private key and to move PEM material
/// in and out of the encrypted store. Never logs key material.
/// </summary>
public static class CertificateKeyMaterial
{
    private const string BeginMarker = "-----BEGIN ";
    private const string EndMarkerPrefix = "-----END ";

    /// <summary>
    /// Builds a certificate that carries the private key and proves the key
    /// belongs to the leaf by signing and verifying a challenge.
    /// </summary>
    public static bool TryCreateWithKey(
        string certPem,
        string keyPem,
        out X509Certificate2? certificate,
        out string? error)
    {
        certificate = null;
        error = null;
        X509Certificate2 withKey;
        try
        {
            withKey = X509Certificate2.CreateFromPem(certPem, keyPem);
        }
        catch (CryptographicException)
        {
            error = "Certificato o chiave privata non leggibili.";
            return false;
        }

        if (KeyMatches(withKey))
        {
            certificate = withKey;
            return true;
        }

        withKey.Dispose();
        error = "La chiave privata non corrisponde al certificato.";
        return false;
    }

    /// <summary>First PEM private-key block (PKCS#8, RSA or EC), or null.</summary>
    public static string? ExtractPrivateKeyPem(string pem)
    {
        if (string.IsNullOrEmpty(pem)) return null;

        var index = 0;
        while (true)
        {
            var start = pem.IndexOf(BeginMarker, index, StringComparison.Ordinal);
            if (start < 0) return null;

            var labelEnd = pem.IndexOf("-----", start + BeginMarker.Length,
                StringComparison.Ordinal);
            if (labelEnd < 0) return null;

            var label = pem[(start + BeginMarker.Length)..labelEnd];
            if (label.EndsWith("PRIVATE KEY", StringComparison.Ordinal))
            {
                var endMarker = $"{EndMarkerPrefix}{label}-----";
                var end = pem.IndexOf(endMarker, labelEnd, StringComparison.Ordinal);
                if (end < 0) return null;
                end += endMarker.Length;
                return pem[start..end];
            }

            index = labelEnd;
        }
    }

    public static string ExportPrivateKeyPem(X509Certificate2 certificate)
    {
        using var key = certificate.GetRSAPrivateKey() as AsymmetricAlgorithm
            ?? certificate.GetECDsaPrivateKey();
        if (key is null)
            throw new InvalidOperationException(
                "Il certificato non contiene una chiave privata esportabile.");
        return key.ExportPkcs8PrivateKeyPem();
    }

    public static string PublicPem(IEnumerable<X509Certificate2> certificates) =>
        string.Join('\n', certificates.Select(x => x.ExportCertificatePem()));

    private static bool KeyMatches(X509Certificate2 certificate)
    {
        var challenge = RandomNumberGenerator.GetBytes(32);

        using var rsaPrivate = certificate.GetRSAPrivateKey();
        using var rsaPublic = certificate.GetRSAPublicKey();
        if (rsaPrivate is not null && rsaPublic is not null)
        {
            var signature = rsaPrivate.SignData(
                challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return rsaPublic.VerifyData(
                challenge, signature, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
        }

        using var ecdsaPrivate = certificate.GetECDsaPrivateKey();
        using var ecdsaPublic = certificate.GetECDsaPublicKey();
        if (ecdsaPrivate is not null && ecdsaPublic is not null)
        {
            var signature = ecdsaPrivate.SignData(challenge, HashAlgorithmName.SHA256);
            return ecdsaPublic.VerifyData(
                challenge, signature, HashAlgorithmName.SHA256);
        }

        return false;
    }
}
