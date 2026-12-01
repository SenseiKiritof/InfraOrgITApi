using System.Text.RegularExpressions;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Redazione dei segreti nei messaggi che finiscono in LastError, nelle
/// eccezioni esposte e nel registro di audit: un blocco PEM di chiave privata
/// non deve mai lasciare il processo.
/// </summary>
public static partial class CertificateSecrets
{
    /// <summary>Rimuove i blocchi PEM di chiave privata, tronca a max.</summary>
    public static string? Redact(string? value, int max)
    {
        if (value is null) return null;

        var redacted = PrivateKeyBlock().Replace(value, "[redacted private key]");
        redacted = redacted.Replace("PRIVATE KEY", "[redacted]", StringComparison.Ordinal);
        return CertificateProbe.Clip(redacted, max);
    }

    [GeneratedRegex(
        "-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----.*?-----END [A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.Singleline)]
    private static partial Regex PrivateKeyBlock();
}
