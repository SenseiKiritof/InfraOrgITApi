using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Audit;
using InfraOrgIt.Api.BuildingBlocks.Authorization;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace InfraOrgIt.Api.Features.Mcp;

/// <summary>
/// MCP read tools for HAProxy. The HTTP endpoints filter by environment for
/// operators; these projections do the same and never expose credentials,
/// CA material or the raw configuration.
/// </summary>
[McpServerToolType]
public static class HaproxyTools
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = "list_haproxy_instances")]
    [Description("List the HAProxy instances in the environments where the caller is ServerOperator or ServerAdmin.")]
    public static async Task<string> ListInstances(
        InfraOrgItDbContext db,
        EnvironmentAccessService access,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional text filter on instance or server name")] string? q = null,
        [Description("Maximum rows, 1-200")] int limit = 50)
    {
        limit = Math.Clamp(limit, 1, 200);
        var operatorIds = await OperatorIdsAsync(access, user, ct);
        if (operatorIds.Count == 0)
        {
            await McpToolAudit.OkAsync(audit, user, "list_haproxy_instances",
                new { q, limit, count = 0 }, ct);
            return JsonSerializer.Serialize(new { items = Array.Empty<object>() }, JsonOptions);
        }

        var query = db.HaproxyInstances.AsNoTracking()
            .Where(x => operatorIds.Contains(x.Server!.ProviderEnvironmentId));
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim();
            query = query.Where(x => x.Name.Contains(text) ||
                                     x.Server!.Name.Contains(text));
        }

        var items = await query
            .OrderBy(x => x.Server!.Name)
            .ThenBy(x => x.Name)
            .Take(limit)
            .Select(x => new
            {
                id = x.Id,
                name = x.Name,
                serverId = x.ServerId,
                serverName = x.Server!.Name,
                environment = x.Server.ProviderEnvironment!.Provider!.Name + " / " +
                              x.Server.ProviderEnvironment.EnvironmentDefinition!.Name,
                transport = x.Transport,
                apiVersion = x.ApiVersion,
                effectiveApiVersion = x.EffectiveApiVersion,
                monitoringChoice = x.MonitoringChoice,
                discoveryStatus = x.DiscoveryStatus,
                lastRefreshAt = x.LastRefreshAt,
                lastRefreshStatus = x.LastRefreshStatus,
                routes = x.Routes.Count,
                servers = x.Servers.Count,
                certificates = x.Certificates.Count
            })
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_haproxy_instances",
            new { q, limit, count = items.Count }, ct);
        return JsonSerializer.Serialize(new { items }, JsonOptions);
    }

    [McpServerTool(Name = "list_haproxy_routes")]
    [Description("List the HAProxy routes of one instance. The instance must be in an environment where the caller is ServerOperator or ServerAdmin.")]
    public static async Task<string> ListRoutes(
        InfraOrgItDbContext db,
        EnvironmentAccessService access,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("HAProxy instance id")] int instanceId,
        [Description("Optional text filter on host, path or backend")] string? q = null,
        [Description("Maximum rows, 1-200")] int limit = 50)
    {
        limit = Math.Clamp(limit, 1, 200);
        await RequireInstanceAsync(db, access, user, audit, instanceId,
            "list_haproxy_routes", ct);
        var query = db.HaproxyRouteSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim();
            query = query.Where(x => x.Host.Contains(text) ||
                                     x.Path.Contains(text) ||
                                     x.Backend.Contains(text));
        }

        var items = await query
            .OrderBy(x => x.Frontend)
            .ThenBy(x => x.Host)
            .ThenBy(x => x.Path)
            .Take(limit)
            .Select(x => new
            {
                frontend = x.Frontend,
                bind = x.Bind,
                mode = x.Mode,
                host = x.Host,
                path = x.Path,
                backend = x.Backend,
                isDefault = x.IsDefault,
                rawCondition = x.RawCondition,
                configurationVersion = x.ConfigurationVersion,
                collectedAt = x.CollectedAt
            })
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_haproxy_routes",
            new { instanceId, q, limit, count = items.Count }, ct);
        return JsonSerializer.Serialize(new { items }, JsonOptions);
    }

    [McpServerTool(Name = "list_haproxy_servers")]
    [Description("List the HAProxy backend servers of one instance with status, check and weight.")]
    public static async Task<string> ListServers(
        InfraOrgItDbContext db,
        EnvironmentAccessService access,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("HAProxy instance id")] int instanceId,
        [Description("Optional text filter on backend or server")] string? q = null,
        [Description("Maximum rows, 1-200")] int limit = 50)
    {
        limit = Math.Clamp(limit, 1, 200);
        await RequireInstanceAsync(db, access, user, audit, instanceId,
            "list_haproxy_servers", ct);
        var query = db.HaproxyServerSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim();
            query = query.Where(x => x.Backend.Contains(text) ||
                                     x.Server.Contains(text));
        }

        var items = await query
            .OrderBy(x => x.Backend)
            .ThenBy(x => x.Server)
            .Take(limit)
            .Select(x => new
            {
                backend = x.Backend,
                server = x.Server,
                address = x.Address,
                status = x.Status,
                checkStatus = x.CheckStatus,
                weight = x.Weight,
                configured = x.Configured,
                runtime = x.Runtime,
                check = x.Check,
                backup = x.Backup,
                collectedAt = x.CollectedAt
            })
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_haproxy_servers",
            new { instanceId, q, limit, count = items.Count }, ct);
        return JsonSerializer.Serialize(new { items }, JsonOptions);
    }

    [McpServerTool(Name = "get_haproxy_metrics")]
    [Description("Live HAProxy snapshot plus the persisted one-minute series for one instance, bounded by minutes and limit.")]
    public static async Task<string> GetMetrics(
        InfraOrgItDbContext db,
        EnvironmentAccessService access,
        HaproxyMetricsCache cache,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("HAProxy instance id")] int instanceId,
        [Description("Minutes of history, 1-1440 (default 60)")] int minutes = 60,
        [Description("Maximum series rows, 1-500")] int limit = 100)
    {
        limit = Math.Clamp(limit, 1, 500);
        minutes = Math.Clamp(minutes, 1, 1440);
        await RequireInstanceAsync(db, access, user, audit, instanceId,
            "get_haproxy_metrics", ct);
        var since = DateTime.UtcNow.AddMinutes(-minutes);
        var series = await db.HaproxyMetricSamples.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId &&
                        x.ResolutionMinutes == 1 &&
                        x.Bucket >= since)
            .OrderBy(x => x.Bucket)
            .ThenBy(x => x.Kind)
            .ThenBy(x => x.Proxy)
            .ThenBy(x => x.Server)
            .Take(limit)
            .Select(x => new
            {
                bucket = x.Bucket,
                kind = x.Kind,
                proxy = x.Proxy,
                server = x.Server,
                status = x.Status,
                checkStatus = x.CheckStatus,
                req = x.Req,
                h4xx = x.H4xx,
                h5xx = x.H5xx,
                bin = x.Bin,
                bout = x.Bout,
                scur = x.Scur,
                qcur = x.Qcur,
                rtime = x.Rtime,
                ctime = x.Ctime,
                ttime = x.Ttime
            })
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "get_haproxy_metrics",
            new { instanceId, minutes, limit, count = series.Count }, ct);
        return JsonSerializer.Serialize(new
        {
            instanceId,
            minutes,
            live = cache.Get(instanceId),
            series
        }, JsonOptions);
    }

    [McpServerTool(Name = "list_haproxy_certificates")]
    [Description("List the HAProxy certificate metadata (names, domains, issuer, expiry) visible to the caller.")]
    public static async Task<string> ListCertificates(
        InfraOrgItDbContext db,
        EnvironmentAccessService access,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional HAProxy instance id")] int? instanceId = null,
        [Description("Maximum rows, 1-200")] int limit = 50)
    {
        limit = Math.Clamp(limit, 1, 200);
        var operatorIds = await OperatorIdsAsync(access, user, ct);
        var query = db.HaproxyCertificateSnapshots.AsNoTracking()
            .Where(x => operatorIds.Contains(
                x.HaproxyInstance!.Server!.ProviderEnvironmentId));
        if (instanceId is not null)
            query = query.Where(x => x.HaproxyInstanceId == instanceId.Value);

        var items = await query
            .OrderBy(x => x.StorageName)
            .Take(limit)
            .Select(x => new
            {
                instanceId = x.HaproxyInstanceId,
                storageName = x.StorageName,
                path = x.Path,
                domains = x.Domains,
                issuer = x.Issuer,
                notBefore = x.NotBefore,
                notAfter = x.NotAfter,
                size = x.Size,
                collectedAt = x.CollectedAt
            })
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_haproxy_certificates",
            new { instanceId, limit, count = items.Count }, ct);
        return JsonSerializer.Serialize(new { items }, JsonOptions);
    }

    private static async Task<List<int>> OperatorIdsAsync(
        EnvironmentAccessService access,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var info = await access.GetAsync(user, ct);
        return info.OperatorEnvironmentIds.ToList();
    }

    private static async Task RequireInstanceAsync(
        InfraOrgItDbContext db,
        EnvironmentAccessService access,
        ClaimsPrincipal user,
        IAuditService audit,
        int instanceId,
        string tool,
        CancellationToken ct)
    {
        var operatorIds = await OperatorIdsAsync(access, user, ct);
        var allowed = await db.HaproxyInstances.AsNoTracking()
            .AnyAsync(x => x.Id == instanceId &&
                           operatorIds.Contains(x.Server!.ProviderEnvironmentId), ct);
        if (allowed) return;
        await McpToolAudit.RecordAsync(audit, user, tool, "Denied",
            new { instanceId }, "forbidden", ct,
            targetType: "HaproxyInstance", targetId: instanceId);
        throw new McpException($"Istanza HAProxy {instanceId} non trovata o non accessibile.");
    }
}
