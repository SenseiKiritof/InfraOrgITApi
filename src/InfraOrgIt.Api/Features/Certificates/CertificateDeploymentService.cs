using System.Security.Claims;
using InfraOrgIt.Api.BuildingBlocks.Audit;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.Features.Certificates;

public interface ICertificateDeploymentExecutor
{
    Task<CertificateDeployment> ExecuteAsync(
        CertificateDeployment deployment,
        ClaimsPrincipal user,
        CancellationToken ct);
}

/// <summary>
/// Runs a certificate deploy. HaproxyStorage uploads the combined PEM (leaf,
/// private key, chain) to the HAProxy Data Plane API storage with replace
/// semantics. Key material is decrypted only in memory and never logged.
/// </summary>
public sealed class CertificateDeploymentService(
    InfraOrgItDbContext db,
    CertificateKeyCipher cipher,
    HaproxyClientFactory factory,
    HaproxyClientCache cache,
    ICertificateProbe probe,
    IAuditService audit) : ICertificateDeploymentExecutor
{
    public async Task<CertificateDeployment> ExecuteAsync(
        CertificateDeployment deployment,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Id == deployment.CertificateId, ct)
            ?? throw Guard.NotFound("Certificato", deployment.CertificateId);

        var instance = await db.HaproxyInstances
            .Include(x => x.Server)
            .FirstOrDefaultAsync(x => x.Id == deployment.HaproxyInstanceId, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", deployment.HaproxyInstanceId ?? 0);
        var server = instance.Server
            ?? throw Guard.Unprocessable(
                "Il server dell'istanza HAProxy non è disponibile.");

        var now = DateTime.UtcNow;
        var version = await db.CertificateVersions
            .Where(x => x.CertificateId == certificate.Id)
            .OrderBy(x => x.NotAfter == null ? 1 : 0)
            .ThenByDescending(x => x.NotAfter)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct)
            ?? throw Guard.Unprocessable(
                "Nessuna versione del certificato da distribuire.");

        var parsed = CertificateProbe.ParsePem(version.Pem);
        foreach (var item in parsed) item.Dispose();
        if (parsed.Count == 0)
            throw Guard.Unprocessable(
                "Il PEM del certificato non è leggibile.");

        var key = await db.CertificateKeys
            .Where(x => x.CertificateId == certificate.Id &&
                        (x.RetainUntil == null || x.RetainUntil > now))
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.CertificateVersion!.NotAfter)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct)
            ?? throw Guard.Unprocessable(
                "Chiave privata non disponibile per il deploy.");

        var privateKeyPem = cipher.Decrypt(key.Ciphertext, key.KeyVersion);
        key.LastAccessedAt = now;

        var combinedPem = BuildCombinedPem(version.Pem, privateKeyPem);
        var storageName = string.IsNullOrWhiteSpace(deployment.StorageName)
            ? certificate.Name
            : deployment.StorageName;

        try
        {
            await using var client = await factory.CreateAsync(instance, server, ct);
            await client.UploadOrReplaceCertificateAsync(storageName, combinedPem, ct);
            await cache.InvalidateAsync(instance.Id);

            deployment.CertificateVersionId = version.Id;
            var (verification, warning) = await VerifyServedAsync(
                certificate, instance.Id, ct);
            deployment.Status = verification;
            deployment.LastError = warning;

            deployment.LastDeployedAt = DateTime.UtcNow;
            deployment.LastDeployedBy = user.Identity?.Name;
            await db.SaveChangesAsync(ct);

            await audit.RecordAsync(AuditEntries.Change(
                user, "certificate.deploy", "Certificate", certificate.Id,
                serverId: instance.ServerId,
                detail: new
                {
                    kind = "HaproxyStorage",
                    instance = instance.Name,
                    storageName,
                    result = deployment.Status,
                    warning = deployment.LastError
                }), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            deployment.Status = "Error";
            deployment.LastError = CertificateProbe.Clip(exception.Message, 500);
            await db.SaveChangesAsync(ct);

            await audit.RecordAsync(AuditEntries.Change(
                user, "certificate.deploy", "Certificate", certificate.Id,
                serverId: instance.ServerId,
                detail: new
                {
                    kind = "HaproxyStorage",
                    instance = instance.Name,
                    storageName,
                    result = "Error",
                    error = deployment.LastError
                }), ct);

            throw new ApiException(
                StatusCodes.Status502BadGateway, "deploy_failed",
                $"Deploy su HAProxy non riuscito: {exception.Message}", exception);
        }

        return deployment;
    }

    private async Task<(string Status, string? Warning)> VerifyServedAsync(
        Certificate certificate,
        int instanceId,
        CancellationToken ct)
    {
        var hosts = (certificate.SubjectAlternativeNames ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(CertificateProbe.NormalizeHost)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hosts.Count == 0) return ("Ok", null);

        var target = await db.CertificateTargets.AsNoTracking()
            .Where(x => x.IsActive && x.HaproxyInstanceId == instanceId)
            .Where(x => hosts.Contains(x.Host))
            .OrderBy(x => x.Id)
            .FirstOrDefaultAsync(ct);
        if (target is null) return ("Ok", null);

        try
        {
            var result = await probe.ProbeAsync(target, ct);
            if (!result.Reached)
                return ("Ok", "Certificato caricato; verifica TLS non riuscita: " +
                    (result.Error ?? "host non raggiungibile."));
            if (result.Thumbprint is null)
                return ("Ok", "Certificato caricato; nessun certificato servito rilevato.");
            return string.Equals(
                result.Thumbprint, certificate.Thumbprint,
                StringComparison.OrdinalIgnoreCase)
                ? ("Verified", null)
                : ("Mismatch",
                    "L'host serve un certificato diverso da quello caricato.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ("Ok", CertificateProbe.Clip(
                "Verifica TLS non riuscita: " + exception.Message, 500));
        }
    }

    /// <summary>
    /// Combines leaf certificate, private key and chain in the order HAProxy
    /// expects for a combined PEM storage file.
    /// </summary>
    public static string BuildCombinedPem(string publicPem, string privateKeyPem)
    {
        var blocks = CertificateProbe.ExtractPemBlocks(publicPem);
        if (blocks.Count == 0)
            throw Guard.Unprocessable("Il PEM del certificato non è leggibile.");

        var key = CertificateKeyMaterial.ExtractPrivateKeyPem(privateKeyPem)
            ?? throw Guard.Unprocessable(
                "Chiave privata non disponibile per il deploy.");

        var parts = new List<string> { blocks[0], key };
        parts.AddRange(blocks.Skip(1));
        return string.Join('\n', parts) + "\n";
    }
}
