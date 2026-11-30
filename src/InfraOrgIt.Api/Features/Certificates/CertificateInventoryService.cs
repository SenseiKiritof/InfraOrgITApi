using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Rebuilds the host/port targets from the existing inventory sources. Missing
/// rows are deactivated, never deleted, so the probe history survives a source
/// that disappears for one pass.
/// </summary>
public sealed class CertificateInventoryService(InfraOrgItDbContext db)
{
    public async Task<int> SyncAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await db.CertificateTargets
            .Where(x => x.IsActive)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.IsActive, false), ct);

        var seeds = new Dictionary<(string Host, int Port), TargetSeed>();
        await AddProxyRouteTargetsAsync(seeds, ct);
        await AddApplicationEnvironmentTargetsAsync(seeds, ct);
        await AddHaproxyTargetsAsync(seeds, ct);

        var existing = await db.CertificateTargets.ToListAsync(ct);
        var byKey = existing
            .GroupBy(x => (x.Host, x.Port))
            .ToDictionary(g => g.Key, g => g.First());

        foreach (var seed in seeds.Values)
        {
            if (!byKey.TryGetValue((seed.Host, seed.Port), out var target))
            {
                target = new CertificateTarget
                {
                    Host = seed.Host,
                    Port = seed.Port
                };
                db.CertificateTargets.Add(target);
                byKey[(seed.Host, seed.Port)] = target;
            }

            target.IsActive = true;
            target.LastSeenAt = now;
            target.Source = seed.Source;
            target.SourceServerId ??= seed.SourceServerId;
            target.ProviderEnvironmentId ??= seed.ProviderEnvironmentId;
            target.ProxyRouteId ??= seed.ProxyRouteId;
            target.ApplicationEnvironmentId ??= seed.ApplicationEnvironmentId;
            target.HaproxyInstanceId ??= seed.HaproxyInstanceId;
            target.EnvironmentLabel ??= seed.EnvironmentLabel;
        }

        await db.SaveChangesAsync(ct);
        return seeds.Count;
    }

    private async Task AddProxyRouteTargetsAsync(
        Dictionary<(string Host, int Port), TargetSeed> seeds,
        CancellationToken ct)
    {
        var rows = await db.ProxyRoutes.AsNoTracking()
            .Where(x => x.VirtualHost != null && x.VirtualHost != "")
            .Select(x => new
            {
                x.Id,
                x.VirtualHost,
                x.ListenPort,
                SourceServerId = x.ProxyConnection!.SourceServerId,
                ProviderEnvironmentId = x.ProxyConnection!.SourceServer!.ProviderEnvironmentId,
                ProviderName = x.ProxyConnection!.SourceServer!
                    .ProviderEnvironment!.Provider!.Name,
                EnvironmentName = x.ProxyConnection!.SourceServer!
                    .ProviderEnvironment!.EnvironmentDefinition!.Name
            })
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            var host = CertificateProbe.NormalizeHost(row.VirtualHost);
            if (host is null) continue;
            var port = row.ListenPort is > 0 and <= 65535 ? row.ListenPort.Value : 443;
            Add(seeds, new TargetSeed(
                host, port, "ProxyRoute",
                row.SourceServerId, row.ProviderEnvironmentId,
                Label(row.ProviderName, row.EnvironmentName),
                row.Id, null, null));
        }
    }

    private async Task AddApplicationEnvironmentTargetsAsync(
        Dictionary<(string Host, int Port), TargetSeed> seeds,
        CancellationToken ct)
    {
        var rows = await db.ApplicationEnvironments.AsNoTracking()
            .Where(x => x.Hostname != null && x.Hostname != "")
            .Select(x => new
            {
                x.Id,
                x.Hostname,
                EnvironmentName = x.EnvironmentDefinition!.Name
            })
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            if (!TryParseHttpsOrigin(row.Hostname!, out var host, out var port))
                continue;
            Add(seeds, new TargetSeed(
                host, port, "ApplicationEnvironment",
                null, null, row.EnvironmentName,
                null, row.Id, null));
        }
    }

    private async Task AddHaproxyTargetsAsync(
        Dictionary<(string Host, int Port), TargetSeed> seeds,
        CancellationToken ct)
    {
        var rows = await db.HaproxyRouteSnapshots.AsNoTracking()
            .Where(x => x.Host != null && x.Host != "")
            .Select(x => new
            {
                x.Host,
                x.Bind,
                x.HaproxyInstanceId,
                SourceServerId = x.HaproxyInstance!.ServerId,
                ProviderEnvironmentId = x.HaproxyInstance!.Server!.ProviderEnvironmentId,
                ProviderName = x.HaproxyInstance!.Server!
                    .ProviderEnvironment!.Provider!.Name,
                EnvironmentName = x.HaproxyInstance!.Server!
                    .ProviderEnvironment!.EnvironmentDefinition!.Name
            })
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            var host = CertificateProbe.NormalizeHost(row.Host);
            if (host is null) continue;
            Add(seeds, new TargetSeed(
                host, PortFromBind(row.Bind), "HaproxyRoute",
                row.SourceServerId, row.ProviderEnvironmentId,
                Label(row.ProviderName, row.EnvironmentName),
                null, null, row.HaproxyInstanceId));
        }
    }

    private static void Add(
        Dictionary<(string Host, int Port), TargetSeed> seeds,
        TargetSeed seed) =>
        seeds.TryAdd((seed.Host, seed.Port), seed);

    private static bool TryParseHttpsOrigin(
        string value,
        out string host,
        out int port)
    {
        host = "";
        port = 443;
        var candidate = value.Trim();
        if (candidate.Length == 0) return false;
        if (!candidate.Contains("://", StringComparison.Ordinal))
            candidate = "https://" + candidate;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase))
            return false;

        var normalized = CertificateProbe.NormalizeHost(uri.Host);
        if (normalized is null) return false;
        host = normalized;
        port = uri.IsDefaultPort ? 443 : uri.Port;
        return port is > 0 and <= 65535;
    }

    private static int PortFromBind(string? bind)
    {
        if (string.IsNullOrWhiteSpace(bind)) return 443;
        var text = bind.Trim();
        var colon = text.LastIndexOf(':');
        if (colon < 0) return 443;
        return int.TryParse(text[(colon + 1)..].Trim(), out var port) &&
               port is > 0 and <= 65535
            ? port
            : 443;
    }

    private static string? Label(string? provider, string? environment)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(provider)) parts.Add(provider);
        if (!string.IsNullOrWhiteSpace(environment)) parts.Add(environment);
        return parts.Count == 0 ? null : string.Join(" / ", parts);
    }

    private sealed record TargetSeed(
        string Host,
        int Port,
        string Source,
        int? SourceServerId,
        int? ProviderEnvironmentId,
        string? EnvironmentLabel,
        int? ProxyRouteId,
        int? ApplicationEnvironmentId,
        int? HaproxyInstanceId);
}
