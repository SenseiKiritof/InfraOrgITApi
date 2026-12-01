using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Bounded retention of private key material: expired retained keys, stale
/// export tokens and the private keys of finished ACME orders are removed. A
/// second pass is skipped while one is running.
/// </summary>
public sealed class CertificateKeyCleanupRunner(
    IServiceScopeFactory scopes,
    ILogger<CertificateKeyCleanupRunner> logger)
{
    private int running;

    public async Task RunAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref running, 1) == 1) return;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var now = DateTime.UtcNow;

            var removedKeys = await db.CertificateKeys
                .Where(x => x.RetainUntil != null && x.RetainUntil < now)
                .ExecuteDeleteAsync(ct);

            var tokenCutoff = now.AddHours(-24);
            var removedTokens = await db.CertificateKeyExportTokens
                .Where(x => x.ExpiresAt < now ||
                            (x.UsedAt != null && x.UsedAt < tokenCutoff))
                .ExecuteDeleteAsync(ct);

            var clearedOrders = await db.AcmeOrders
                .Where(x => x.EncryptedPrivateKey != null &&
                            (x.Status == "Completed" ||
                             x.Status == "Error" ||
                             x.Status == "Cancelled"))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.EncryptedPrivateKey, (string?)null)
                    .SetProperty(x => x.PrivateKeyKeyVersion, 0), ct);

            logger.LogInformation(
                "Pulizia chiavi certificato: {Keys} chiavi scadute, {Tokens} token, {Orders} ordini ACME azzerati",
                removedKeys, removedTokens, clearedOrders);
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
        }
    }
}

/// <summary>Periodic cleanup of retained certificate key material.</summary>
public sealed class CertificateKeyCleanupService(
    CertificateKeyCleanupRunner runner,
    IOptions<CertificateOptions> options,
    IHostEnvironment environment,
    ILogger<CertificateKeyCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (environment.IsEnvironment("Testing")) return;

        var interval = TimeSpan.FromHours(
            Math.Clamp(options.Value.KeyCleanupIntervalHours, 1, 168));
        try
        {
            await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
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
                        "Pulizia periodica delle chiavi certificato non riuscita");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // host shutting down
        }
    }
}
