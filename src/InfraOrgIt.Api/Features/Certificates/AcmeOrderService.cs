using System.Security.Claims;
using InfraOrgIt.Api.BuildingBlocks.Audit;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

public sealed record AcmeOrderInput(
    int? CertificateId,
    IReadOnlyList<string> Domains,
    string? DirectoryUrl,
    string? Email,
    string? ChallengeType,
    bool? AutoRenew,
    int? RenewalDays,
    string? Environment,
    string? Owner,
    string? Notes);

public sealed record AcmeChallengeDto(
    int Id,
    string Domain,
    string Type,
    string Token,
    string KeyAuthorization,
    string TxtRecordName,
    string TxtRecordValue,
    string Status,
    string? Error);

public sealed record AcmeOrderDto(
    int Id,
    int CertificateId,
    string Domains,
    string DirectoryUrl,
    string ChallengeType,
    string Status,
    string? Error,
    DateTime CreatedAt,
    DateTime? CompletedAt,
    IReadOnlyList<AcmeChallengeDto> Challenges);

/// <summary>
/// ACME order lifecycle: account reuse, DNS-01 order creation with TXT records,
/// validation and issuance into the certificate inventory. Account and private
/// keys are only handled decrypted in memory and never logged.
/// </summary>
public sealed class AcmeOrderService(
    InfraOrgItDbContext db,
    IAcmeProvider provider,
    CertificateKeyCipher cipher,
    IAcmeChallengePublisher publisher,
    IOptions<AcmeOptions> options,
    IOptions<CertificateOptions> certificateOptions,
    IAuditService audit,
    ILogger<AcmeOrderService> logger)
{
    private const int MaxDomains = 100;

    public async Task<AcmeOrderDto> CreateAsync(
        AcmeOrderInput input,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        if (!cipher.CanEncrypt)
            throw Guard.Unprocessable(
                "Configurare Certificates:KeyEncryptionKeys per gestire gli account ACME.");

        var challengeType = string.IsNullOrWhiteSpace(input.ChallengeType)
            ? options.Value.ChallengeType
            : input.ChallengeType.Trim();
        if (!string.Equals(challengeType, "Dns01", StringComparison.OrdinalIgnoreCase))
            throw Guard.Unprocessable(
                "Il campo challengeType deve essere Dns01.");
        challengeType = "Dns01";

        var domains = NormalizeDomains(input.Domains, challengeType);

        var directoryUrl = (input.DirectoryUrl ?? options.Value.DirectoryUrl ?? "").Trim();
        if (directoryUrl.Length > 500)
            throw Guard.Unprocessable(
                "Il campo directoryUrl supera 500 caratteri.");
        if (!Uri.TryCreate(directoryUrl, UriKind.Absolute, out _))
            throw Guard.Unprocessable("Il campo directoryUrl non è un URI assoluto.");
        AcmeEndpointPolicy.EnsureDirectoryUrl(directoryUrl, options.Value);

        var email = (input.Email ?? options.Value.Email ?? "").Trim();
        if (email.Length == 0)
            throw Guard.Unprocessable(
                "Indicare un indirizzo email di contatto per l'account ACME.");
        if (email.Length > 200 || !IsValidEmail(email))
            throw Guard.Unprocessable(
                "L'indirizzo email di contatto non è valido.");

        var environment = Guard.OptionalText(input.Environment, "environment", 200);
        var owner = Guard.OptionalText(input.Owner, "owner", 200);
        var notes = Guard.OptionalText(input.Notes, "notes", 1000);
        var renewalDays = Guard.OptionalPositive(input.RenewalDays, "renewalDays");
        var domainsText = string.Join(",", domains);
        var sans = CertificateProbe.Clip(domainsText, 1000) ?? "";

        Certificate certificate;
        if (input.CertificateId is int certificateId)
        {
            certificate = await db.Certificates
                .FirstOrDefaultAsync(x => x.Id == certificateId, ct)
                ?? throw Guard.NotFound("Certificato", certificateId);
            if (!string.Equals(certificate.Source, "Acme", StringComparison.Ordinal))
                throw Guard.Unprocessable(
                    "L'ordine ACME può essere creato solo per certificati ACME.");

            certificate.SubjectAlternativeNames = sans;
            if (environment is not null) certificate.EnvironmentLabel = environment;
            if (owner is not null) certificate.Owner = owner;
            if (notes is not null) certificate.Notes = notes;
            if (input.AutoRenew is bool autoRenew) certificate.AutoRenew = autoRenew;
            if (renewalDays is int days) certificate.RenewalDays = days;
        }
        else
        {
            certificate = new Certificate
            {
                Name = domains[0],
                Source = "Acme",
                Status = "Unknown",
                SubjectAlternativeNames = sans,
                HasPrivateKey = false,
                AutoRenew = input.AutoRenew ?? false,
                RenewalDays = renewalDays ?? options.Value.RenewalDays
            };
            if (environment is not null) certificate.EnvironmentLabel = environment;
            if (owner is not null) certificate.Owner = owner;
            if (notes is not null) certificate.Notes = notes;
            db.Certificates.Add(certificate);
        }

        await db.SaveChangesAsync(ct);

        var account = await db.AcmeAccounts
            .FirstOrDefaultAsync(x => x.DirectoryUrl == directoryUrl && x.Email == email, ct);
        string accountKeyPem;
        if (account is null)
        {
            try
            {
                accountKeyPem = await provider.EnsureAccountAsync(
                    directoryUrl, email, null, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new ApiException(StatusCodes.Status502BadGateway, "acme_failed",
                    CertificateSecrets.Redact(exception.Message, 500)
                    ?? "Creazione account ACME fallita.", exception);
            }
            var (accountKey, accountKeyVersion) = cipher.Encrypt(accountKeyPem);
            account = new AcmeAccount
            {
                DirectoryUrl = directoryUrl,
                Email = email,
                EncryptedAccountKey = accountKey,
                KeyVersion = accountKeyVersion
            };
            db.AcmeAccounts.Add(account);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            accountKeyPem = cipher.Decrypt(account.EncryptedAccountKey, account.KeyVersion);
        }

        AcmeOrderCreated created;
        try
        {
            created = await provider.CreateOrderAsync(directoryUrl, accountKeyPem, domains, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new ApiException(StatusCodes.Status502BadGateway, "acme_failed",
                CertificateSecrets.Redact(exception.Message, 500)
                ?? "Creazione ordine ACME fallita.", exception);
        }

        var (privateKey, privateKeyVersion) = cipher.Encrypt(created.PrivateKeyPem);
        var order = new AcmeOrder
        {
            CertificateId = certificate.Id,
            AcmeAccountId = account.Id,
            DirectoryUrl = directoryUrl,
            Email = email,
            Domains = domainsText,
            ChallengeType = challengeType,
            Status = "Pending",
            OrderUrl = created.OrderUrl,
            EncryptedPrivateKey = privateKey,
            PrivateKeyKeyVersion = privateKeyVersion,
            KeyAlgorithm = created.KeyAlgorithm,
            LastAttemptAt = DateTime.UtcNow
        };
        db.AcmeOrders.Add(order);
        await db.SaveChangesAsync(ct);

        foreach (var challenge in created.Challenges)
        {
            db.AcmeChallenges.Add(new AcmeChallenge
            {
                AcmeOrderId = order.Id,
                Domain = challenge.Domain,
                Type = challenge.Type,
                Token = challenge.Token,
                KeyAuthorization = challenge.KeyAuthorization,
                TxtRecordName = challenge.TxtRecordName,
                TxtRecordValue = challenge.TxtRecordValue,
                Status = "Pending"
            });
        }

        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(
            AuditEntries.Change(user, "certificate.acme.order", "Certificate",
                certificate.Id,
                detail: new
                {
                    orderId = order.Id,
                    domains,
                    directoryUrl
                }),
            ct);

        if (options.Value.AutoValidate &&
            string.Equals(options.Value.Publisher, "Webhook", StringComparison.OrdinalIgnoreCase))
        {
            var challenges = await LoadChallengesAsync(order.Id, ct);
            foreach (var challenge in challenges)
                await publisher.PublishAsync(challenge, ct);

            return await ValidateCoreAsync(order.Id, user, ct);
        }

        var pending = await LoadChallengesAsync(order.Id, ct);
        return ToDto(order, pending);
    }

    public Task<AcmeOrderDto> ValidateAsync(
        int orderId,
        ClaimsPrincipal user,
        CancellationToken ct) =>
        ValidateCoreAsync(orderId, user, ct);

    public async Task<IReadOnlyList<AcmeOrderDto>> ListAsync(
        string? status,
        CancellationToken ct)
    {
        var query = db.AcmeOrders.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var filter = status.Trim();
            query = query.Where(x => x.Status == filter);
        }

        var orders = await query
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        if (orders.Count == 0) return [];

        var ids = orders.Select(x => x.Id).ToList();
        var challenges = await db.AcmeChallenges.AsNoTracking()
            .Where(x => ids.Contains(x.AcmeOrderId))
            .ToListAsync(ct);
        var byOrder = new Dictionary<int, IReadOnlyList<AcmeChallenge>>();
        foreach (var group in challenges.GroupBy(x => x.AcmeOrderId))
            byOrder[group.Key] = group.ToList();

        return orders
            .Select(x => ToDto(x, byOrder.TryGetValue(x.Id, out var list) ? list : []))
            .ToList();
    }

    public async Task<AcmeOrderDto> CancelAsync(
        int orderId,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var order = await db.AcmeOrders
            .FirstOrDefaultAsync(x => x.Id == orderId, ct)
            ?? throw Guard.NotFound("Ordine ACME", orderId);

        if (order.Status != "Completed")
        {
            order.Status = "Cancelled";
            // The order key is dropped on cancel: a cancelled order cannot be
            // validated anymore, a new one is required.
            order.EncryptedPrivateKey = null;
            order.PrivateKeyKeyVersion = 0;
            await db.SaveChangesAsync(ct);
        }

        await audit.RecordAsync(
            AuditEntries.Change(user, "certificate.acme.cancel", "Certificate",
                order.CertificateId,
                detail: new { orderId = order.Id, domains = order.Domains }),
            ct);

        var challenges = await LoadChallengesAsync(order.Id, ct);
        return ToDto(order, challenges);
    }

    private async Task<AcmeOrderDto> ValidateCoreAsync(
        int orderId,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var order = await db.AcmeOrders
            .Include(x => x.AcmeAccount)
            .Include(x => x.Certificate)
            .FirstOrDefaultAsync(x => x.Id == orderId, ct)
            ?? throw Guard.NotFound("Ordine ACME", orderId);

        var challenges = await LoadChallengesAsync(order.Id, ct);
        if (order.Status == "Completed")
            return ToDto(order, challenges);

        var certificate = order.Certificate
            ?? await db.Certificates.FirstOrDefaultAsync(x => x.Id == order.CertificateId, ct)
            ?? throw Guard.Unprocessable(
                "Il certificato dell'ordine ACME non è più disponibile.");

        if (order.AcmeAccount is null ||
            string.IsNullOrWhiteSpace(order.OrderUrl) ||
            string.IsNullOrWhiteSpace(order.EncryptedPrivateKey))
            throw Guard.Unprocessable(
                "L'ordine ACME non ha i dati necessari per la validazione.");

        var domains = order.Domains
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var accountKeyPem = cipher.Decrypt(
            order.AcmeAccount.EncryptedAccountKey, order.AcmeAccount.KeyVersion);
        var privateKeyPem = cipher.Decrypt(
            order.EncryptedPrivateKey, order.PrivateKeyKeyVersion);

        AcmeIssuedCertificate issued;
        try
        {
            issued = await provider.ValidateAndIssueAsync(
                order.DirectoryUrl, accountKeyPem, order.OrderUrl, privateKeyPem,
                domains, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var failedAt = DateTime.UtcNow;
            var error = CertificateSecrets.Redact(exception.Message, 500)
                        ?? "Validazione ACME fallita.";
            order.Status = "Error";
            order.Error = error;
            order.LastAttemptAt = failedAt;
            // A failed order retires its key too: the retry needs a new order.
            order.EncryptedPrivateKey = null;
            order.PrivateKeyKeyVersion = 0;
            foreach (var challenge in challenges)
            {
                challenge.Error = error;
                if (challenge.Status != "Valid") challenge.Status = "Invalid";
            }

            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(
                AuditEntries.Change(user, "certificate.acme.issue", "Certificate",
                    certificate.Id,
                    detail: new { orderId = order.Id, result = "Error", error }),
                ct);

            throw new ApiException(StatusCodes.Status502BadGateway, "acme_failed",
                error, exception);
        }

        var now = DateTime.UtcNow;
        var version = await db.CertificateVersions
            .FirstOrDefaultAsync(x => x.CertificateId == certificate.Id &&
                                      x.Thumbprint == issued.Thumbprint, ct);
        if (version is null)
        {
            version = new CertificateVersion
            {
                CertificateId = certificate.Id,
                Pem = issued.CertificatePem,
                Thumbprint = issued.Thumbprint,
                NotBefore = issued.NotBefore,
                NotAfter = issued.NotAfter,
                Issuer = CertificateProbe.Clip(issued.Issuer, 500) ?? "",
                Subject = CertificateProbe.Clip(issued.Subject, 500) ?? "",
                Source = "Acme"
            };
            db.CertificateVersions.Add(version);
            await db.SaveChangesAsync(ct);
        }

        var (keyCiphertext, keyVersion) = cipher.Encrypt(issued.PrivateKeyPem);
        var storedKey = await db.CertificateKeys
            .FirstOrDefaultAsync(x => x.CertificateVersionId == version.Id &&
                                      x.Purpose == "Deploy", ct);
        if (storedKey is null)
        {
            storedKey = new CertificateKey
            {
                CertificateId = certificate.Id,
                CertificateVersionId = version.Id,
                Purpose = "Deploy"
            };
            db.CertificateKeys.Add(storedKey);
        }

        storedKey.Ciphertext = keyCiphertext;
        storedKey.KeyVersion = keyVersion;
        storedKey.RetainUntil = now.AddDays(
            Math.Max(certificateOptions.Value.KeyRetentionDays, 1));
        storedKey.CreatedBy = user.Identity?.Name;

        certificate.Source = "Acme";
        certificate.Status = CertificateProbe.CertificateStatus(
            issued.NotAfter, now, certificateOptions.Value.ExpiryWarningDays);
        certificate.Subject = CertificateProbe.Clip(issued.Subject, 500) ?? "";
        certificate.Issuer = CertificateProbe.Clip(issued.Issuer, 500) ?? "";
        certificate.SerialNumber = CertificateProbe.Clip(issued.SerialNumber, 100) ?? "";
        certificate.Thumbprint = issued.Thumbprint;
        certificate.NotBefore = issued.NotBefore;
        certificate.NotAfter = issued.NotAfter;
        certificate.SubjectAlternativeNames =
            CertificateProbe.Clip(issued.SubjectAlternativeNames, 1000) ?? "";
        certificate.KeyAlgorithm = CertificateProbe.Clip(issued.KeyAlgorithm, 20) ?? "";
        certificate.HasPrivateKey = true;

        order.Status = "Completed";
        order.CompletedAt = now;
        order.LastAttemptAt = now;
        order.Error = null;
        // The key already lives encrypted in CertificateKeys when issued.
        order.EncryptedPrivateKey = null;
        order.PrivateKeyKeyVersion = 0;
        foreach (var challenge in challenges)
        {
            challenge.Status = "Valid";
            challenge.Error = null;
        }

        await db.SaveChangesAsync(ct);

        foreach (var challenge in challenges)
        {
            try
            {
                await publisher.CleanupAsync(challenge, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The certificate is already issued: a failed TXT cleanup must
                // not turn the order into an error.
                logger.LogWarning(exception,
                    "Pulizia del record TXT del challenge per {Domain} non riuscita (ordine {OrderId}).",
                    challenge.Domain, order.Id);
            }
        }

        await audit.RecordAsync(
            AuditEntries.Change(user, "certificate.acme.issue", "Certificate",
                certificate.Id,
                detail: new
                {
                    orderId = order.Id,
                    thumbprint = issued.Thumbprint,
                    domains
                }),
            ct);

        return ToDto(order, challenges);
    }

    private async Task<IReadOnlyList<AcmeChallenge>> LoadChallengesAsync(
        int orderId,
        CancellationToken ct) =>
        await db.AcmeChallenges
            .Where(x => x.AcmeOrderId == orderId)
            .OrderBy(x => x.Id)
            .ToListAsync(ct);

    /// <summary>
    /// Simple contact address check: a single '@', non-empty local and domain
    /// parts, a dot in the domain and no whitespace.
    /// </summary>
    public static bool IsValidEmail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var email = value.Trim();
        if (email.Length is < 3 or > 254) return false;
        if (email.Any(char.IsWhiteSpace)) return false;
        var at = email.IndexOf('@');
        if (at <= 0 || at != email.LastIndexOf('@')) return false;
        var domain = email[(at + 1)..];
        return domain.Length > 2 &&
               domain.Contains('.') &&
               !domain.StartsWith('.') &&
               !domain.EndsWith('.');
    }

    private static IReadOnlyList<string> NormalizeDomains(
        IReadOnlyList<string>? values,
        string challengeType)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in values ?? [])
        {
            var value = raw?.Trim().TrimEnd('.').ToLowerInvariant() ?? "";
            if (value.Length == 0) continue;

            var wildcard = value.StartsWith("*.", StringComparison.Ordinal);
            if (wildcard && challengeType != "Dns01")
                throw Guard.Unprocessable(
                    "I domini wildcard richiedono la validazione Dns01.");

            var host = CertificateProbe.NormalizeHost(wildcard ? value[2..] : value);
            if (host is null)
                throw Guard.Unprocessable($"Il dominio {raw} non è valido.");

            var domain = wildcard ? "*." + host : host;
            if (seen.Add(domain)) result.Add(domain);
        }

        if (result.Count == 0)
            throw Guard.Unprocessable("Indicare almeno un dominio da certificare.");
        if (result.Count > MaxDomains)
            throw Guard.Unprocessable(
                $"Un ordine ACME può contenere al massimo {MaxDomains} domini.");
        if (string.Join(",", result).Length > 1000)
            throw Guard.Unprocessable(
                "L'elenco dei domini supera i 1000 caratteri.");
        return result;
    }

    private static AcmeOrderDto ToDto(
        AcmeOrder order,
        IReadOnlyList<AcmeChallenge> challenges) =>
        new(order.Id,
            order.CertificateId,
            order.Domains,
            order.DirectoryUrl,
            order.ChallengeType,
            order.Status,
            order.Error,
            order.CreatedAt,
            order.CompletedAt,
            challenges
                .Select(x => new AcmeChallengeDto(
                    x.Id, x.Domain, x.Type, x.Token, x.KeyAuthorization,
                    x.TxtRecordName, x.TxtRecordValue, x.Status, x.Error))
                .ToList());
}
