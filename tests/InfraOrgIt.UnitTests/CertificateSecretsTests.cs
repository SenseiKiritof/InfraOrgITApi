using InfraOrgIt.Api.Features.Certificates;

namespace InfraOrgIt.UnitTests;

/// <summary>
/// Redazione dei segreti nei messaggi esposti: un blocco PEM di chiave
/// privata non deve mai arrivare in LastError, nell'audit o in un 502.
/// </summary>
public sealed class CertificateSecretsTests
{
    [Fact]
    public void Private_key_block_is_redacted()
    {
        const string message =
            "errore con chiave\n-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBg\n" +
            "-----END PRIVATE KEY-----\nfine";

        var redacted = CertificateSecrets.Redact(message, 500);

        Assert.NotNull(redacted);
        Assert.DoesNotContain("MIIEvQIBADANBg", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted private key]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Dsa_private_key_block_is_redacted()
    {
        const string message =
            "-----BEGIN DSA PRIVATE KEY-----\nAAAA\n-----END DSA PRIVATE KEY-----";

        var redacted = CertificateSecrets.Redact(message, 500);

        Assert.DoesNotContain("AAAA", redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted private key]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Plain_text_is_unchanged()
    {
        Assert.Equal(
            "Reload non riuscito (exit 1).",
            CertificateSecrets.Redact("Reload non riuscito (exit 1).", 500));
        Assert.Null(CertificateSecrets.Redact(null, 500));
    }

    [Fact]
    public void Long_text_is_clipped_to_the_column_length()
    {
        var redacted = CertificateSecrets.Redact(new string('a', 600), 500);

        Assert.NotNull(redacted);
        Assert.Equal(500, redacted.Length);
    }
}
