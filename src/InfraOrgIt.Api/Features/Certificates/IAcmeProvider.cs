namespace InfraOrgIt.Api.Features.Certificates;

public sealed record AcmeAccountMaterial(
    string DirectoryUrl,
    string Email,
    string AccountKeyPem);

public sealed record AcmeChallengeInfo(
    string Domain,
    string Type,
    string Token,
    string KeyAuthorization,
    string TxtRecordName,
    string TxtRecordValue);

public sealed record AcmeOrderCreated(
    string OrderUrl,
    string PrivateKeyPem,
    string KeyAlgorithm,
    IReadOnlyList<AcmeChallengeInfo> Challenges);

public sealed record AcmeIssuedCertificate(
    string CertificatePem,
    string PrivateKeyPem,
    string Subject,
    string Issuer,
    string SerialNumber,
    string Thumbprint,
    string SubjectAlternativeNames,
    string KeyAlgorithm,
    DateTime NotBefore,
    DateTime NotAfter);

public interface IAcmeProvider
{
    Task<string> EnsureAccountAsync(
        string directoryUrl,
        string email,
        string? existingAccountKeyPem,
        CancellationToken ct);

    Task<AcmeOrderCreated> CreateOrderAsync(
        string directoryUrl,
        string accountKeyPem,
        IReadOnlyList<string> domains,
        CancellationToken ct);

    Task<AcmeIssuedCertificate> ValidateAndIssueAsync(
        string directoryUrl,
        string accountKeyPem,
        string orderUrl,
        string privateKeyPem,
        IReadOnlyList<string> domains,
        CancellationToken ct);
}
