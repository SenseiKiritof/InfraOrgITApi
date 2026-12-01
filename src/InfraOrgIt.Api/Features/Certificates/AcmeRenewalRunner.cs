using System.Security.Claims;
using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Automatic renewal pass: every ACME certificate that is close to expiry and
/// has AutoRenew enabled gets a new order, unless one is already in flight.
/// A second pass is skipped while one is running.
/// </summary>
public sealed class AcmeRenewalRunner(
    IServiceScopeFactory scopes,
    IOptions<AcmeOptions> options,
    ILogger<AcmeRenewalRunner> logger)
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

    private async Task RunCoreAsync(CancellationToken ct)
    {
        var settings = options.Value;
        var limit = DateTime.UtcNow.AddDays(Math.Max(settings.RenewalDays, 1));

        List<int> ids;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            ids = await db.Certificates.AsNoTracking()
                .Where(x => x.Source == "Acme" && x.AutoRenew &&
                            x.NotAfter != null && x.NotAfter <= limit)
                .Select(x => x.Id)
                .ToListAsync(ct);
        }

        foreach (var id in ids)
        {
            try
            {
                await RenewAsync(id, settings, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception,
                    "Rinnovo ACME del certificato {CertificateId} non riuscito", id);
            }
        }
    }

    private async Task RenewAsync(
        int certificateId,
        AcmeOptions settings,
        CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var inFlight = await db.AcmeOrders.AsNoTracking().AnyAsync(
            x => x.CertificateId == certificateId &&
                 (x.Status == "Pending" || x.Status == "Processing"), ct);
        if (inFlight) return;

        var certificate = await db.Certificates.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == certificateId, ct);
        if (certificate is null) return;

        var domains = certificate.SubjectAlternativeNames
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (domains.Count == 0 && !string.IsNullOrWhiteSpace(certificate.Name))
            domains.Add(certificate.Name.Trim());
        if (domains.Count == 0) return;

        var lastOrder = await db.AcmeOrders.AsNoTracking()
            .Where(x => x.CertificateId == certificateId)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);

        var directoryUrl = lastOrder?.DirectoryUrl ?? settings.DirectoryUrl;
        var email = (lastOrder?.Email ?? settings.Email ?? "").Trim();
        if (email.Length == 0) return;

        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "system")], "system"));

        var service = scope.ServiceProvider.GetRequiredService<AcmeOrderService>();
        await service.CreateAsync(new AcmeOrderInput(
            certificate.Id,
            domains,
            directoryUrl,
            email,
            "Dns01",
            true,
            certificate.RenewalDays,
            certificate.EnvironmentLabel,
            certificate.Owner,
            "auto-renew"), user, ct);
    }
}

/// <summary>Periodic automatic renewal of the ACME certificates close to expiry.</summary>
public sealed class AcmeRenewalService(
    AcmeRenewalRunner runner,
    IOptions<AcmeOptions> options,
    IHostEnvironment environment,
    ILogger<AcmeRenewalService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.RenewalEnabled || environment.IsEnvironment("Testing")) return;

        var interval = TimeSpan.FromHours(
            Math.Clamp(settings.RenewalIntervalHours, 1, 168));
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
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
                    logger.LogWarning(exception, "Rinnovo automatico ACME non riuscito");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // host shutting down
        }
    }
}
