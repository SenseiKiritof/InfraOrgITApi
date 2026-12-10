using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// Deletes old HAProxy snapshots and change plans in small batches.
///
/// Snapshots: keep the newest <c>Haproxy:SnapshotRetentionCount</c> (50) per
/// instance. Never delete a snapshot that belongs to the latest cluster plan,
/// because a failed rollback needs it to realign, and never delete one
/// referenced by a plan still in flight.
///
/// Plans: delete those expired or never applied and older than
/// <c>Haproxy:PlanRetentionDays</c> (7), but only when no snapshot points at
/// them.
/// </summary>
public sealed class HaproxyRetentionService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger<HaproxyRetentionService> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private const int BatchSize = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                await PurgeAsync(stoppingToken);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    internal async Task<(int Snapshots, int Plans)> PurgeAsync(CancellationToken ct)
    {
        var keep = Math.Clamp(
            configuration.GetValue("Haproxy:SnapshotRetentionCount", 50),
            1, 10_000);
        var days = Math.Clamp(
            configuration.GetValue("Haproxy:PlanRetentionDays", 7), 1, 3650);

        var snapshots = 0;
        var plans = 0;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

            snapshots = await PurgeSnapshotsAsync(db, keep, ct);
            plans = await PurgePlansAsync(db, days, ct);

            if (snapshots + plans > 0)
                logger.LogInformation(
                    "Retention HAProxy: {Snapshots} snapshot e {Plans} piani rimossi.",
                    snapshots, plans);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception,
                "Retention HAProxy fallita dopo {Snapshots} snapshot e {Plans} piani.",
                snapshots, plans);
        }

        return (snapshots, plans);
    }

    private static async Task<int> PurgeSnapshotsAsync(
        InfraOrgItDbContext db, int keep, CancellationToken ct)
    {
        var instanceIds = await db.HaproxyConfigSnapshots.AsNoTracking()
            .Select(x => x.HaproxyInstanceId)
            .Distinct()
            .ToListAsync(ct);

        var removed = 0;
        foreach (var instanceId in instanceIds)
        {
            // Snapshots tied to the newest cluster plan of this instance are
            // the realignment point for a failed rollback: always keep them.
            var protectedPlanIds = await db.HaproxyChangePlans.AsNoTracking()
                .Where(x => x.HaproxyInstanceId == instanceId)
                .OrderByDescending(x => x.Id)
                .Select(x => (int?)x.Id)
                .Take(1)
                .ToListAsync(ct);

            var threshold = await db.HaproxyConfigSnapshots.AsNoTracking()
                .Where(x => x.HaproxyInstanceId == instanceId)
                .OrderByDescending(x => x.Id)
                .Skip(keep)
                .Select(x => (int?)x.Id)
                .FirstOrDefaultAsync(ct);
            if (threshold is null)
                continue;

            while (!ct.IsCancellationRequested)
            {
                var batch = await db.HaproxyConfigSnapshots
                    .Where(x => x.HaproxyInstanceId == instanceId &&
                                x.Id <= threshold &&
                                (x.PlanId == null ||
                                 !protectedPlanIds.Contains(x.PlanId)))
                    .OrderBy(x => x.Id)
                    .Take(BatchSize)
                    .ToListAsync(ct);
                if (batch.Count == 0)
                    break;

                db.HaproxyConfigSnapshots.RemoveRange(batch);
                removed += await db.SaveChangesAsync(ct);
                if (batch.Count < BatchSize)
                    break;
            }
        }

        return removed;
    }

    private static async Task<int> PurgePlansAsync(
        InfraOrgItDbContext db, int days, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddDays(-days);
        var removed = 0;

        while (!ct.IsCancellationRequested)
        {
            // A plan is disposable when it never produced a snapshot that still
            // exists and it is either expired or old enough. Child plans of a
            // kept parent are removed with it, so the batch picks parents only.
            var batch = await db.HaproxyChangePlans
                .Where(x => x.ParentPlanId == null &&
                            x.Status != "Pending" &&
                            x.ExpiresAt < cutoff &&
                            !db.HaproxyConfigSnapshots.Any(s => s.PlanId == x.Id))
                .OrderBy(x => x.Id)
                .Take(BatchSize)
                .ToListAsync(ct);
            if (batch.Count == 0)
                break;

            var parentIds = batch.Select(x => x.Id).ToList();
            var children = await db.HaproxyChangePlans
                .Where(x => x.ParentPlanId != null &&
                            parentIds.Contains(x.ParentPlanId.Value))
                .ToListAsync(ct);

            db.HaproxyChangePlans.RemoveRange(children);
            db.HaproxyChangePlans.RemoveRange(batch);
            removed += batch.Count;
            await db.SaveChangesAsync(ct);
            if (batch.Count < BatchSize)
                break;
        }

        return removed;
    }
}
