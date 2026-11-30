namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// TLS probe configuration. Defaults live in code; the section is optional in
/// appsettings.
/// </summary>
public sealed class CertificateOptions
{
    public const string SectionName = "Certificates";

    public bool ProbeEnabled { get; set; } = true;

    /// <summary>Minutes between two full probe passes.</summary>
    public int ProbeIntervalMinutes { get; set; } = 360;

    public int ProbeTimeoutSeconds { get; set; } = 10;

    public int Concurrency { get; set; } = 4;

    /// <summary>Days before expiry that flag a certificate as expiring.</summary>
    public int ExpiryWarningDays { get; set; } = 30;

    /// <summary>Days before expiry considered critical by notifications.</summary>
    public int ExpiryCriticalDays { get; set; } = 7;

    /// <summary>Fall back to an openssl probe over SSH when the host is unreachable.</summary>
    public bool SshProbeEnabled { get; set; } = true;

    /// <summary>Extra PEM roots and intermediates trusted by the chain check.</summary>
    public string? TrustedRootsPem { get; set; }

    /// <summary>Key-ring version used to encrypt retained private keys.</summary>
    public int CurrentKeyVersion { get; set; } = 1;

    /// <summary>Base64 32-byte keys, keyed by version, kept outside versioned files.</summary>
    public Dictionary<string, string> KeyEncryptionKeys { get; set; } = [];

    /// <summary>Days a retained private key is kept before the cleanup removes it.</summary>
    public int KeyRetentionDays { get; set; } = 30;
}
