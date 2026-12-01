namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// ACME issuance settings. Defaults point at Let's Encrypt production; the
/// section is optional in appsettings.
/// </summary>
public sealed class AcmeOptions
{
    public const string SectionName = "Certificates:Acme";

    public string? DirectoryUrl { get; set; } =
        "https://acme-v02.api.letsencrypt.org/directory";

    /// <summary>Accept a non-HTTPS directory URL; off against downgrade.</summary>
    public bool AllowInsecureDirectory { get; set; }

    /// <summary>Accept a directory URL pointing at a local address (loopback or link-local).</summary>
    public bool AllowLocalDirectory { get; set; }

    /// <summary>Hosts the directory URL may point to; empty means any HTTPS host.</summary>
    public string[] AllowedDirectoryHosts { get; set; } = [];

    public string? Email { get; set; }

    /// <summary>Dns01 only for now.</summary>
    public string ChallengeType { get; set; } = "Dns01";

    /// <summary>Manual or Webhook.</summary>
    public string Publisher { get; set; } = "Manual";

    public string? WebhookUrl { get; set; }

    /// <summary>Accept a non-HTTPS webhook URL; off against downgrade.</summary>
    public bool AllowInsecureWebhook { get; set; }

    /// <summary>Hosts the webhook URL may point to; empty means any HTTPS host.</summary>
    public string[] AllowedWebhookHosts { get; set; } = [];

    public string? WebhookToken { get; set; }

    /// <summary>Trigger challenge validation as soon as the TXT record is published.</summary>
    public bool AutoValidate { get; set; }

    /// <summary>Seconds to wait for the ACME order to leave the pending state.</summary>
    public int ValidationTimeoutSeconds { get; set; } = 60;

    /// <summary>Days before expiry that make a certificate eligible for renewal.</summary>
    public int RenewalDays { get; set; } = 30;

    /// <summary>Automatic renewal of the eligible ACME certificates.</summary>
    public bool RenewalEnabled { get; set; } = true;

    /// <summary>Hours between two automatic renewal passes.</summary>
    public int RenewalIntervalHours { get; set; } = 24;
}
