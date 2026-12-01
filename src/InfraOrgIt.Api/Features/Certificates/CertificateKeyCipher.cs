using Microsoft.Extensions.Options;
using SSecureUtils.Utils;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Authenticated encryption of retained private keys, using a key ring separate
/// from the credential cipher. The key-encryption key lives only in deployment
/// configuration; no key is ever logged.
/// </summary>
public sealed class CertificateKeyCipher(IOptions<CertificateOptions> options)
{
    public bool CanEncrypt => HasKey(options.Value.CurrentKeyVersion);

    public bool HasKey(int version) =>
        options.Value.KeyEncryptionKeys.TryGetValue(version.ToString(), out var encoded) &&
        IsValidKey(encoded);

    public (string Ciphertext, int KeyVersion) Encrypt(string plaintext)
    {
        var version = options.Value.CurrentKeyVersion;
        return (SecureUtils.Encrypt(plaintext, KeyFor(version)), version);
    }

    public string Decrypt(string ciphertext, int keyVersion) =>
        SecureUtils.Decrypt(ciphertext, KeyFor(keyVersion));

    private string KeyFor(int version)
    {
        if (!options.Value.KeyEncryptionKeys.TryGetValue(version.ToString(), out var encoded))
            throw new InvalidOperationException(
                $"Certificates:KeyEncryptionKeys:{version} mancante.");
        if (!IsValidKey(encoded))
            throw new InvalidOperationException(
                $"Certificates:KeyEncryptionKeys:{version} deve essere di 32 byte.");
        return encoded;
    }

    private static bool IsValidKey(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return false;
        try
        {
            return Convert.FromBase64String(encoded).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
