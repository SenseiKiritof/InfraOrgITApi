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
    public bool SshProbeEnabled { get; set; }

    /// <summary>Ports the TLS probe may connect to.</summary>
    public int[] ProbeAllowedPorts { get; set; } = [443, 8443];

    /// <summary>Upper bound of targets probed in one pass; the rest is skipped.</summary>
    public int MaxProbeTargets { get; set; } = 500;

    /// <summary>Allow probing loopback addresses; off against SSRF.</summary>
    public bool AllowLoopback { get; set; }

    /// <summary>Allow probing link-local, unspecified and multicast addresses.</summary>
    public bool AllowLinkLocal { get; set; }

    /// <summary>Extra PEM roots and intermediates trusted by the chain check.</summary>
    public string? TrustedRootsPem { get; set; }

    /// <summary>Key-ring version used to encrypt retained private keys.</summary>
    public int CurrentKeyVersion { get; set; } = 1;

    /// <summary>Base64 32-byte keys, keyed by version, kept outside versioned files.</summary>
    public Dictionary<string, string> KeyEncryptionKeys { get; set; } = [];

    /// <summary>Days a retained private key is kept before the cleanup removes it.</summary>
    public int KeyRetentionDays { get; set; } = 30;

    /// <summary>Seconds a private key export token stays valid after issue.</summary>
    public int KeyExportTokenSeconds { get; set; } = 60;

    /// <summary>Hours between two key cleanup passes; clamped 1..168.</summary>
    public int KeyCleanupIntervalHours { get; set; } = 24;

    /// <summary>Rewrap stored keys with the current key ring once on startup.</summary>
    public bool RewrapOnStartup { get; set; } = true;

    /// <summary>
    /// Radici sotto le quali un deploy può scrivere file sul server. Un
    /// percorso fuori da questa allowlist viene rifiutato con 422.
    /// </summary>
    public string[] AllowedDeploymentRoots { get; set; } =
        ["/etc/haproxy", "/etc/nginx", "/etc/ssl"];
}
