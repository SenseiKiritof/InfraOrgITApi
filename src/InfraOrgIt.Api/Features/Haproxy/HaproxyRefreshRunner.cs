using System.Collections.Concurrent;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// Refreshes the read-only route/server snapshots for one instance. Manual and
/// automatic refreshes are deduplicated per instance.
/// </summary>
public sealed class HaproxyRefreshRunner(
    IServiceScopeFactory scopes,
    ILogger<HaproxyRefreshRunner> logger)
{
    private readonly ConcurrentDictionary<int, byte> running = new();

    public bool Start(int instanceId)
    {
        if (!running.TryAdd(instanceId, 0)) return false;
        _ = Task.Run(() => RefreshClaimedAsync(instanceId, CancellationToken.None));
        return true;
    }

    public async Task<HaproxyRefreshOutcome> RefreshAsync(
        int instanceId,
        CancellationToken ct)
    {
        if (!running.TryAdd(instanceId, 0))
            throw new InvalidOperationException(
                "Aggiornamento HAProxy già in corso per questa istanza.");
        try
        {
            return await RefreshCoreAsync(instanceId, ct);
        }
        finally
        {
            running.TryRemove(instanceId, out _);
        }
    }

    private async Task RefreshClaimedAsync(int instanceId, CancellationToken ct)
    {
        try
        {
            await RefreshCoreAsync(instanceId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // host shutting down
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Aggiornamento HAProxy non riuscito per l'istanza {InstanceId}",
                instanceId);
        }
        finally
        {
            running.TryRemove(instanceId, out _);
        }
    }

    private async Task<HaproxyRefreshOutcome> RefreshCoreAsync(
        int instanceId,
        CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var instance = await db.HaproxyInstances
            .Include(x => x.Server)
            .ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == instanceId, ct)
            ?? throw new InvalidOperationException("Istanza HAProxy inesistente.");
        if (instance.Server is null)
            throw new InvalidOperationException("Server HAProxy inesistente.");
        var statsOnly = instance.ApiVersion == "stats";
        if (!statsOnly &&
            (string.IsNullOrEmpty(instance.Username) ||
             string.IsNullOrEmpty(instance.EncryptedPassword)))
            throw new InvalidOperationException(
                "Credenziali Data Plane API non configurate.");

        var now = DateTime.UtcNow;
        try
        {
            HaproxyRefreshResult result;
            if (statsOnly)
            {
                instance.EffectiveApiVersion = "stats";
                var statsFactory = scope.ServiceProvider
                    .GetRequiredService<HaproxyStatsClientFactory>();
                await using var statsClient = await statsFactory.CreateAsync(
                    instance, instance.Server, ct);
                var rows = HaproxyStatsCsv.ParseStats(
                    await statsClient.GetCsvAsync(ct));
                result = new HaproxyRefreshResult(
                    [],
                    rows.Where(x => x.Kind == "server")
                        .Select(x => new HaproxyServerResult(
                            x.Proxy, x.Server, x.Address, x.Status,
                            x.CheckStatus, (int)x.Weight,
                            Configured: false, Runtime: true, Check: null,
                            Backup: false))
                        .ToList(),
                    [],
                    null);
            }
            else
            {
                var clients = scope.ServiceProvider
                    .GetRequiredService<HaproxyClientFactory>();
                await using var client = await clients.CreateAsync(
                    instance, instance.Server, ct);
                result = await client.RefreshAsync(ct);
            }

            await using var transaction =
                await db.Database.BeginTransactionAsync(ct);
            await SyncSnapshotsAsync(db, instance.Id, result, now, ct);

            instance.ConfigurationVersion = result.ConfigurationVersion;
            instance.LastRefreshAt = now;
            instance.LastRefreshStatus = "Ok";
            instance.LastRefreshDetail = null;
            instance.LastTestAt = now;
            instance.LastTestStatus = "Ok";
            instance.LastTestDetail = null;
            instance.DiscoveryStatus = "Ready";
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            // Fuori transazione: il binding propone soltanto, un errore qui non
            // deve invalidare il refresh appena riuscito.
            try
            {
                await new HaproxyRouteBindingService(db)
                    .ReconcileAsync(instanceId, now, ct);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception,
                    "Binding delle rotte HAProxy non riuscito per l'istanza {InstanceId}",
                    instanceId);
            }
            return new HaproxyRefreshOutcome(
                result.Routes.Count, result.Servers.Count,
                result.Certificates.Count, now);
        }
        catch (Exception exception)
        {
            instance.LastRefreshAt = now;
            instance.LastRefreshStatus = "Error";
            instance.LastRefreshDetail = "Aggiornamento non riuscito.";
            instance.LastTestAt = now;
            instance.LastTestStatus = "Error";
            instance.LastTestDetail = "Test di connessione non riuscito.";
            instance.DiscoveryStatus = "Unreachable";
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogWarning(exception,
                "Aggiornamento HAProxy non riuscito per l'istanza {InstanceId}",
                instanceId);
            throw;
        }
    }

    /// <summary>
    /// Upserts the live snapshot rows instead of replacing them: the route
    /// endpoints address a snapshot by Id, so an unchanged row keeps its Id
    /// across refreshes. Rows gone from the result are deleted.
    /// </summary>
    internal static async Task SyncSnapshotsAsync(
        InfraOrgItDbContext db,
        int instanceId,
        HaproxyRefreshResult result,
        DateTime now,
        CancellationToken ct)
    {
        var existingRoutes = await db.HaproxyRouteSnapshots
            .Where(x => x.HaproxyInstanceId == instanceId)
            .ToListAsync(ct);
        var routesByKey = IndexBy(existingRoutes, RouteKey);
        var keptRoutes = new HashSet<HaproxyRouteSnapshot>();
        foreach (var route in IndexBy(result.Routes, RouteKey).Values)
        {
            if (routesByKey.TryGetValue(RouteKey(route), out var row))
            {
                row.ConfigurationVersion = result.ConfigurationVersion;
                row.CollectedAt = now;
                keptRoutes.Add(row);
                continue;
            }
            db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instanceId,
                Frontend = route.Frontend,
                Bind = route.Bind,
                Mode = route.Mode,
                Host = route.Host,
                Path = route.Path,
                Backend = route.Backend,
                IsDefault = route.IsDefault,
                RawCondition = route.RawCondition,
                ConfigurationVersion = result.ConfigurationVersion,
                CollectedAt = now
            });
        }
        foreach (var row in existingRoutes)
            if (!keptRoutes.Contains(row))
                db.HaproxyRouteSnapshots.Remove(row);

        var existingServers = await db.HaproxyServerSnapshots
            .Where(x => x.HaproxyInstanceId == instanceId)
            .ToListAsync(ct);
        var serversByKey = IndexBy(existingServers, ServerKey);
        var keptServers = new HashSet<HaproxyServerSnapshot>();
        foreach (var server in IndexBy(result.Servers, ServerKey).Values)
        {
            if (serversByKey.TryGetValue(ServerKey(server), out var row))
            {
                row.Address = server.Address;
                row.Status = server.Status;
                row.CheckStatus = server.CheckStatus;
                row.Weight = server.Weight;
                row.Configured = server.Configured;
                row.Runtime = server.Runtime;
                row.Check = server.Check;
                row.Backup = server.Backup;
                row.CollectedAt = now;
                keptServers.Add(row);
                continue;
            }
            db.HaproxyServerSnapshots.Add(new HaproxyServerSnapshot
            {
                HaproxyInstanceId = instanceId,
                Backend = server.Backend,
                Server = server.Server,
                Address = server.Address,
                Status = server.Status,
                CheckStatus = server.CheckStatus,
                Weight = server.Weight,
                Configured = server.Configured,
                Runtime = server.Runtime,
                Check = server.Check,
                Backup = server.Backup,
                CollectedAt = now
            });
        }
        foreach (var row in existingServers)
            if (!keptServers.Contains(row))
                db.HaproxyServerSnapshots.Remove(row);

        var existingCertificates = await db.HaproxyCertificateSnapshots
            .Where(x => x.HaproxyInstanceId == instanceId)
            .ToListAsync(ct);
        var certificatesByKey = IndexBy(existingCertificates, CertificateKey);
        var keptCertificates = new HashSet<HaproxyCertificateSnapshot>();
        foreach (var certificate in
                 IndexBy(result.Certificates, CertificateKey).Values)
        {
            if (certificatesByKey.TryGetValue(CertificateKey(certificate),
                    out var row))
            {
                row.Path = certificate.Path;
                row.Domains = certificate.Domains;
                row.Issuer = certificate.Issuer;
                row.NotBefore = certificate.NotBefore;
                row.NotAfter = certificate.NotAfter;
                row.Size = certificate.Size;
                row.CollectedAt = now;
                keptCertificates.Add(row);
                continue;
            }
            db.HaproxyCertificateSnapshots.Add(new HaproxyCertificateSnapshot
            {
                HaproxyInstanceId = instanceId,
                StorageName = certificate.StorageName,
                Path = certificate.Path,
                Domains = certificate.Domains,
                Issuer = certificate.Issuer,
                NotBefore = certificate.NotBefore,
                NotAfter = certificate.NotAfter,
                Size = certificate.Size,
                CollectedAt = now
            });
        }
        foreach (var row in existingCertificates)
            if (!keptCertificates.Contains(row))
                db.HaproxyCertificateSnapshots.Remove(row);
    }

    private static (string, string, string, string, string, string, bool, string?)
        RouteKey(HaproxyRouteSnapshot row) =>
        (row.Frontend, row.Bind, row.Mode, row.Host, row.Path, row.Backend,
            row.IsDefault, row.RawCondition);

    private static (string, string, string, string, string, string, bool, string?)
        RouteKey(HaproxyRouteResult route) =>
        (route.Frontend, route.Bind, route.Mode, route.Host, route.Path,
            route.Backend, route.IsDefault, route.RawCondition);

    private static (string, string) ServerKey(HaproxyServerSnapshot row) =>
        (row.Backend, row.Server);

    private static (string, string) ServerKey(HaproxyServerResult server) =>
        (server.Backend, server.Server);

    private static string CertificateKey(HaproxyCertificateSnapshot row) =>
        row.StorageName;

    private static string CertificateKey(HaproxyCertificateResult certificate) =>
        certificate.StorageName;

    private static Dictionary<TKey, T> IndexBy<TKey, T>(
        IEnumerable<T> items,
        Func<T, TKey> key) where TKey : notnull
    {
        var index = new Dictionary<TKey, T>();
        foreach (var item in items) index[key(item)] = item;
        return index;
    }
}

