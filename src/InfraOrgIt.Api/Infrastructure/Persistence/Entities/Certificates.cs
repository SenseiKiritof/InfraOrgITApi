namespace InfraOrgIt.Api.Infrastructure.Persistence.Entities;

/// <summary>
/// Canonical certificate inventory. Public certificate and chain live in the
/// versions; private key material is never stored.
/// </summary>
public sealed class Certificate : EntityBase
{
    public string Name { get; set; } = "";
    /// <summary>Discovered, Imported, Acme or Generated.</summary>
    public string Source { get; set; } = "Discovered";
    /// <summary>Valid, Expiring, Expired or Unknown.</summary>
    public string Status { get; set; } = "Unknown";
    public string Subject { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    /// <summary>SHA-256 of the DER encoding, lowercase hex.</summary>
    public string Thumbprint { get; set; } = "";
    public DateTime? NotBefore { get; set; }
    public DateTime? NotAfter { get; set; }
    /// <summary>DNS names separated by commas.</summary>
    public string SubjectAlternativeNames { get; set; } = "";
    /// <summary>RSA or ECDSA.</summary>
    public string KeyAlgorithm { get; set; } = "";
    public bool HasPrivateKey { get; set; }
    public string? Owner { get; set; }
    public string? Notes { get; set; }
    public bool AutoRenew { get; set; }
    public int RenewalDays { get; set; } = 30;
    public string? EnvironmentLabel { get; set; }
}

/// <summary>One public certificate and chain for a certificate record.</summary>
public sealed class CertificateVersion : EntityBase
{
    public int CertificateId { get; set; }
    /// <summary>Leaf PEM followed by the chain PEM blocks.</summary>
    public string Pem { get; set; } = "";
    public string Thumbprint { get; set; } = "";
    public DateTime? NotBefore { get; set; }
    public DateTime? NotAfter { get; set; }
    public string Issuer { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Source { get; set; } = "Discovered";
    public Certificate? Certificate { get; set; }
}

/// <summary>
/// Private key retained (encrypted) for redeploy and rollback, with a bounded
/// retention. The ciphertext is produced by the certificate key cipher.
/// </summary>
public sealed class CertificateKey : EntityBase
{
    public int CertificateId { get; set; }
    public int CertificateVersionId { get; set; }
    public string Ciphertext { get; set; } = "";
    public int KeyVersion { get; set; }
    public string Purpose { get; set; } = "Deploy";
    public DateTime? RetainUntil { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? LastAccessedAt { get; set; }
    public Certificate? Certificate { get; set; }
    public CertificateVersion? CertificateVersion { get; set; }
}

/// <summary>
/// Single-use token authorizing one private key export. Only the SHA-256 hash
/// is stored; the token itself is returned once to the caller and never logged.
/// </summary>
public sealed class CertificateKeyExportToken : EntityBase
{
    public int CertificateId { get; set; }
    public string UserName { get; set; } = "";
    /// <summary>SHA-256 of the token, lowercase hex.</summary>
    public string TokenHash { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
    public Certificate? Certificate { get; set; }
}

/// <summary>
/// One target configuration for a certificate deploy. HaproxyStorage uploads
/// the combined PEM to the Data Plane API; HaproxyPath and NginxPath are
/// reserved for the file-based transports.
/// </summary>
public sealed class CertificateDeployment : EntityBase
{
    public int CertificateId { get; set; }
    public int? CertificateVersionId { get; set; }
    /// <summary>HaproxyStorage, HaproxyPath or NginxPath.</summary>
    public string Kind { get; set; } = "HaproxyStorage";
    public int? HaproxyInstanceId { get; set; }
    public int? ServerId { get; set; }
    public string? Path { get; set; }
    public string? KeyPath { get; set; }
    public string? StorageName { get; set; }
    public string? ConfigPath { get; set; }
    /// <summary>Pending, Ok or Error.</summary>
    public string Status { get; set; } = "Pending";
    public string? LastError { get; set; }
    public DateTime? LastDeployedAt { get; set; }
    public string? LastDeployedBy { get; set; }
    public Certificate? Certificate { get; set; }
    public CertificateVersion? CertificateVersion { get; set; }
    public HaproxyInstance? HaproxyInstance { get; set; }
    public Server? Server { get; set; }
}

/// <summary>
/// Host and port whose served certificate is probed. The expected certificate
/// and the observed one are both links, so an unmanaged host is still tracked.
/// </summary>
public sealed class CertificateTarget : EntityBase
{
    public int? CertificateId { get; set; }
    public int? ServedCertificateId { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 443;
    /// <summary>ProxyRoute, ApplicationEnvironment, HaproxyRoute or Manual.</summary>
    public string Source { get; set; } = "Manual";
    public int? SourceServerId { get; set; }
    public int? ProviderEnvironmentId { get; set; }
    public string? EnvironmentLabel { get; set; }
    public int? ProxyRouteId { get; set; }
    public int? ApplicationEnvironmentId { get; set; }
    public int? HaproxyInstanceId { get; set; }
    /// <summary>Managed, Unmanaged, Mismatch or Unknown.</summary>
    public string MatchStatus { get; set; } = "Unknown";
    /// <summary>Ok, Expiring, Expired, Untrusted, HostnameMismatch, Unreachable, NoCertificate or Unknown.</summary>
    public string CheckStatus { get; set; } = "Unknown";
    public DateTime? LastCheckedAt { get; set; }
    public string? LastError { get; set; }
    public string? ServedThumbprint { get; set; }
    public string? ServedIssuer { get; set; }
    public DateTime? ServedNotBefore { get; set; }
    public DateTime? ServedNotAfter { get; set; }
    public string? ServedSubjectAlternativeNames { get; set; }
    public string? ServedPem { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime? LastSeenAt { get; set; }
    public Certificate? Certificate { get; set; }
    public Certificate? ServedCertificate { get; set; }
}

/// <summary>ACME account per directory and contact, with the encrypted account key.</summary>
public sealed class AcmeAccount : EntityBase
{
    public string DirectoryUrl { get; set; } = "";
    public string Email { get; set; } = "";
    public string EncryptedAccountKey { get; set; } = "";
    public int KeyVersion { get; set; }
}

/// <summary>One ACME order for a certificate, from creation to issuance.</summary>
public sealed class AcmeOrder : EntityBase
{
    public int CertificateId { get; set; }
    public int AcmeAccountId { get; set; }
    public string DirectoryUrl { get; set; } = "";
    public string Email { get; set; } = "";
    public string Domains { get; set; } = "";
    public string ChallengeType { get; set; } = "Dns01";
    public string Status { get; set; } = "Pending";
    public string? OrderUrl { get; set; }
    public string? EncryptedPrivateKey { get; set; }
    public int PrivateKeyKeyVersion { get; set; }
    public string? KeyAlgorithm { get; set; }
    public string? Error { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public Certificate? Certificate { get; set; }
    public AcmeAccount? AcmeAccount { get; set; }
}

/// <summary>DNS-01 challenge of an ACME order with the TXT record to publish.</summary>
public sealed class AcmeChallenge : EntityBase
{
    public int AcmeOrderId { get; set; }
    public string Domain { get; set; } = "";
    public string Type { get; set; } = "Dns01";
    public string Token { get; set; } = "";
    public string KeyAuthorization { get; set; } = "";
    public string TxtRecordName { get; set; } = "";
    public string TxtRecordValue { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public string? Error { get; set; }
}
