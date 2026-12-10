using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// Matches HAProxy route snapshots against the inventory <c>ProxyRoute</c> rows
/// by <c>virtualHost</c> and <c>listenPort</c>. It only proposes: a unique match
/// is confirmed automatically, an ambiguous one stays Suggested for an admin,
/// and an ignored pairing is never proposed again.
/// </summary>
public sealed class HaproxyRouteBindingService(InfraOrgItDbContext db)
{
    public async Task<int> ReconcileAsync(
        int instanceId,
        DateTime now,
        CancellationToken ct)
    {
        var routes = await db.HaproxyRouteSnapshots
            .Where(x => x.HaproxyInstanceId == instanceId)
            .ToListAsync(ct);
        if (routes.Count == 0) return 0;

        var environmentId = await db.HaproxyInstances
            .Where(x => x.Id == instanceId)
            .Select(x => x.Server!.ProviderEnvironmentId)
            .SingleAsync(ct);

        // Only routes of the same environment can belong to the deployments we
        // see; matching across environments would invent a link.
        var candidates = await db.ProxyRoutes
            .Where(x => x.ProxyConnection!.SourceServer!.ProviderEnvironmentId ==
                        environmentId && x.VirtualHost != null)
            .Select(x => new
            {
                x.Id,
                x.VirtualHost,
                x.ListenPort,
                x.ProxyConnectionId
            })
            .ToListAsync(ct);

        var existing = await db.HaproxyRouteBindings
            .Where(x => x.HaproxyInstanceId == instanceId)
            .ToListAsync(ct);
        var bySnapshot = existing.ToDictionary(x => x.HaproxyRouteSnapshotId);

        var created = 0;
        foreach (var route in routes)
        {
            if (bySnapshot.ContainsKey(route.Id)) continue;
            if (string.IsNullOrWhiteSpace(route.Host)) continue;
            var port = Port(route.Bind);
            var matches = candidates
                .Where(x => HostEquals(x.VirtualHost, route.Host) &&
                            (x.ListenPort is null || port is null ||
                             x.ListenPort == port))
                .Select(x => x.Id)
                .Distinct()
                .ToList();
            if (matches.Count == 0) continue;

            var status = matches.Count == 1 ? "Confirmed" : "Suggested";
            db.HaproxyRouteBindings.Add(new HaproxyRouteBinding
            {
                HaproxyInstanceId = instanceId,
                HaproxyRouteSnapshotId = route.Id,
                ProxyRouteId = matches.Count == 1 ? matches[0] : null,
                Status = status,
                DecidedBy = matches.Count == 1 ? "auto" : null,
                DecidedAt = matches.Count == 1 ? now : null
            });
            created++;
        }
        if (created > 0) await db.SaveChangesAsync(ct);
        return created;
    }

    private static bool HostEquals(string? left, string right) =>
        string.Equals(
            (left ?? "").Trim().TrimEnd('.').ToLowerInvariant(),
            right.Trim().TrimEnd('.').ToLowerInvariant(),
            StringComparison.Ordinal);

    private static int? Port(string bind)
    {
        var index = bind.LastIndexOf(':');
        if (index < 0) return null;
        return int.TryParse(bind[(index + 1)..], out var port) ? port : null;
    }
}
