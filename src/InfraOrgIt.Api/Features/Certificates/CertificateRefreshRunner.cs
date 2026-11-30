using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Full probe pass: rebuilds the targets, probes every active host and stores
/// the served certificate. A second pass is skipped while one is running.
/// </summary>
public sealed class CertificateRefreshRunner(
    IServiceScopeFactory scopes,
    IOptions<CertificateOptions> options,
    ILogger<CertificateRefreshRunner> logger)
{
    private int running;

    public async Task RunAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref running, 1) == 1) return;
        try
        {
            await RunCoreAsync(ct);
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
        }
    }

    /// <summary>
    /// Starts a pass in the background for the manual refresh endpoint; keeps
    /// the request free. Returns false when a pass is already running.
    /// </summary>
    public bool Start()
    {
        if (Interlocked.CompareExchange(ref running, 1, 0) == 1) return false;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunCoreAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception,
                    "Sonda TLS manuale dei certificati non riuscita");
            }
            finally
            {
                Interlocked.Exchange(ref running, 0);
            }
        });
        return true;
    }

    private async Task RunCoreAsync(CancellationToken ct)
    {
        var settings = options.Value;

        using (var scope = scopes.CreateScope())
        {
            var inventory = scope.ServiceProvider
                .GetRequiredService<CertificateInventoryService>();
            await inventory.SyncAsync(ct);
        }

        List<int> targetIds;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            targetIds = await db.CertificateTargets.AsNoTracking()
                .Where(x => x.IsActive)
                .Select(x => x.Id)
                .ToListAsync(ct);
        }

        using var semaphore = new SemaphoreSlim(
            Math.Clamp(settings.Concurrency, 1, 32));
        await Task.WhenAll(targetIds.Select(async id =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                await RefreshTargetAsync(id, settings, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // host shutting down
            }
            catch (Exception exception)
            {
                logger.LogInformation(exception,
                    "Sonda TLS del target {TargetId} non riuscita", id);
            }
            finally
            {
                semaphore.Release();
            }
        }));

        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var now = DateTime.UtcNow;
            var removed = await db.CertificateKeys
                .Where(x => x.RetainUntil != null && x.RetainUntil < now)
                .ExecuteDeleteAsync(ct);
            if (removed > 0)
                logger.LogInformation(
                    "Rimosse {Count} chiavi private certificato scadute", removed);
        }
    }

    private async Task RefreshTargetAsync(
        int targetId,
        CertificateOptions settings,
        CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var target = await db.CertificateTargets
            .SingleOrDefaultAsync(x => x.Id == targetId, ct);
        if (target is null || !target.IsActive) return;

        var probe = scope.ServiceProvider.GetRequiredService<ICertificateProbe>();
        CertificateProbeResult result;
        try
        {
            result = await probe.ProbeAsync(target, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            result = new CertificateProbeResult(
                false, CertificateProbe.Clip(exception.Message, 500), null,
                null, null, null, null, null, null, null, null, false, false);
        }

        var now = DateTime.UtcNow;
        target.LastCheckedAt = now;
        target.CheckStatus = CertificateProbe.EvaluateStatus(
            result, now, settings.ExpiryWarningDays, settings.ExpiryCriticalDays);
        target.LastError = result.Reached
            ? null
            : CertificateProbe.Clip(result.Error, 500);

        if (!result.Reached)
        {
            target.MatchStatus = "Unknown";
            await db.SaveChangesAsync(ct);
            return;
        }

        target.LastSeenAt = now;
        target.ServedThumbprint = CertificateProbe.Clip(result.Thumbprint, 64);
        target.ServedIssuer = CertificateProbe.Clip(result.Issuer, 500);
        target.ServedNotBefore = result.NotBefore;
        target.ServedNotAfter = result.NotAfter;
        target.ServedSubjectAlternativeNames =
            CertificateProbe.Clip(result.SubjectAlternativeNames, 1000);
        target.ServedPem = result.Pem;

        if (result.Pem is null || result.Thumbprint is null)
        {
            target.ServedCertificateId = null;
            target.MatchStatus = MatchStatusFor(target);
            await db.SaveChangesAsync(ct);
            return;
        }

        var certificate = await UpsertCertificateAsync(
            db, result, target, now, settings, ct);
        await db.SaveChangesAsync(ct);
        target.ServedCertificateId = certificate.Id;
        target.MatchStatus = MatchStatusFor(target);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<Certificate> UpsertCertificateAsync(
        InfraOrgItDbContext db,
        CertificateProbeResult result,
        CertificateTarget target,
        DateTime now,
        CertificateOptions settings,
        CancellationToken ct)
    {
        var thumbprint = result.Thumbprint!;
        var status = CertificateProbe.CertificateStatus(
            result.NotAfter, now, settings.ExpiryWarningDays);
        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Thumbprint == thumbprint, ct);

        if (certificate is null)
        {
            certificate = new Certificate
            {
                Name = NameFor(result, target),
                Source = "Discovered",
                Status = status,
                Subject = CertificateProbe.Clip(result.Subject, 500) ?? "",
                Issuer = CertificateProbe.Clip(result.Issuer, 500) ?? "",
                SerialNumber = CertificateProbe.Clip(result.SerialNumber, 100) ?? "",
                Thumbprint = thumbprint,
                NotBefore = result.NotBefore,
                NotAfter = result.NotAfter,
                SubjectAlternativeNames =
                    CertificateProbe.Clip(result.SubjectAlternativeNames, 1000) ?? "",
                KeyAlgorithm = CertificateProbe.Clip(result.KeyAlgorithm, 20) ?? "",
                EnvironmentLabel =
                    CertificateProbe.Clip(target.EnvironmentLabel, 200)
            };
            db.Certificates.Add(certificate);
        }
        else
        {
            // Source, owner, notes and the renewal flags belong to the management
            // workflow: discovery only refreshes the observed metadata.
            certificate.Status = status;
            certificate.Subject =
                CertificateProbe.Clip(result.Subject, 500) ?? certificate.Subject;
            certificate.Issuer =
                CertificateProbe.Clip(result.Issuer, 500) ?? certificate.Issuer;
            certificate.SerialNumber =
                CertificateProbe.Clip(result.SerialNumber, 100) ??
                certificate.SerialNumber;
            certificate.NotBefore = result.NotBefore ?? certificate.NotBefore;
            certificate.NotAfter = result.NotAfter ?? certificate.NotAfter;
            certificate.SubjectAlternativeNames =
                CertificateProbe.Clip(result.SubjectAlternativeNames, 1000) ??
                certificate.SubjectAlternativeNames;
            certificate.KeyAlgorithm =
                CertificateProbe.Clip(result.KeyAlgorithm, 20) ??
                certificate.KeyAlgorithm;
            certificate.EnvironmentLabel ??=
                CertificateProbe.Clip(target.EnvironmentLabel, 200);
        }

        await db.SaveChangesAsync(ct);

        var versionExists = await db.CertificateVersions
            .AnyAsync(x => x.CertificateId == certificate.Id &&
                           x.Thumbprint == thumbprint, ct);
        if (!versionExists && result.Pem is not null)
        {
            db.CertificateVersions.Add(new CertificateVersion
            {
                CertificateId = certificate.Id,
                Pem = result.Pem,
                Thumbprint = thumbprint,
                NotBefore = result.NotBefore,
                NotAfter = result.NotAfter,
                Issuer = CertificateProbe.Clip(result.Issuer, 500) ?? "",
                Subject = CertificateProbe.Clip(result.Subject, 500) ?? "",
                Source = certificate.Source
            });
            await db.SaveChangesAsync(ct);
        }

        return certificate;
    }

    private static string MatchStatusFor(CertificateTarget target)
    {
        if (target.CertificateId is null) return "Unmanaged";
        return target.CertificateId == target.ServedCertificateId
            ? "Managed"
            : "Mismatch";
    }

    private static string NameFor(
        CertificateProbeResult result,
        CertificateTarget target)
    {
        var commonName = ExtractCommonName(result.Subject);
        if (!string.IsNullOrWhiteSpace(commonName))
            return CertificateProbe.Clip(commonName, 200)!;
        return CertificateProbe.Clip(target.Host, 200) ?? target.Host;
    }

    private static string? ExtractCommonName(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return null;
        foreach (var part in subject.Split(','))
        {
            var trimmed = part.Trim();
            if (trimmed.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                return trimmed[3..].Trim();
        }

        return null;
    }
}

/// <summary>Periodic TLS probe of every active certificate target.</summary>
public sealed class CertificateProbeService(
    CertificateRefreshRunner runner,
    IOptions<CertificateOptions> options,
    IHostEnvironment environment,
    ILogger<CertificateProbeService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.ProbeEnabled || environment.IsEnvironment("Testing")) return;

        var interval = TimeSpan.FromMinutes(
            Math.Clamp(settings.ProbeIntervalMinutes, 15, 10080));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            using var timer = new PeriodicTimer(interval);
            do
            {
                try
                {
                    await runner.RunAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception,
                        "Sonda TLS periodica dei certificati non riuscita");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // host shutting down
        }
    }
}
