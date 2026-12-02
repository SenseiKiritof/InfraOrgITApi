using System.Collections.Concurrent;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.Infrastructure.Ssh;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Monitoring;

public sealed record HostMetricSnapshot(
    int ServerId,
    DateTime CapturedAtUtc,
    HostMetricReading? Reading,
    string Status,
    IReadOnlyList<string> Issues,
    string? Error);

public sealed class HostMetricsCache
{
    private readonly ConcurrentDictionary<int, HostMetricSnapshot> latest = new();

    public void Set(int serverId, HostMetricSnapshot snapshot) =>
        latest[serverId] = snapshot;

    public HostMetricSnapshot? Get(int serverId) =>
        latest.TryGetValue(serverId, out var snapshot) ? snapshot : null;
}

/// <summary>
/// Reads CPU, memory, swap, disk, load and uptime from every server with a
/// credential, keeps the latest snapshot in memory and stores 1/5-minute
/// samples. The probe is read-only.
/// </summary>
public sealed class HostMetricsRunner(
    IServiceScopeFactory scopes,
    HostMetricsCache cache,
    IOptions<HostMonitoringOptions> options,
    ILogger<HostMetricsRunner> logger)
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(25);

    private int running;
    private DateTime lastPrune;

    public async Task TickAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref running, 1) == 1) return;
        try
        {
            List<int> ids;
            using (var scope = scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
                ids = await db.Servers.AsNoTracking()
                    .Where(x => x.CredentialId != null)
                    .Select(x => x.Id)
                    .ToListAsync(ct);
            }

            var concurrency = Math.Max(1, options.Value.Concurrency);
            using var semaphore = new SemaphoreSlim(concurrency);
            await Task.WhenAll(ids.Select(async id =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    await CollectAsync(id, ct);
                }
                finally
                {
                    semaphore.Release();
                }
            }));

            await PruneAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // host shutting down
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
        }
    }

    private async Task CollectAsync(int serverId, CancellationToken ct)
    {
        var at = DateTime.UtcNow;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var server = await db.Servers
                .Include(x => x.Credential)
                .SingleOrDefaultAsync(x => x.Id == serverId, ct);
            if (server is null || server.CredentialId is null) return;

            var ssh = scope.ServiceProvider.GetRequiredService<ISshConnector>();
            await using var session = await ssh.ConnectAsync(server, ct);
            var result = await session.RunAsync(
                HostMetricsProbe.Script, ProbeTimeout, ct);
            if (result.TimedOut)
            {
                Offline(serverId, at, "Timeout durante la lettura delle metriche.");
                logger.LogDebug(
                    "Metriche host del server {ServerId}: timeout", serverId);
                return;
            }

            if (!HostMetricsProbe.TryParse(result.Output, out var reading))
            {
                Offline(serverId, at, "Output del probe non riconosciuto.");
                logger.LogDebug(
                    "Metriche host del server {ServerId}: output non valido", serverId);
                return;
            }

            var assessment = HostMetricsProbe.Evaluate(reading, options.Value);
            cache.Set(serverId, new HostMetricSnapshot(
                serverId, at, reading, assessment.Status, assessment.Issues, null));
            try
            {
                await SaveAsync(db, serverId, reading, at, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception,
                    "Salvataggio metriche host del server {ServerId} non riuscito",
                    serverId);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // host shutting down
        }
        catch (Exception exception)
        {
            Offline(serverId, at, exception.Message);
            logger.LogDebug(exception,
                "Metriche host del server {ServerId} non raccolte", serverId);
        }
    }

    private void Offline(int serverId, DateTime at, string error)
    {
        cache.Set(serverId, new HostMetricSnapshot(
            serverId, at, null, "Offline", [], Trim(error, 300)));
    }

    private static async Task SaveAsync(
        InfraOrgItDbContext db,
        int serverId,
        HostMetricReading reading,
        DateTime at,
        CancellationToken ct)
    {
        foreach (var resolution in (int[])[1, 5])
        {
            var bucket = Truncate(at, resolution);
            var exists = await db.ServerMetricSamples.AnyAsync(
                x => x.ServerId == serverId &&
                     x.ResolutionMinutes == resolution &&
                     x.Bucket == bucket, ct);
            if (exists) continue;
            db.ServerMetricSamples.Add(new ServerMetricSample
            {
                ServerId = serverId,
                CapturedAtUtc = at,
                ResolutionMinutes = resolution,
                Bucket = bucket,
                CpuPercent = reading.CpuPercent,
                CpuCores = reading.CpuCores,
                MemoryTotalMb = reading.MemoryTotalMb,
                MemoryUsedMb = reading.MemoryUsedMb,
                SwapTotalMb = reading.SwapTotalMb,
                SwapUsedMb = reading.SwapUsedMb,
                DiskTotalGb = reading.DiskTotalGb,
                DiskUsedGb = reading.DiskUsedGb,
                Load1 = reading.Load1,
                Load5 = reading.Load5,
                Load15 = reading.Load15,
                UptimeSeconds = reading.UptimeSeconds,
                ProcessCount = reading.ProcessCount
            });
        }
        await db.SaveChangesAsync(ct);
    }

    private static DateTime Truncate(DateTime at, int resolution) =>
        new(at.Year, at.Month, at.Day, at.Hour,
            at.Minute / resolution * resolution, 0, DateTimeKind.Utc);

    private async Task PruneAsync(CancellationToken ct)
    {
        var at = DateTime.UtcNow;
        if (at - lastPrune < TimeSpan.FromHours(1)) return;
        lastPrune = at;

        var raw = at.AddDays(-Math.Clamp(options.Value.RawRetentionDays, 1, 3650));
        var longTerm = at.AddDays(-Math.Clamp(options.Value.RetentionDays, 1, 3650));
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        await db.ServerMetricSamples
            .Where(x => (x.ResolutionMinutes == 1 && x.Bucket < raw) ||
                        (x.ResolutionMinutes == 5 && x.Bucket < longTerm))
            .ExecuteDeleteAsync(ct);
    }

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..max];
}

public sealed class HostMetricsService(
    HostMetricsRunner runner,
    IOptions<HostMonitoringOptions> options,
    IHostEnvironment environment,
    ILogger<HostMetricsService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled || environment.IsEnvironment("Testing")) return;
        var interval = TimeSpan.FromSeconds(
            Math.Clamp(options.Value.IntervalSeconds, 15, 3600));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            using var timer = new PeriodicTimer(interval);
            do
            {
                try
                {
                    await runner.TickAsync(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception,
                        "Raccolta metriche host non riuscita");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // host shutting down
        }
    }
}
