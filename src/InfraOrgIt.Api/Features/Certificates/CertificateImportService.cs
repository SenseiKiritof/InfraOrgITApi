using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// What an import carries, independent of the transport. The certificate page
/// reads it from a multipart form, the HAProxy tab parses a PEM upload, and
/// both call <see cref="CertificateImportService.ImportAsync"/> with this
/// record.
/// </summary>
public sealed record CertificateImportRequest(
    string CombinedPem,
    string? PrivateKeyPem = null,
    string? Name = null,
    string? Host = null,
    int? Port = null,
    string? Environment = null,
    string? Owner = null,
    string? Notes = null,
    bool? AutoRenew = null,
    int? RenewalDays = null);

public sealed record CertificateImportResult(
    Certificate Certificate,
    CertificateVersion Version,
    bool CreatedCertificate);

/// <summary>
/// The one CRUD path for the certificate catalogue. Both the certificate page
/// and the HAProxy tab import through here, so a certificate brought in from
/// either side is the same record with the same version, key and target
/// semantics.
///
/// This service owns the catalogue only. Reaching a node (HAProxy storage, SFTP,
/// reload) is <see cref="CertificateDeploymentService"/>'s job; the caller wires
/// the two together.
/// </summary>
public sealed class CertificateImportService(
    InfraOrgItDbContext db,
    CertificateKeyCipher cipher,
    IOptions<CertificateOptions> options)
{
    /// <summary>
    /// The catalogue record an import will write to, before writing anything.
    ///
    /// ImportAsync matches by the thumbprint of the incoming PEM, so a new
    /// certificate creates a new record and only a re-import of the same
    /// material lands on an existing one. A caller that must check rights over
    /// that record asks here and acts on the same answer.
    ///
    /// A certificate already deployed to this instance under the same storage
    /// name is the record a replace touches: the new PEM carries a new
    /// thumbprint, which would otherwise resolve to nothing and skip the check.
    /// </summary>
    public async Task<int?> ResolveTargetCertificateIdAsync(
        CertificateImportRequest request,
        CancellationToken ct)
    {
        var thumbprint = ThumbprintOf(request.CombinedPem);
        if (thumbprint is null) return null;
        return await db.Certificates.AsNoTracking()
            .Where(x => x.Thumbprint == thumbprint)
            .Select(x => (int?)x.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>SHA-256 of the leaf in a PEM, or null when it does not parse.</summary>
    public static string? ThumbprintOf(string? pem)
    {
        var allPem = pem ?? "";
        if (string.IsNullOrWhiteSpace(allPem) ||
            CertificateProbe.ExtractPemBlocks(allPem).Count == 0)
            return null;
        var certificates = CertificateProbe.ParsePem(allPem);
        if (certificates.Count == 0) return null;
        try
        {
            return CertificateProbe.ThumbprintOf(certificates[0]);
        }
        finally
        {
            foreach (var item in certificates) item.Dispose();
        }
    }

    public async Task<CertificateImportResult> ImportAsync(
        CertificateImportRequest request,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var allPem = request.CombinedPem ?? "";
        if (string.IsNullOrWhiteSpace(allPem) ||
            CertificateProbe.ExtractPemBlocks(allPem).Count == 0)
            throw Guard.Unprocessable("Il PEM non contiene un certificato.");

        var certificates = CertificateProbe.ParsePem(allPem);
        if (certificates.Count == 0)
            throw Guard.Unprocessable("Il PEM non è un certificato leggibile.");

        var keyPem = CertificateKeyMaterial.ExtractPrivateKeyPem(
                          request.PrivateKeyPem ?? "") ??
                     CertificateKeyMaterial.ExtractPrivateKeyPem(allPem);

        string? storedKeyPem = null;
        if (keyPem is not null)
        {
            if (!cipher.CanEncrypt)
                throw Guard.Unprocessable(
                    "Configurare Certificates:KeyEncryptionKeys per conservare la chiave privata.");
            if (!CertificateKeyMaterial.TryCreateWithKey(
                    CertificateKeyMaterial.PublicPem(certificates), keyPem,
                    out var withKey, out var keyError))
                throw Guard.Unprocessable(keyError ?? "Chiave privata non valida.");
            try
            {
                storedKeyPem = CertificateKeyMaterial.ExportPrivateKeyPem(withKey!);
            }
            finally
            {
                withKey?.Dispose();
            }
        }

        var hasKey = storedKeyPem is not null;
        var leaf = certificates[0];
        var thumbprint = CertificateProbe.ThumbprintOf(leaf);
        var now = DateTime.UtcNow;
        var warningDays = options.Value.ExpiryWarningDays;

        var name = CertificateNames.Optional(request.Name ?? "");
        var host = CertificateProbe.NormalizeHost(request.Host ?? "");
        var port = request.Port is int parsedPort
            ? Guard.Port(parsedPort, "port")
            : 443;
        var environment = Guard.OptionalText(
            request.Environment, "environment", 200);
        var owner = Guard.OptionalText(request.Owner, "owner", 200);
        var notes = Guard.OptionalText(request.Notes, "notes", 1000);
        var autoRenew = request.AutoRenew;
        var renewalDays = request.RenewalDays;

        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Thumbprint == thumbprint, ct);
        var created = certificate is null;

        if (certificate is null)
        {
            certificate = new Certificate
            {
                Name = name ??
                    CertificateNames.Sanitized(CertificateName(leaf)) ??
                    host ?? "Certificato",
                Source = "Imported",
                Status = CertificateProbe.CertificateStatus(
                    leaf.NotAfter.ToUniversalTime(), now, warningDays),
                Subject = CertificateProbe.Clip(leaf.Subject, 500) ?? "",
                Issuer = CertificateProbe.Clip(leaf.Issuer, 500) ?? "",
                SerialNumber = CertificateProbe.Clip(leaf.SerialNumber, 100) ?? "",
                Thumbprint = thumbprint,
                NotBefore = leaf.NotBefore.ToUniversalTime(),
                NotAfter = leaf.NotAfter.ToUniversalTime(),
                SubjectAlternativeNames =
                    CertificateProbe.Clip(CertificateProbe.DnsNames(leaf), 1000) ?? "",
                KeyAlgorithm = CertificateProbe.KeyAlgorithmOf(leaf),
                HasPrivateKey = hasKey,
                EnvironmentLabel = environment,
                RenewalDays = renewalDays ?? 30
            };
            if (owner is not null) certificate.Owner = owner;
            if (notes is not null) certificate.Notes = notes;
            if (autoRenew is not null) certificate.AutoRenew = autoRenew.Value;
            db.Certificates.Add(certificate);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            if (certificate.Source == "Discovered")
                certificate.Source = "Imported";
            if (owner is not null) certificate.Owner = owner;
            if (notes is not null) certificate.Notes = notes;
            if (autoRenew is not null) certificate.AutoRenew = autoRenew.Value;
            if (renewalDays is not null) certificate.RenewalDays = renewalDays.Value;
            // The flag only ever moves up: a record that has a key keeps it.
            if (hasKey) certificate.HasPrivateKey = true;
            await db.SaveChangesAsync(ct);
        }

        var version = await db.CertificateVersions
            .FirstOrDefaultAsync(x => x.CertificateId == certificate.Id &&
                                      x.Thumbprint == thumbprint, ct);
        if (version is null)
        {
            version = new CertificateVersion
            {
                CertificateId = certificate.Id,
                Pem = CertificateKeyMaterial.PublicPem(certificates),
                Thumbprint = thumbprint,
                NotBefore = leaf.NotBefore.ToUniversalTime(),
                NotAfter = leaf.NotAfter.ToUniversalTime(),
                Issuer = CertificateProbe.Clip(leaf.Issuer, 500) ?? "",
                Subject = CertificateProbe.Clip(leaf.Subject, 500) ?? "",
                Source = certificate.Source
            };
            db.CertificateVersions.Add(version);
            await db.SaveChangesAsync(ct);
        }

        if (hasKey)
        {
            var (ciphertext, keyVersion) = cipher.Encrypt(storedKeyPem!);
            var stored = await db.CertificateKeys.FirstOrDefaultAsync(
                x => x.CertificateVersionId == version.Id &&
                     x.Purpose == "Deploy", ct);
            if (stored is null)
            {
                stored = new CertificateKey
                {
                    CertificateId = certificate.Id,
                    CertificateVersionId = version.Id,
                    Purpose = "Deploy"
                };
                db.CertificateKeys.Add(stored);
            }

            stored.Ciphertext = ciphertext;
            stored.KeyVersion = keyVersion;
            stored.RetainUntil = now.AddDays(
                Math.Max(options.Value.KeyRetentionDays, 1));
            stored.CreatedBy = user.Identity?.Name;
            await db.SaveChangesAsync(ct);
        }

        if (host is not null)
        {
            var target = await db.CertificateTargets
                .FirstOrDefaultAsync(x => x.Host == host && x.Port == port, ct);
            if (target is null)
            {
                target = new CertificateTarget
                {
                    Host = host,
                    Port = port,
                    Source = "Manual",
                    EnvironmentLabel = environment
                };
                db.CertificateTargets.Add(target);
            }

            target.CertificateId = certificate.Id;
            target.MatchStatus = MatchStatusFor(target);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            var names = CertificateProbe.DnsNames(leaf)?
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(CertificateProbe.NormalizeHost)
                .OfType<string>()
                .ToList() ?? [];
            List<CertificateTarget> targets = names.Count == 0
                ? []
                : await db.CertificateTargets
                    .Where(x => x.IsActive && names.Contains(x.Host))
                    .ToListAsync(ct);
            if (targets.Count == 0 && names.Count > 0)
            {
                var createdTarget = new CertificateTarget
                {
                    Host = names[0],
                    Port = 443,
                    Source = "Manual",
                    EnvironmentLabel = environment
                };
                db.CertificateTargets.Add(createdTarget);
                targets = [createdTarget];
            }

            foreach (var target in targets)
            {
                target.CertificateId = certificate.Id;
                target.MatchStatus = MatchStatusFor(target);
            }

            await db.SaveChangesAsync(ct);
        }

        return new CertificateImportResult(certificate, version, created);
    }

    /// <summary>Same rule the endpoint has always used.</summary>
    private static string MatchStatusFor(CertificateTarget target)
    {
        if (target.ServedCertificateId is null) return "Unknown";
        return target.ServedCertificateId == target.CertificateId
            ? "Managed"
            : "Mismatch";
    }

    /// <summary>Common name of the leaf, falling back to the DNS name.</summary>
    private static string? CertificateName(X509Certificate2 leaf)
    {
        var commonName = leaf.GetNameInfo(X509NameType.SimpleName, false);
        return string.IsNullOrWhiteSpace(commonName) ? null : commonName.Trim();
    }
}