public sealed record HaproxyRefreshOutcome(
    int Routes,
    int Servers,
    int Certificates,
    DateTime RefreshedAt);

/// <summary>Periodic read-only snapshot refresh for instances with monitoring enabled.</summary>
public sealed class HaproxyRefreshService(
    IServiceScopeFactory scopes,
    HaproxyRefreshRunner runner,
    IConfiguration configuration,
    ILogger<HaproxyRefreshService> logger) : BackgroundService
{
    private const int Concurrency = 4;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Haproxy:RefreshEnabled", true)) return;
        var interval = TimeSpan.FromSeconds(configuration.GetValue(
            "Haproxy:RefreshIntervalSeconds", 60));
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            using var timer = new PeriodicTimer(interval);
            do
            {
                try
                {
                    await RefreshAllAsync(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception,
                        "Aggiornamento HAProxy periodico non riuscito");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // host shutting down
        }
    }

    private async Task RefreshAllAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var ids = await db.HaproxyInstances.AsNoTracking()
            .Where(x => x.MonitoringChoice == "Enabled" &&
                        x.Transport != "DesktopRelay" &&
                        (x.ApiVersion == "stats"
                            ? x.StatsBaseUrl != null
                            : x.EncryptedPassword != null &&
                              x.Username != null))
            .Select(x => x.Id)
            .ToListAsync(ct);
        using var semaphore = new SemaphoreSlim(Concurrency);
        await Task.WhenAll(ids.Select(async id =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                await runner.RefreshAsync(id, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(exception,
                    "Aggiornamento HAProxy periodico non riuscito per l'istanza {InstanceId}",
                    id);
            }
            finally
            {
                semaphore.Release();
            }
        }));
    }
}
