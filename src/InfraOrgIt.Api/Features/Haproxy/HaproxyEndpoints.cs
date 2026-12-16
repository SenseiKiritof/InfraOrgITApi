using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InfraOrgIt.Api.BuildingBlocks.Audit;
using InfraOrgIt.Api.BuildingBlocks.Authorization;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Pagination;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Features.Certificates;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MySql.EntityFrameworkCore.Extensions;

namespace InfraOrgIt.Api.Features.Haproxy;

public static class HaproxyEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/haproxy").RequireAuthorization();

        group.MapGet("/instances", ListAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/clusters", ListClustersAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapPost("/clusters", CreateClusterAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/clusters/{id:int}", UpdateClusterAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapDelete("/clusters/{id:int}", DeleteClusterAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapGet("/clusters/{id:int}/consistency", ClusterConsistencyAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapPost("/clusters/{id:int}/status", ClusterStatusAsync)
            .RequireRateLimiting("haproxy-action");
        group.MapGet("/bindings", ListBindingsAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapPut("/bindings/{bindingId:int}", DecideBindingAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/bindings/confirm", ConfirmBindingsAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapGet("/bindings/routes", BindingRouteChoicesAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapPost("/instances", CreateAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapDelete("/instances/{id:int}", DeleteAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapGet("/discovery", DiscoveryAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapPut("/instances/{id:int}", UpdateAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/instances/{id:int}/secrets", UpdateSecretsAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/instances/{id:int}/monitoring", SetMonitoringAsync)
            .RequireRateLimiting("haproxy-action");
        group.MapPost("/instances/{id:int}/test", TestAsync)
            .RequireRateLimiting("haproxy-action");
        group.MapPost("/instances/{id:int}/changes/preview", PreviewChangeAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/raw/changes/preview", PreviewRawChangeAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/listen/changes/preview", PreviewListenChangeAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/changes/{planId:int}/apply", ApplyChangeAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/config", ApplyConfigAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/instances/{id:int}/routes", UpdateRouteAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapDelete("/instances/{id:int}/routes", DeleteRouteAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/instances/{id:int}/frontends/{frontend}", UpdateFrontendAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/frontends/{frontend}/binds", CreateBindAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/instances/{id:int}/frontends/{frontend}/binds/{bindName}",
                UpdateBindAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapDelete("/instances/{id:int}/frontends/{frontend}/binds/{bindName}",
                DeleteBindAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/instances/{id:int}/backends/{backend}", UpdateBackendAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/backends", CreateBackendAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapDelete("/instances/{id:int}/backends/{backend}", DeleteBackendAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/backends/{backend}/rename",
                RenameBackendAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/backends/{backend}/servers",
                CreateServerAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/instances/{id:int}/backends/{backend}/servers/{server}",
                UpdateServerAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapDelete("/instances/{id:int}/backends/{backend}/servers/{server}",
                DeleteServerAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/servers/delete",
                DeleteServersAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/instances/{id:int}/backends/{backend}/health-check",
                UpdateHealthCheckAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/refresh", RefreshAsync)
            .RequireRateLimiting("haproxy-action");
        group.MapPost("/instances/{id:int}/server-actions", ServerActionAsync)
            .RequireRateLimiting("haproxy-action");
        group.MapGet("/instances/{id:int}/routes", ListRoutesAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/instances/{id:int}/servers", ListServersAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/instances/{id:int}/deployments", DeploymentsAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/instances/{id:int}/configuration", ConfigurationAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/instances/{id:int}/raw", GetRawAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapPost("/instances/{id:int}/raw/validate", ValidateRawAsync)
            .RequireRateLimiting("haproxy-action");
        group.MapPut("/instances/{id:int}/raw", ApplyRawAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapGet("/instances/{id:int}/live", LiveAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/instances/{id:int}/metrics", MetricsAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/instances/{id:int}/metrics/series", MetricsSeriesAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/overview/live", OverviewLiveAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/overview", GlobalMetricsAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/routes", GlobalRoutesAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/servers", GlobalServersAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/instances/{id:int}/protocol", ProtocolAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/instances/{id:int}/protocol/live", ProtocolLiveAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapGet("/snapshots", ListSnapshotsAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapPost("/snapshots/{snapshotId:int}/rollback", RollbackSnapshotAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapGet("/instances/{id:int}/certificates", ListCertificatesAsync)
            .RequireRateLimiting("haproxy-read");
        group.MapPost("/instances/{id:int}/certificates", UploadCertificateAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPut("/instances/{id:int}/certificates/{name}", ReplaceCertificateAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/instances/{id:int}/certificates/{name}/adopt", AdoptCertificateAsync)
            .RequireRateLimiting("haproxy-action");
        group.MapDelete("/instances/{id:int}/certificates/{name}", DeleteCertificateAsync)
            .RequireRateLimiting("haproxy-apply");
        group.MapPost("/discovery/run", RunDiscoveryAsync)
            .RequireRateLimiting("haproxy-action");
    }

    private static async Task<IResult> ListAsync(
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var serverId = PageRequest.IntQuery(http, "serverId");
        var accessInfo = await access.GetAsync(user, ct);
        if (accessInfo.OperatorEnvironmentIds.Count == 0)
            return Results.Ok(Array.Empty<HaproxyInstanceDto>());

        var operatorIds = accessInfo.OperatorEnvironmentIds.ToList();
        var query = db.HaproxyInstances.AsNoTracking()
            .Where(x => operatorIds.Contains(x.Server!.ProviderEnvironmentId));
        if (serverId is not null)
            query = query.Where(x => x.ServerId == serverId.Value);

        var items = await query
            .OrderBy(x => x.Server!.Name)
            .ThenBy(x => x.Id)
            .Select(x => new HaproxyInstanceDto(
                x.Id,
                x.ServerId,
                x.Server!.Name,
                x.Server.ProviderEnvironmentId,
                x.Server.ProviderEnvironment!.Provider!.Name + " / " +
                x.Server.ProviderEnvironment.EnvironmentDefinition!.Name,
                x.ServerApplicationId,
                x.ClusterId,
                x.Cluster != null ? x.Cluster.Name : null,
                x.ServerApplication != null
                    ? x.ServerApplication.HaRole
                    : null,
                x.Name,
                x.BaseUrl,
                x.Transport,
                x.ApiHost,
                x.ApiPort,
                x.ApiVersion,
                x.EffectiveApiVersion,
                x.MonitoringChoice,
                x.DiscoveryStatus,
                x.DetectedVersion,
                x.DetectedConfigPath,
                x.LastSeenAt,
                x.LastTestAt,
                x.LastTestStatus,
                x.LastTestDetail,
                x.LastRefreshAt,
                x.LastRefreshStatus,
                x.LastRefreshDetail,
                x.Routes.Count,
                x.Servers.Count,
                x.Certificates.Count,
                x.Username,
                x.StatsUsername,
                x.StatsBaseUrl,
                x.CaPem,
                x.Username != null && x.EncryptedPassword != null,
                x.AllowSelfSigned,
                x.ConfigurationVersion,
                x.MonitoringChangedAt))
            .ToListAsync(ct);

        return Results.Ok(items.Select(x => x with
        {
            LastSeenAt = AsUtc(x.LastSeenAt),
            LastTestAt = AsUtc(x.LastTestAt),
            LastRefreshAt = AsUtc(x.LastRefreshAt),
            MonitoringChangedAt = AsUtc(x.MonitoringChangedAt)
        }).ToList());
    }

    private static DateTime? AsUtc(DateTime? value) =>
        value is null ? null : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc);

    /// <summary>
    /// Compares the running raw configuration of every node in the cluster by
    /// hashing it. A node whose configuration cannot be read is reported as
    /// unavailable and makes the overall result unknown.
    /// </summary>
    private static async Task<IResult> ClusterConsistencyAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        CancellationToken ct)
    {
        var cluster = await db.HaproxyClusters.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Cluster HAProxy", id);
        await access.RequireOperatorAsync(
            user, [cluster.ProviderEnvironmentId], ct);

        var instances = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .Where(x => x.ClusterId == id)
            .OrderBy(x => x.Name).ThenBy(x => x.Id)
            .ToListAsync(ct);

        var nodes = new List<HaproxyClusterConsistencyNodeDto>(instances.Count);
        foreach (var instance in instances)
        {
            if (instance.ApiVersion == "stats")
            {
                nodes.Add(new HaproxyClusterConsistencyNodeDto(instance.Id,
                    instance.Name, null,
                    "La configurazione raw richiede la Data Plane API."));
                continue;
            }
            if (string.IsNullOrEmpty(instance.Username) ||
                string.IsNullOrEmpty(instance.EncryptedPassword))
            {
                nodes.Add(new HaproxyClusterConsistencyNodeDto(instance.Id,
                    instance.Name, null,
                    "Credenziali Data Plane API non configurate."));
                continue;
            }
            try
            {
                await using var client = await clients.CreateAsync(
                    instance, instance.Server!, ct);
                var result = await client.GetRawConfigurationAsync(ct);
                var hash = Convert.ToHexString(SHA256.HashData(
                        Encoding.UTF8.GetBytes(result.Raw)))
                    .ToLowerInvariant();
                nodes.Add(new HaproxyClusterConsistencyNodeDto(
                    instance.Id, instance.Name, hash, null));
            }
            catch (Exception exception)
                when (exception is ApiException or HttpRequestException
                    or InvalidOperationException or ArgumentException
                    or TaskCanceledException)
            {
                nodes.Add(new HaproxyClusterConsistencyNodeDto(instance.Id,
                    instance.Name, null, Trim(exception.Message, 200)));
            }
        }

        var hashes = nodes
            .Where(x => x.ConfigHash is not null)
            .Select(x => x.ConfigHash!)
            .Distinct()
            .Count();
        bool? consistent = nodes.Count == 0
            ? true
            : nodes.Any(x => x.ConfigHash is null)
                ? null
                : hashes <= 1;
        return Results.Ok(new HaproxyClusterConsistencyDto(
            cluster.Id, consistent, nodes));
    }

    private static async Task<IResult> ListClustersAsync(
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var info = await access.GetAsync(user, ct);
        if (info.AdminEnvironmentIds.Count == 0)
            return Results.Ok(Array.Empty<HaproxyClusterDto>());
        var ids = info.AdminEnvironmentIds.ToList();
        var clusters = await db.HaproxyClusters.AsNoTracking()
            .Where(x => ids.Contains(x.ProviderEnvironmentId))
            .OrderBy(x => x.Name)
            .Select(x => new
            {
                x.Id, x.ProviderEnvironmentId, x.Name, x.Mode, x.Vip,
                x.Notes, InstanceCount = x.Instances.Count
            })
            .ToListAsync(ct);
        var lastPlans = await db.HaproxyChangePlans.AsNoTracking()
            .Where(x => x.ClusterId != null && x.ParentPlanId == null)
            .GroupBy(x => x.ClusterId!.Value)
            .Select(g => new
            {
                ClusterId = g.Key,
                PlanId = g.OrderByDescending(x => x.Id).Select(x => x.Id)
                    .FirstOrDefault(),
                Status = g.OrderByDescending(x => x.Id)
                    .Select(x => x.Status).FirstOrDefault()
            })
            .ToListAsync(ct);
        var items = clusters.Select(x =>
        {
            var last = lastPlans.FirstOrDefault(p => p.ClusterId == x.Id);
            return new HaproxyClusterDto(
                x.Id, x.ProviderEnvironmentId, x.Name, x.Mode, x.Vip, x.Notes,
                x.InstanceCount,
                last?.Status == "RollbackFailed",
                last?.PlanId);
        }).ToList();
        return Results.Ok(items);
    }

    private static async Task<IResult> CreateClusterAsync(
        HaproxyClusterInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        CancellationToken ct)
    {
        var environmentId = input.ProviderEnvironmentId
                            ?? throw Guard.Unprocessable(
                                "ProviderEnvironmentId è obbligatorio.");
        await access.RequireAdminAsync(user, [environmentId], ct);
        var entity = new HaproxyCluster
        {
            ProviderEnvironmentId = environmentId,
            Name = Guard.Text(input.Name, "Name", 64),
            Mode = ClusterMode(input.Mode),
            Vip = Guard.OptionalText(input.Vip, "Vip", 200),
            Notes = Guard.OptionalText(input.Notes, "Notes", 500)
        };
        db.HaproxyClusters.Add(entity);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.cluster", "HaproxyCluster", entity.Id,
            detail: new { entity.Name, entity.Mode }), ct);
        return Results.Ok(new HaproxyClusterDto(
            entity.Id, entity.ProviderEnvironmentId, entity.Name,
            entity.Mode, entity.Vip, entity.Notes, 0, false, null));
    }

    private static async Task<IResult> UpdateClusterAsync(
        int id,
        HaproxyClusterInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        CancellationToken ct)
    {
        var entity = await db.HaproxyClusters
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Cluster HAProxy", id);
        await access.RequireAdminAsync(
            user, [entity.ProviderEnvironmentId], ct);
        if (input.ProviderEnvironmentId is not null &&
            input.ProviderEnvironmentId != entity.ProviderEnvironmentId)
            throw Guard.Unprocessable(
                "Il cluster non può cambiare ambiente.");
        entity.Name = Guard.Text(input.Name, "Name", 64);
        entity.Mode = ClusterMode(input.Mode);
        entity.Vip = Guard.OptionalText(input.Vip, "Vip", 200);
        entity.Notes = Guard.OptionalText(input.Notes, "Notes", 500);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.cluster", "HaproxyCluster", entity.Id,
            detail: new { entity.Name, entity.Mode }), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteClusterAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        CancellationToken ct)
    {
        var entity = await db.HaproxyClusters
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Cluster HAProxy", id);
        await access.RequireAdminAsync(
            user, [entity.ProviderEnvironmentId], ct);
        db.HaproxyClusters.Remove(entity);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.cluster.delete", "HaproxyCluster", id,
            detail: new { entity.Name }), ct);
        return Results.NoContent();
    }

    private static string ClusterMode(string? value)
    {
        var mode = value?.Trim().ToLowerInvariant() ?? "active-active";
        return mode is "active-active" or "active-passive"
            ? mode
            : throw Guard.Unprocessable(
                "Mode ammesso: active-active, active-passive.");
    }

    /// <summary>
    /// Proposed and decided route bindings, for the operator's environments.
    /// </summary>
    private static async Task<IResult> ListBindingsAsync(
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var info = await access.GetAsync(user, ct);
        var ids = info.OperatorEnvironmentIds.ToList();
        if (ids.Count == 0)
            return Results.Ok(Array.Empty<HaproxyRouteBindingDto>());
        var raw = await db.HaproxyRouteBindings.AsNoTracking()
            .Where(x => ids.Contains(
                x.HaproxyInstance!.Server!.ProviderEnvironmentId))
            .OrderBy(x => x.Status).ThenBy(x => x.Id)
            .Select(x => new
            {
                x.Id,
                x.HaproxyInstanceId,
                InstanceName = x.HaproxyInstance!.Name,
                x.HaproxyRouteSnapshotId,
                Host = x.HaproxyRouteSnapshot!.Host,
                Path = x.HaproxyRouteSnapshot.Path,
                Backend = x.HaproxyRouteSnapshot.Backend,
                x.ProxyRouteId,
                Route = x.ProxyRoute != null ? x.ProxyRoute.Route : null,
                VirtualHost = x.ProxyRoute != null ? x.ProxyRoute.VirtualHost : null,
                ApplicationId = x.ProxyRoute != null &&
                                x.ProxyRoute.TargetServerApplicationId != null
                    ? x.ProxyRoute.TargetServerApplication!.ApplicationVersion!
                        .ApplicationId
                    : (int?)null,
                x.Status,
                x.DecidedBy,
                x.DecidedAt,
                EnvironmentId = x.HaproxyInstance.Server!.ProviderEnvironmentId
            })
            .ToListAsync(ct);

        // Progetti: si riusa ApplicationEnvironment.Hostname + Project.Applications.
        var environmentIds = raw.Select(x => x.EnvironmentId).Distinct().ToList();
        var environmentHosts = await db.ApplicationEnvironments.AsNoTracking()
            .Where(x => environmentIds.Contains(x.EnvironmentDefinitionId) &&
                        x.Hostname != null)
            .Select(x => new
            {
                x.EnvironmentDefinitionId,
                x.Hostname,
                x.ApplicationId
            })
            .ToListAsync(ct);
        var projectLinks = await db.Set<ApplicationProject>().AsNoTracking()
            .Select(x => new { x.ApplicationsId, x.ProjectsId })
            .ToListAsync(ct);
        var projectNames = await db.Projects.AsNoTracking()
            .Select(x => new { x.Id, x.Name })
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);

        var result = raw.Select(row =>
        {
            var host = NormalizeHost(row.Host);
            var applicationIds = environmentHosts
                .Where(x => x.Hostname != null &&
                            x.EnvironmentDefinitionId == row.EnvironmentId &&
                            NormalizeHost(x.Hostname) == host)
                .Select(x => x.ApplicationId)
                .Distinct()
                .ToList();
            if (applicationIds.Count == 0 && row.ApplicationId is int appId)
                applicationIds.Add(appId);
            var projects = applicationIds
                .SelectMany(id => projectLinks
                    .Where(link => link.ApplicationsId == id)
                    .Select(link => link.ProjectsId))
                .Distinct()
                .Where(projectNames.ContainsKey)
                .Select(id => new HaproxyBindingProjectDto(id, projectNames[id]))
                .OrderBy(x => x.Name)
                .ToList();
            return new HaproxyRouteBindingDto(
                row.Id,
                row.HaproxyInstanceId,
                row.InstanceName,
                row.HaproxyRouteSnapshotId,
                row.Host,
                row.Path,
                row.Backend,
                row.ProxyRouteId,
                row.Route,
                row.VirtualHost,
                row.ApplicationId,
                row.Status,
                row.DecidedBy,
                row.DecidedAt,
                projects,
                applicationIds.Count == 0);
        }).ToList();
        return Results.Ok(result);
    }

    /// <summary>
    /// Inventory routes an admin can assign to a binding, limited to the
    /// environments they administer and narrowed by the free-text query.
    /// </summary>
    private static async Task<IResult> BindingRouteChoicesAsync(
        string? query,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var info = await access.GetAsync(user, ct);
        var ids = info.AdminEnvironmentIds.ToList();
        if (ids.Count == 0) return Results.Ok(Array.Empty<HaproxyRouteChoiceDto>());
        var text = query?.Trim().ToLowerInvariant() ?? "";
        var rows = await db.ProxyRoutes.AsNoTracking()
            .Where(x => ids.Contains(
                x.ProxyConnection!.SourceServer!.ProviderEnvironmentId))
            .Where(x => text == "" ||
                        (x.VirtualHost != null &&
                         x.VirtualHost.ToLower().Contains(text)) ||
                        x.Route.ToLower().Contains(text))
            .OrderBy(x => x.VirtualHost).ThenBy(x => x.Route)
            .Select(x => new HaproxyRouteChoiceDto(
                x.Id, x.Route, x.VirtualHost, x.ListenPort))
            .Take(200)
            .ToListAsync(ct);
        return Results.Ok(rows);
    }

    /// <summary>
    /// Bulk confirm of the suggested bindings the admin selected. A binding
    /// without a route to point at is skipped, never guessed: confirming means
    /// "this HAProxy route publishes that inventory route".
    /// </summary>
    private static async Task<IResult> ConfirmBindingsAsync(
        HaproxyRouteBindingBulkInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        CancellationToken ct)
    {
        var ids = (input.BindingIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
            throw Guard.Unprocessable("Nessun binding indicato.");
        var bindings = await db.HaproxyRouteBindings
            .Include(x => x.HaproxyInstance).ThenInclude(x => x!.Server)
            .Where(x => ids.Contains(x.Id))
            .ToListAsync(ct);
        if (bindings.Count == 0) throw Guard.NotFound("Binding HAProxy", 0);

        // Un solo controllo di permesso per tutti gli ambienti coinvolti.
        var environmentIds = bindings
            .Select(x => x.HaproxyInstance!.Server!.ProviderEnvironmentId)
            .Distinct()
            .ToList();
        await access.RequireAdminAsync(user, environmentIds, ct);

        var confirmed = 0;
        var skipped = 0;
        foreach (var binding in bindings)
        {
            if (binding.Status != "Suggested" || binding.ProxyRouteId is null)
            {
                skipped++;
                continue;
            }
            binding.Status = "Confirmed";
            binding.DecidedBy = user.Identity?.Name;
            binding.DecidedAt = DateTime.UtcNow;
            confirmed++;
        }
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.route-binding.bulk", "HaproxyRouteBinding", 0,
            detail: new { requested = ids.Count, confirmed, skipped }), ct);
        return Results.Ok(new HaproxyRouteBindingBulkResult(confirmed, skipped));
    }

    /// <summary>
    /// Host normalizzato per il confronto: senza schema, senza porta, senza
    /// punto finale e in minuscolo. `ApplicationEnvironment.Hostname` è un
    /// origin completo (es. http://host:8080), lo snapshot HAProxy è solo host.
    /// </summary>
    private static string NormalizeHost(string host)
    {
        var text = host.Trim();
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) text = text[(scheme + 3)..];
        var slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash];
        var colon = text.IndexOf(':');
        if (colon >= 0) text = text[..colon];
        return text.TrimEnd('.').ToLowerInvariant();
    }

    /// <summary>Confirms or ignores a suggested binding.</summary>
    private static async Task<IResult> DecideBindingAsync(
        int bindingId,
        HaproxyRouteBindingInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        CancellationToken ct)
    {
        var binding = await db.HaproxyRouteBindings
            .Include(x => x.HaproxyInstance).ThenInclude(x => x!.Server)
            .SingleOrDefaultAsync(x => x.Id == bindingId, ct)
            ?? throw Guard.NotFound("Binding HAProxy", bindingId);
        await access.RequireAdminAsync(
            user, [binding.HaproxyInstance!.Server!.ProviderEnvironmentId], ct);
        var status = input.Status?.Trim() ?? "";
        if (status is not ("Confirmed" or "Ignored"))
            throw Guard.Unprocessable("Stato ammesso: Confirmed, Ignored.");
        if (status == "Confirmed" && input.ProxyRouteId is null &&
            binding.ProxyRouteId is null)
            throw Guard.Unprocessable(
                "Confermare un binding richiede la rotta di inventario.");
        if (input.ProxyRouteId is int routeId)
        {
            var exists = await db.ProxyRoutes.AnyAsync(x => x.Id == routeId, ct);
            if (!exists) throw Guard.NotFound("Rotta proxy", routeId);
            binding.ProxyRouteId = routeId;
        }
        binding.Status = status;
        binding.DecidedBy = user.Identity?.Name;
        binding.DecidedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.route-binding", "HaproxyRouteBinding", bindingId,
            detail: new { status, binding.ProxyRouteId }), ct);
        return Results.NoContent();
    }

    /// <summary>
    /// Runtime action on every node of a cluster. The default target is the
    /// active node (the only HaRole=Primary), otherwise the caller picks one.
    /// Each node reports its own outcome; a node that fails does not stop the
    /// others because these actions are per node.
    /// </summary>
    private static async Task<IResult> ClusterStatusAsync(
        int id,
        HaproxyClusterActionInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyServerActionRunner runner,
        IAuditService audit,
        CancellationToken ct)
    {
        var cluster = await db.HaproxyClusters.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Cluster HAProxy", id);
        await access.RequireOperatorAsync(
            user, [cluster.ProviderEnvironmentId], ct);
        var nodes = await LoadClusterNodesAsync(db, id, ct);
        if (nodes.Count == 0)
            throw Guard.Unprocessable("Il cluster non ha nodi configurati.");
        var active = nodes.Count(x => string.Equals(
            x.ServerApplication?.HaRole, "Primary",
            StringComparison.OrdinalIgnoreCase)) == 1
            ? nodes.Single(x => string.Equals(
                x.ServerApplication?.HaRole, "Primary",
                StringComparison.OrdinalIgnoreCase))
            : null;
        var targets = input.InstanceId is int requested
            ? nodes.Where(x => x.Id == requested).ToList()
            : active is not null ? [active] : [];
        if (targets.Count == 0)
            throw new ApiException(StatusCodes.Status400BadRequest,
                "cluster_node_required",
                input.InstanceId is int
                    ? "Il nodo indicato non appartiene al cluster."
                    : "Scegliere il nodo: il cluster non ha un nodo attivo univoco.");

        var results = new List<HaproxyClusterActionNodeDto>();
        foreach (var node in targets)
        {
            try
            {
                await runner.ExecuteAsync(user, node.Id, input.Backend,
                    input.Server, input.Action, ct);
                results.Add(new HaproxyClusterActionNodeDto(
                    node.Id, node.Name, true, null));
            }
            catch (Exception exception) when (exception is not
                OperationCanceledException)
            {
                results.Add(new HaproxyClusterActionNodeDto(
                    node.Id, node.Name, false,
                    Trim(exception.Message, 300)));
            }
        }
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.cluster.status", "HaproxyCluster", id,
            detail: new
            {
                backend = input.Backend,
                server = input.Server,
                action = input.Action,
                nodes = results.Select(x => new
                {
                    x.InstanceId, x.InstanceName, x.Succeeded
                }).ToList()
            }), ct);
        if (results.All(x => !x.Succeeded))
            throw new ApiException(StatusCodes.Status502BadGateway,
                "cluster_action_failed",
                "Azione non riuscita su nessun nodo: " +
                string.Join("; ", results.Select(x => $"{x.InstanceName}: {x.Error}")));
        return Results.Ok(new HaproxyClusterActionDto(
            id, active?.Id, results));
    }

    private static async Task<IResult> UpdateAsync(
        int id,
        HaproxySettingsInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        HaproxyClientCache clientCache,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        await ApplySettingsAsync(instance, input, user, db, ct);
        await db.SaveChangesAsync(ct);
        await clientCache.InvalidateAsync(instance.Id);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.instance", "HaproxyInstance", instance.Id,
            detail: new { instance.Name, instance.Transport, instance.ApiPort }), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateAsync(
        HaproxyInstanceCreateInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        HaproxyClientCache clientCache,
        CancellationToken ct)
    {
        var serverId = input.ServerId
                       ?? throw Guard.Unprocessable("ServerId è obbligatorio.");
        var server = await db.Servers
            .Include(x => x.ProviderEnvironment!)
            .ThenInclude(x => x.Provider)
            .Include(x => x.ProviderEnvironment!)
            .ThenInclude(x => x.EnvironmentDefinition)
            .SingleOrDefaultAsync(x => x.Id == serverId, ct)
            ?? throw Guard.NotFound("Server", serverId);
        await access.RequireAdminAsync(user, [server.ProviderEnvironmentId], ct);

        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            Name = "",
            MonitoringChoice = "Undecided",
            DiscoverySource = "Manual",
            DiscoveryStatus = "CredentialsRequired"
        };
        instance.Server = server;
        await ApplySettingsAsync(instance, input.ToSettings(), user, db, ct);
        if (instance.ApiVersion == "stats" && instance.StatsBaseUrl is not null)
            instance.DiscoveryStatus = "Found";
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync(ct);
        await clientCache.InvalidateAsync(instance.Id);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.instance.create", "HaproxyInstance", instance.Id,
            serverId: server.Id,
            detail: new { instance.Name, instance.Transport, instance.ApiPort }), ct);
        return Results.Created(
            $"/api/haproxy/instances/{instance.Id}", ToDto(instance));
    }

    private static async Task<IResult> DeleteAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        HaproxyClientCache clientCache,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        db.HaproxyInstances.Remove(instance);
        await db.SaveChangesAsync(ct);
        await clientCache.InvalidateAsync(instance.Id);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.instance.delete", "HaproxyInstance", id,
            serverId: instance.ServerId,
            detail: new { instance.Name }), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DiscoveryAsync(
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var info = await access.GetAsync(user, ct);
        if (info.OperatorEnvironmentIds.Count == 0)
            return Results.Ok(Array.Empty<HaproxyDiscoveryItemDto>());
        var ids = info.OperatorEnvironmentIds.ToList();
        var items = await db.HaproxyInstances.AsNoTracking()
            .Where(x => ids.Contains(x.Server!.ProviderEnvironmentId))
            .OrderBy(x => x.MonitoringChoice == "Undecided" ? 0 : 1)
            .ThenBy(x => x.Server!.Name)
            .ThenBy(x => x.Id)
            .Select(x => new HaproxyDiscoveryItemDto(
                x.Id,
                x.ServerId,
                x.Server!.Name,
                x.Server.ProviderEnvironmentId,
                x.Server.ProviderEnvironment!.Provider!.Name + " / " +
                x.Server.ProviderEnvironment.EnvironmentDefinition!.Name,
                x.Name,
                x.BaseUrl,
                x.Transport,
                x.ApiVersion,
                x.MonitoringChoice,
                x.DiscoveryStatus,
                x.DetectedVersion,
                x.DetectedConfigPath,
                x.LastSeenAt,
                x.MonitoringChangedAt))
            .ToListAsync(ct);
        return Results.Ok(items.Select(x => x with
        {
            LastSeenAt = AsUtc(x.LastSeenAt),
            MonitoringChangedAt = AsUtc(x.MonitoringChangedAt)
        }).ToList());
    }

    private static async Task ApplySettingsAsync(
        HaproxyInstance instance,
        HaproxySettingsInput input,
        ClaimsPrincipal user,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var name = Guard.Text(input.Name, "Name", 64);
        var apiVersion = input.ApiVersion?.Trim().ToLowerInvariant() ?? "auto";
        if (apiVersion is not ("auto" or "v2" or "v3" or "stats"))
            throw Guard.Unprocessable("ApiVersion ammessa: auto, v2, v3, stats.");
        var statsOnly = apiVersion == "stats";
        var baseUrl = (input.BaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length > 300)
            throw Guard.Unprocessable("BaseUrl troppo lungo (max 300).");
        var baseUri = statsOnly ? null : HaproxyUrlRules.Parse(baseUrl, "BaseUrl");
        var transport = input.Transport?.Trim() ?? "SshForward";
        if (transport is not ("Direct" or "SshForward"))
            throw Guard.Unprocessable("Trasporto ammesso: Direct o SshForward.");
        var statsBaseUrl = OptionalUrl(input.StatsBaseUrl, "StatsBaseUrl");
        if (statsOnly && statsBaseUrl is null)
            throw Guard.Unprocessable(
                "In modalità solo stats serve l'URL della pagina stats.");
        var statsUri = statsBaseUrl is null ? null : new Uri(statsBaseUrl);
        var caPem = Guard.OptionalText(input.CaPem, "CaPem", 200_000);
        if (!string.IsNullOrWhiteSpace(caPem))
        {
            try
            {
                var certificates = new X509Certificate2Collection();
                certificates.ImportFromPem(caPem);
                if (certificates.Count == 0)
                    throw new FormatException();
            }
            catch (Exception exception) when (exception is CryptographicException
                                                  or FormatException
                                                  or ArgumentException)
            {
                throw Guard.Unprocessable(
                    "CaPem non contiene certificati PEM validi.");
            }
        }

        var apiHost = Guard.Text(input.ApiHost, "ApiHost", 200).Trim();
        var tlsUrl = statsOnly ? statsBaseUrl! : baseUrl;
        if (transport == "Direct" &&
            !tlsUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw Guard.Unprocessable("Direct richiede un URL https.");
        if (transport == "SshForward" &&
            tlsUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(caPem) &&
            !(input.AllowSelfSigned ?? false))
            throw Guard.Unprocessable(
                "Per https serve una CA oppure Accetta self-signed.");
        if (transport == "Direct" &&
            ((baseUri is not null &&
              !HaproxyUrlRules.HostMatchesServer(baseUri, instance.Server!)) ||
             (statsUri is not null &&
              !HaproxyUrlRules.HostMatchesServer(statsUri, instance.Server!))))
            EnvironmentAccessService.RequireSystemAdmin(user);
        if (transport == "SshForward" &&
            ((baseUri is not null &&
              !HaproxyUrlRules.HostMatchesServerOrLoopback(
                  baseUri, instance.Server!)) ||
             (statsUri is not null &&
              !HaproxyUrlRules.HostMatchesServerOrLoopback(
                  statsUri, instance.Server!)) ||
             !HaproxyUrlRules.HostMatchesServerOrLoopback(
                 apiHost, instance.Server!)))
            throw Guard.Unprocessable(
                "Con SshForward il target deve essere il server o loopback.");

        var apiPort = input.ApiPort ?? instance.ApiPort;
        if (apiPort is < 1 or > 65535)
            throw Guard.Unprocessable("ApiPort non valida.");

        if (input.ServerApplicationId is not null)
        {
            var belongs = await db.ServerApplications.AnyAsync(
                x => x.Id == input.ServerApplicationId.Value &&
                     x.ServerId == instance.ServerId, ct);
            if (!belongs)
                throw Guard.Unprocessable(
                    "Il deployment HAProxy non appartiene a questo server.");
        }
        if (input.ClusterId is not null)
        {
            var cluster = await db.HaproxyClusters.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == input.ClusterId.Value, ct)
                ?? throw Guard.NotFound("Cluster HAProxy", input.ClusterId.Value);
            if (cluster.ProviderEnvironmentId != instance.Server!.ProviderEnvironmentId)
                throw Guard.Unprocessable(
                    "Il cluster appartiene a un altro ambiente.");
        }

        instance.Name = name;
        instance.BaseUrl = baseUrl;
        instance.Transport = transport;
        instance.ApiHost = apiHost;
        instance.ApiPort = apiPort;
        instance.ApiVersion = apiVersion;
        instance.Username = Guard.OptionalText(input.Username, "Username", 100);
        instance.StatsUsername = Guard.OptionalText(
            input.StatsUsername, "StatsUsername", 100);
        instance.StatsBaseUrl = statsBaseUrl;
        instance.CaPem = caPem;
        instance.AllowSelfSigned = input.AllowSelfSigned ?? false;
        instance.ServerApplicationId = input.ServerApplicationId;
        instance.ClusterId = input.ClusterId;
        if (instance.EncryptedPassword is null && !statsOnly)
            instance.DiscoveryStatus = "CredentialsRequired";
    }

    private static async Task<IResult> UpdateSecretsAsync(
        int id,
        HaproxySecretsInput input,
        ClaimsPrincipal user,
        InfraOrgItDbContext db,
        CredentialCipher cipher,
        IAuditService audit,
        HaproxyClientCache clientCache,
        CancellationToken ct)
    {
        EnvironmentAccessService.RequireSystemAdmin(user);
        var instance = await db.HaproxyInstances
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);

        if (input.ClearPassword)
        {
            instance.EncryptedPassword = null;
            instance.PasswordKeyVersion = null;
        }
        else if (!string.IsNullOrWhiteSpace(input.Password))
        {
            var encrypted = cipher.Encrypt(input.Password);
            instance.EncryptedPassword = encrypted.Ciphertext;
            instance.PasswordKeyVersion = encrypted.KeyVersion;
        }

        if (input.ClearStatsPassword)
        {
            instance.EncryptedStatsPassword = null;
            instance.StatsPasswordKeyVersion = null;
        }
        else if (!string.IsNullOrWhiteSpace(input.StatsPassword))
        {
            var encrypted = cipher.Encrypt(input.StatsPassword);
            instance.EncryptedStatsPassword = encrypted.Ciphertext;
            instance.StatsPasswordKeyVersion = encrypted.KeyVersion;
        }

        if (instance.ApiVersion == "stats")
        {
            if (instance.MonitoringChoice == "Enabled")
                instance.DiscoveryStatus = "Found";
        }
        else if (instance.EncryptedPassword is null)
        {
            instance.DiscoveryStatus = "CredentialsRequired";
        }
        else if (instance.MonitoringChoice == "Enabled")
        {
            instance.DiscoveryStatus = "Found";
        }
        await db.SaveChangesAsync(ct);
        await clientCache.InvalidateAsync(instance.Id);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.secrets", "HaproxyInstance", instance.Id,
            detail: new
            {
                passwordSet = instance.EncryptedPassword is not null,
                statsPasswordSet = instance.EncryptedStatsPassword is not null
            }), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> SetMonitoringAsync(
        int id,
        MonitoringInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        HaproxyRefreshRunner refresher,
        HaproxyClientCache clientCache,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);

        var choice = input.Choice?.Trim() ?? "";
        if (choice is not ("Undecided" or "Enabled" or "Disabled"))
            throw Guard.Unprocessable(
                "Choice ammessa: Undecided, Enabled, Disabled.");

        instance.MonitoringChoice = choice;
        instance.MonitoringChangedAt = DateTime.UtcNow;
        instance.MonitoringChangedBy = user.Identity?.Name ?? "";
        var statsOnly = instance.ApiVersion == "stats";
        var ready = statsOnly
            ? instance.StatsBaseUrl is not null
            : instance.Username is not null && instance.EncryptedPassword is not null;
        if (choice == "Enabled")
            instance.DiscoveryStatus = ready ? "Found" : "CredentialsRequired";
        else if (choice == "Disabled")
            instance.DiscoveryStatus = "Inactive";

        await db.SaveChangesAsync(ct);
        await clientCache.InvalidateAsync(instance.Id);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.monitoring", "HaproxyInstance", instance.Id,
            detail: new { choice }), ct);
        if (choice == "Enabled" && ready)
            refresher.Start(instance.Id);
        return Results.NoContent();
    }

    private static async Task<IResult> TestAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyStatsClientFactory statsClients,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var statsOnly = instance.ApiVersion == "stats";
        if (statsOnly && instance.StatsBaseUrl is null)
            throw Guard.Unprocessable(
                "URL della pagina stats non configurato.");
        if (!statsOnly &&
            (string.IsNullOrEmpty(instance.Username) ||
             string.IsNullOrEmpty(instance.EncryptedPassword)))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            HaproxyConnectionTest result;
            if (statsOnly)
            {
                await using var statsClient = await statsClients.CreateAsync(
                    instance, instance.Server, ct);
                var rows = HaproxyStatsCsv.ParseStats(
                    await statsClient.GetCsvAsync(ct));
                instance.EffectiveApiVersion = "stats";
                result = new HaproxyConnectionTest(
                    "stats", null, rows.Count, DateTime.UtcNow);
            }
            else
            {
                await using var client = await clients.CreateAsync(
                    instance, instance.Server, ct);
                result = await client.TestAsync(ct);
            }
            instance.LastTestAt = result.At;
            instance.LastTestStatus = "Ok";
            instance.LastTestDetail = null;
            instance.DiscoveryStatus = "Ready";
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.test", "HaproxyInstance", instance.Id,
                detail: new { result.ApiVersion, result.HaproxyVersion }), ct);
            return Results.Ok(result);
        }
        catch (Exception)
        {
            instance.LastTestAt = DateTime.UtcNow;
            instance.LastTestStatus = "Error";
            instance.LastTestDetail =
                "Errore nella comunicazione con la Data Plane API.";
            instance.DiscoveryStatus = "Unreachable";
            await db.SaveChangesAsync(CancellationToken.None);
            var (actorUserId, actorUsername, clientId) =
                AuditEntries.Actor(user);
            await audit.RecordAsync(new AuditEntry(
                "AdminChange", "haproxy.test", "Error",
                ActorUserId: actorUserId,
                ActorUsername: actorUsername,
                ClientId: clientId,
                TargetType: "HaproxyInstance",
                TargetId: instance.Id,
                ErrorCode: "downstream_error",
                Detail: new { error = "downstream_error" }), ct);
            return Results.Json(
                new { message = "Errore nella comunicazione con la Data Plane API." },
                statusCode: 502);
        }
    }

    private static async Task<IResult> ApplyConfigAsync(
        int id,
        HaproxyConfigInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.ApplyConfigAsync(input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.config.apply", "HaproxyInstance", id,
                detail: new
                {
                    input.FrontendName,
                    input.BackendName,
                    input.Host,
                    input.Path,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.config.apply", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.config.apply", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> ConfigurationAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        IAuditService audit,
        HttpContext http,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var accessInfo = await access.GetAsync(user, ct);
        var isAdmin = accessInfo.AdminEnvironmentIds.Contains(
            instance.Server.ProviderEnvironmentId);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La lettura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.ReadConfigurationAsync(isAdmin, ct);
            result = result with { Raw = HaproxyUserlists.Mask(result.Raw) };
            if (!isAdmin)
                result = result with
                {
                    Raw = "",
                    Reloads = result.Reloads
                        .Select(reload => reload with { Response = null })
                        .ToList()
                };
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.config.invalid", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.config.invalid", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private const int MaxRawConfigLength = 1_000_000;

    private static async Task<(HaproxyInstance Instance, Server Server)>
        LoadDataPlaneTargetAsync(
            int id,
            ClaimsPrincipal user,
            EnvironmentAccessService access,
            InfraOrgItDbContext db,
            bool admin,
            CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        IReadOnlyCollection<int> environmentIds =
            [instance.Server!.ProviderEnvironmentId];
        if (admin)
            await access.RequireAdminAsync(user, environmentIds, ct);
        else
            await access.RequireOperatorAsync(user, environmentIds, ct);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La configurazione raw richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");
        return (instance, instance.Server);
    }

    private static string RawBody(HaproxyRawConfigInput input)
    {
        var raw = input.Raw ?? "";
        if (string.IsNullOrWhiteSpace(raw))
            throw Guard.Unprocessable("Raw è obbligatorio.");
        if (raw.Length > MaxRawConfigLength)
            throw Guard.Unprocessable(
                $"Raw troppo lungo (max {MaxRawConfigLength} caratteri).");
        return raw;
    }

    private static async Task<IResult> GetRawAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        IAuditService audit,
        HttpContext http,
        CancellationToken ct)
    {
        var target = await LoadDataPlaneTargetAsync(
            id, user, access, db, admin: true, ct);
        try
        {
            await using var client = await clients.CreateAsync(
                target.Instance, target.Server, ct);
            var result = await client.GetRawConfigurationAsync(ct);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.raw.read", "HaproxyInstance", id,
                detail: new { length = result.Raw.Length }), ct);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(
                new HaproxyRawConfigDto(
                    HaproxyUserlists.Mask(result.Raw),
                    result.ConfigurationVersion));
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.raw.read", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.raw.read", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> ValidateRawAsync(
        int id,
        HaproxyRawConfigInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        IAuditService audit,
        HttpContext http,
        CancellationToken ct)
    {
        var target = await LoadDataPlaneTargetAsync(
            id, user, access, db, admin: true, ct);
        var raw = RawBody(input);
        try
        {
            await using var client = await clients.CreateAsync(
                target.Instance, target.Server, ct);
            var current = await client.GetRawConfigurationAsync(ct);
            var restored = HaproxyUserlists.Restore(raw, current.Raw);
            await client.ValidateRawConfigurationAsync(restored, ct);
            return Results.Ok(new { valid = true });
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.config.invalid", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.config.invalid", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> ApplyRawAsync(
        int id,
        HaproxyRawConfigInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var target = await LoadDataPlaneTargetAsync(
            id, user, access, db, admin: true, ct);
        var expectedVersion = RequireConfigurationVersion(http);
        var raw = RawBody(input);
        try
        {
            await using var client = await clients.CreateAsync(
                target.Instance, target.Server, ct);
            var current = await client.GetRawConfigurationAsync(ct);
            var restored = HaproxyUserlists.Restore(raw, current.Raw);
            var result = await client.ApplyRawConfigurationAsync(
                restored, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.raw.apply", "HaproxyInstance", id,
                detail: new
                {
                    Length = restored.Length,
                    Sha256 = Convert.ToHexString(
                        SHA256.HashData(Encoding.UTF8.GetBytes(restored)))[..16],
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.raw.apply", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.raw.apply", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> UpdateRouteAsync(
        int id,
        HaproxyRouteUpdateRequest request,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        var key = request.Key;
        var input = request.Input;
        var snapshot = await db.HaproxyRouteSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.HaproxyInstanceId == id &&
                     x.Frontend == key.Frontend && x.Bind == key.Bind &&
                     x.Mode == key.Mode && x.Host == key.Host &&
                     x.Path == key.Path && x.Backend == key.Backend &&
                     x.IsDefault == key.IsDefault &&
                     x.RawCondition == key.RawCondition, ct)
            ?? throw RouteNotFound(key);
        if (!snapshot.IsDefault && (snapshot.Mode != "http" ||
            string.IsNullOrEmpty(snapshot.Host) || snapshot.RawCondition != null))
            throw Guard.Unprocessable(
                "La rotta selezionata non è modificabile.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = snapshot.IsDefault
                ? await client.UpdateDefaultBackendAsync(
                    snapshot.Frontend, input.BackendName ?? "", ct, expectedVersion)
                : await client.UpdateRouteAsync(
                    snapshot.Frontend, snapshot.Host, snapshot.Path,
                    snapshot.Backend, input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            object detail = snapshot.IsDefault
                ? new
                {
                    Old = new
                    {
                        key.Frontend,
                        key.Backend
                    },
                    New = new
                    {
                        input.BackendName
                    },
                    result.ReloadId,
                    result.Status
                }
                : new
                {
                    Old = new
                    {
                        key.Frontend,
                        key.Host,
                        key.Path,
                        key.Backend
                    },
                    New = new
                    {
                        input.Host,
                        input.Path,
                        input.BackendName
                    },
                    result.ReloadId,
                    result.Status
                };
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.route.update", "HaproxyInstance", id,
                detail: detail), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.route.update", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.route.update", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> DeleteRouteAsync(
        int id,
        [FromBody] HaproxyRouteKey key,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        var snapshot = await db.HaproxyRouteSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.HaproxyInstanceId == id &&
                     x.Frontend == key.Frontend && x.Bind == key.Bind &&
                     x.Mode == key.Mode && x.Host == key.Host &&
                     x.Path == key.Path && x.Backend == key.Backend &&
                     x.IsDefault == key.IsDefault &&
                     x.RawCondition == key.RawCondition, ct)
            ?? throw RouteNotFound(key);
        if (snapshot.IsDefault || snapshot.Mode != "http" ||
            string.IsNullOrEmpty(snapshot.Host) || snapshot.RawCondition != null)
            throw Guard.Unprocessable(
                "La rotta selezionata non è modificabile.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.DeleteRouteAsync(
                snapshot.Frontend, snapshot.Host, snapshot.Path,
                snapshot.Backend, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.route.delete", "HaproxyInstance", id,
                detail: new
                {
                    key.Frontend,
                    key.Host,
                    key.Path,
                    key.Backend,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.route.delete", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.route.delete", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> UpdateFrontendAsync(
        int id,
        string frontend,
        HaproxyFrontendUpdateInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.UpdateFrontendAsync(
                frontend, input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.frontend.update", "HaproxyInstance", id,
                detail: new
                {
                    Frontend = frontend,
                    input.Mode,
                    input.DefaultBackend,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.frontend.update", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.frontend.update", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> CreateBindAsync(
        int id,
        string frontend,
        HaproxyBindInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.CreateBindAsync(
                frontend, input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.bind.create", "HaproxyInstance", id,
                detail: new
                {
                    Frontend = frontend,
                    input.Address,
                    input.Port,
                    input.Ssl,
                    input.SslCertificate,
                    input.Alpn,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.bind.create", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.bind.create", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> UpdateBindAsync(
        int id,
        string frontend,
        string bindName,
        HaproxyBindInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.UpdateBindAsync(
                frontend, bindName, input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.bind.update", "HaproxyInstance", id,
                detail: new
                {
                    Frontend = frontend,
                    BindName = bindName,
                    input.Address,
                    input.Port,
                    input.Ssl,
                    input.SslCertificate,
                    input.Alpn,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.bind.update", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.bind.update", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> DeleteBindAsync(
        int id,
        string frontend,
        string bindName,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.DeleteBindAsync(
                frontend, bindName, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.bind.delete", "HaproxyInstance", id,
                detail: new
                {
                    Frontend = frontend,
                    BindName = bindName,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.bind.delete", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.bind.delete", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    /// <summary>
    /// Renames a backend: the Data Plane rename runs in one transaction, then
    /// the route and server snapshots of the instance move to the new name in
    /// place so the manual bindings keep pointing at the same rows. Rows already
    /// carrying the new name are stale (the configuration had no backend with
    /// that name, otherwise the rename answers 409) and are dropped first, so
    /// the unique indexes cannot collide.
    /// </summary>
    private static async Task<IResult> RenameBackendAsync(
        int id,
        string backend,
        HaproxyBackendRenameInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        CredentialCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        var newBackend = (input.Name ?? "").Trim();
        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.RenameBackendAsync(
                backend, input, ct, expectedVersion,
                token => SnapshotBeforeRenameAsync(
                    client, db, cipher, instance.Id, user, token));
            await clientCache.InvalidateAsync(id);
            await RenameSnapshotBackendAsync(db, id, backend, newBackend, ct);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.backend.rename", "HaproxyInstance", id,
                detail: new
                {
                    From = backend,
                    To = newBackend,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.backend.rename", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.backend.rename",
                id, exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    /// <summary>
    /// Moves the route and server snapshots of an instance to the renamed
    /// backend in one database transaction, preserving row ids and with them the
    /// manual bindings. Stale rows already carrying the new name are dropped
    /// first so the unique indexes cannot collide.
    /// </summary>
    private static async Task RenameSnapshotBackendAsync(
        InfraOrgItDbContext db, int instanceId, string oldBackend,
        string newBackend, CancellationToken ct)
    {
        await using var transaction =
            await db.Database.BeginTransactionAsync(ct);
        await db.HaproxyRouteSnapshots
            .Where(x => x.HaproxyInstanceId == instanceId &&
                        x.Backend == newBackend)
            .ExecuteDeleteAsync(ct);
        await db.HaproxyServerSnapshots
            .Where(x => x.HaproxyInstanceId == instanceId &&
                        x.Backend == newBackend)
            .ExecuteDeleteAsync(ct);
        await db.HaproxyRouteSnapshots
            .Where(x => x.HaproxyInstanceId == instanceId &&
                        x.Backend == oldBackend)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Backend, newBackend),
                ct);
        await db.HaproxyServerSnapshots
            .Where(x => x.HaproxyInstanceId == instanceId &&
                        x.Backend == oldBackend)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Backend, newBackend),
                ct);
        await transaction.CommitAsync(ct);
    }

    private static async Task<IResult> CreateBackendAsync(
        int id,
        HaproxyBackendCreateInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.CreateBackendAsync(
                input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.backend.create", "HaproxyInstance", id,
                detail: new
                {
                    Backend = input.Name,
                    input.Mode,
                    input.Balance,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.backend.create", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.backend.create", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> UpdateBackendAsync(
        int id,
        string backend,
        HaproxyBackendUpdateInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.UpdateBackendAsync(
                backend, input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.backend.update", "HaproxyInstance", id,
                detail: new
                {
                    Backend = backend,
                    input.Mode,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.backend.update", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.backend.update", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> CreateServerAsync(
        int id,
        string backend,
        HaproxyServerInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.CreateServerAsync(
                backend, input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.server.create", "HaproxyInstance", id,
                detail: new
                {
                    Backend = backend,
                    input.Name,
                    input.Address,
                    input.Port,
                    input.CheckEnabled,
                    input.Weight,
                    input.Backup,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.server.create", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.server.create", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> UpdateServerAsync(
        int id,
        string backend,
        string server,
        HaproxyServerInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.UpdateServerAsync(
                backend, server, input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.server.update", "HaproxyInstance", id,
                detail: new
                {
                    Backend = backend,
                    Server = server,
                    input.Name,
                    input.Address,
                    input.Port,
                    input.CheckEnabled,
                    input.Weight,
                    input.Backup,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.server.update", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.server.update", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    /// <summary>
    /// The pre-delete snapshot is mandatory: a delete without a snapshot could
    /// not be rolled back, so a configuration that cannot be read refuses the
    /// delete with the same 502 the rest of the write path gives.
    /// </summary>
    private static async Task SnapshotBeforeDeleteAsync(
        HaproxyClient client,
        InfraOrgItDbContext db,
        CredentialCipher cipher,
        int instanceId,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var current = await client.GetRawConfigurationAsync(ct);
        RequireSnapshotSource(current.ConfigurationVersion, current.Raw);
        await SnapshotAsync(db, cipher, instanceId, user,
            current.ConfigurationVersion, current.Raw, "Pre-delete", null, ct);
    }

    private static async Task SnapshotBeforeRenameAsync(
        HaproxyClient client,
        InfraOrgItDbContext db,
        CredentialCipher cipher,
        int instanceId,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var current = await client.GetRawConfigurationAsync(ct);
        RequireSnapshotSource(current.ConfigurationVersion, current.Raw);
        await SnapshotAsync(db, cipher, instanceId, user,
            current.ConfigurationVersion, current.Raw, "Pre-rename", null, ct);
    }

    /// <summary>
    /// A snapshot needs both a version and a body; without them the delete would
    /// look done but have no way back.
    /// </summary>
    internal static void RequireSnapshotSource(
        int? configurationVersion, string raw)
    {
        if (configurationVersion is null || string.IsNullOrEmpty(raw))
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Snapshot pre-eliminazione non disponibile: eliminazione annullata.");
    }

    private static async Task<IResult> DeleteServerAsync(
        int id,
        string backend,
        string server,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        CredentialCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.DeleteServerAsync(
                backend, server, ct, expectedVersion,
                token => SnapshotBeforeDeleteAsync(
                    client, db, cipher, instance.Id, user, token));
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.server.delete", "HaproxyInstance", id,
                detail: new
                {
                    Backend = backend,
                    Server = server,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.server.delete", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.server.delete", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    /// <summary>
    /// Deletes several servers in one Data Plane transaction: a single commit
    /// and reload for the whole list. The snapshot is taken once, after every
    /// target has been checked, so a refused list leaves no snapshot behind.
    /// </summary>
    private static async Task<IResult> DeleteServersAsync(
        int id,
        [FromBody] IReadOnlyList<HaproxyServerDeleteTarget>? targets,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        CredentialCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");
        if (targets is null || targets.Count == 0)
            throw Guard.Unprocessable("Elenco server vuoto.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.DeleteServersAsync(
                targets, ct, expectedVersion,
                token => SnapshotBeforeDeleteAsync(
                    client, db, cipher, instance.Id, user, token));
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.server.delete.bulk", "HaproxyInstance", id,
                detail: new
                {
                    Servers = targets.Select(x => new { x.Backend, x.Server })
                        .ToArray(),
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.server.delete.bulk", id, exception);
            await AuditConfigErrorAsync(audit, user,
                "haproxy.server.delete.bulk", id, exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> DeleteBackendAsync(
        int id,
        string backend,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        CredentialCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.DeleteBackendAsync(
                backend, ct, expectedVersion,
                token => SnapshotBeforeDeleteAsync(
                    client, db, cipher, instance.Id, user, token));
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.backend.delete", "HaproxyInstance", id,
                detail: new
                {
                    Backend = backend,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException exception) when
            (exception.Code == "backend_in_use")
        {
            await audit.RecordAsync(AuditEntries.Failure(
                user, "haproxy.backend.delete", "HaproxyInstance", id,
                "backend_in_use", detail: new { Backend = backend }), ct);
            throw;
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.backend.delete", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.backend.delete", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> UpdateHealthCheckAsync(
        int id,
        string backend,
        HaproxyHealthCheckInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        RequireClusterWriteConfirmation(http, instance);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La scrittura della configurazione richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var result = await client.UpdateHealthCheckAsync(
                backend, input, ct, expectedVersion);
            await clientCache.InvalidateAsync(id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.healthcheck.update", "HaproxyInstance", id,
                detail: new
                {
                    Backend = backend,
                    input.Type,
                    input.Method,
                    input.Uri,
                    input.Host,
                    input.ExpectedStatus,
                    result.ReloadId,
                    result.Status
                }), ct);
            return Results.Ok(result);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.healthcheck.update", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.healthcheck.update", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> RefreshAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyRefreshRunner refresher,
        IAuditService audit,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        try
        {
            var result = await refresher.RefreshAsync(instance.Id, ct);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.refresh", "HaproxyInstance", instance.Id,
                detail: new { result.Routes, result.Servers, result.Certificates }), ct);
            return Results.Ok(result);
        }
        catch (Exception)
        {
            return Results.Json(
                new { message = "Errore nella comunicazione con la Data Plane API." },
                statusCode: 502);
        }
    }

    private static async Task<IResult> ListRoutesAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var snapshots = await db.HaproxyRouteSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id)
            .OrderBy(x => x.Frontend).ThenBy(x => x.Host).ThenBy(x => x.Path)
            .ToListAsync(ct);
        var inventory = await LoadRouteInventoryAsync(db, instance.ServerId, ct);
        var items = snapshots.Select(x =>
        {
            var match = MatchRoute(
                inventory, x.Host, x.Path, FirstPort(x.Bind));
            return new HaproxyRouteDto(
                x.Id, x.Frontend, x.Bind, x.Mode, x.Host, x.Path, x.Backend,
                x.IsDefault, x.RawCondition, x.ConfigurationVersion,
                DateTime.SpecifyKind(x.CollectedAt, DateTimeKind.Utc),
                match?.Id,
                match is null
                    ? null
                    : $"{match.VirtualHost ?? "*"}{match.Route}" +
                      (match.MappedTo is null ? "" : $" → {match.MappedTo}"),
                match?.ApplicationName,
                match?.HostPort);
        }).ToList();
        return Results.Ok(items);
    }

    private static int? FirstPort(string bind)
    {
        var first = bind.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        return int.TryParse(first, out var port) ? port : null;
    }

    private static string NormalizePath(string? value) =>
        string.IsNullOrWhiteSpace(value) || value == "/" ? "/" : value;

    private sealed record RouteInventoryItem(
        int Id,
        string? VirtualHost,
        string? Route,
        int? ListenPort,
        string? MappedTo,
        string? ApplicationName,
        int? HostPort);

    private static Task<List<RouteInventoryItem>> LoadRouteInventoryAsync(
        InfraOrgItDbContext db, int serverId, CancellationToken ct) =>
        db.ProxyRoutes.AsNoTracking()
            .Where(x => x.ProxyConnection!.SourceServerId == serverId)
            .Select(x => new RouteInventoryItem(
                x.Id,
                x.VirtualHost,
                x.Route,
                x.ListenPort,
                x.MappedTo,
                x.TargetServerApplication == null
                    ? null
                    : x.TargetServerApplication.ApplicationVersion == null
                        ? null
                        : x.TargetServerApplication.ApplicationVersion.Application == null
                            ? null
                            : x.TargetServerApplication.ApplicationVersion.Application.Name,
                x.TargetServerApplication!.HostPort))
            .ToListAsync(ct);

    private static RouteInventoryItem? MatchRoute(
        List<RouteInventoryItem> inventory, string? host, string? path, int? port) =>
        inventory.FirstOrDefault(candidate =>
            string.Equals(candidate.VirtualHost, host,
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(NormalizePath(candidate.Route),
                NormalizePath(path), StringComparison.OrdinalIgnoreCase) &&
            (candidate.ListenPort is null || candidate.ListenPort == port));

    private const int MaxApplicationNames = 5;

    private static async Task<IResult> ListServersAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var snapshots = await db.HaproxyServerSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id)
            .OrderBy(x => x.Backend).ThenBy(x => x.Server)
            .ToListAsync(ct);
        var deployments = await db.ServerApplications.AsNoTracking()
            .Where(x => x.Server!.ProviderEnvironmentId ==
                instance.Server.ProviderEnvironmentId)
            .Include(x => x.Server)
            .Include(x => x.ApplicationVersion).ThenInclude(x => x!.Application)
            .ToListAsync(ct);
        Dictionary<string, List<string>>? backendApplications = null;
        var items = new List<HaproxyServerDto>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            var names = MatchApplicationsByAddress(
                deployments, snapshot.Address, instance.Server.IpAddress);
            if (names.Count == 0)
            {
                backendApplications ??= await LoadBackendApplicationsAsync(
                    db, id, instance.ServerId, ct);
                names = backendApplications.GetValueOrDefault(snapshot.Backend)
                    ?? [];
            }
            items.Add(new HaproxyServerDto(
                snapshot.Id, snapshot.Backend, snapshot.Server, snapshot.Address,
                snapshot.Status, snapshot.CheckStatus, snapshot.Weight,
                snapshot.Configured, snapshot.Runtime, snapshot.Check,
                snapshot.Backup,
                DateTime.SpecifyKind(snapshot.CollectedAt, DateTimeKind.Utc),
                names));
        }
        return Results.Ok(items);
    }

    private static async Task<IResult> DeploymentsAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var deployments = await db.ServerApplications.AsNoTracking()
            .Where(x => x.Server!.ProviderEnvironmentId ==
                instance.Server.ProviderEnvironmentId)
            .Include(x => x.Server)
            .Include(x => x.ApplicationVersion).ThenInclude(x => x!.Application)
            .ToListAsync(ct);
        var items = deployments
            .Where(x => x.Server is not null)
            .Select(x => new HaproxyDeploymentDto(
                x.ServerId,
                x.Server!.Name,
                x.Server.IpAddress,
                x.HostPort,
                x.ApplicationVersion?.Application?.Name))
            .OrderBy(x => x.ServerName, StringComparer.Ordinal)
            .ThenBy(x => x.HostPort)
            .ToList();
        return Results.Ok(items);
    }

    internal static IReadOnlyList<string> MatchApplicationsByAddress(
        List<ServerApplication> deployments, string? address,
        string? haproxyHostIp)
    {
        var (host, port) = ParseAddress(address);
        if (host.Length == 0 || port is null) return [];
        if ((host is "127.0.0.1" or "localhost" or "::1" or "0:0:0:0:0:0:0:1")
            && !string.IsNullOrWhiteSpace(haproxyHostIp))
            host = haproxyHostIp;
        return deployments
            .Where(x => x.HostPort == port &&
                x.Server is not null &&
                string.Equals(x.Server.IpAddress, host,
                    StringComparison.OrdinalIgnoreCase) &&
                x.ApplicationVersion?.Application is not null)
            .Select(x => x.ApplicationVersion!.Application!.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .Take(MaxApplicationNames)
            .ToList();
    }

    private static (string Host, int? Port) ParseAddress(string? address)
    {
        var value = address?.Trim() ?? "";
        if (value.Length == 0) return ("", null);
        if (value[0] == '[')
        {
            var end = value.IndexOf(']');
            if (end > 0)
            {
                var rest = value[(end + 1)..].TrimStart(':');
                return (value[1..end],
                    int.TryParse(rest, out var bracketed) ? bracketed : null);
            }
        }
        var colon = value.LastIndexOf(':');
        if (colon > 0 && !value[..colon].Contains(':') &&
            int.TryParse(value[(colon + 1)..], out var port))
            return (value[..colon], port);
        return (value, null);
    }

    private static async Task<Dictionary<string, List<string>>>
        LoadBackendApplicationsAsync(
            InfraOrgItDbContext db, int instanceId, int serverId,
            CancellationToken ct)
    {
        var snapshots = await db.HaproxyRouteSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId)
            .ToListAsync(ct);
        var inventory = await LoadRouteInventoryAsync(db, serverId, ct);
        var collected = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            var name = MatchRoute(
                inventory, snapshot.Host, snapshot.Path,
                FirstPort(snapshot.Bind))?.ApplicationName;
            if (name is null) continue;
            if (!collected.TryGetValue(snapshot.Backend, out var names))
            {
                names = [];
                collected[snapshot.Backend] = names;
            }
            if (!names.Contains(name, StringComparer.Ordinal))
                names.Add(name);
        }
        return collected.ToDictionary(
            x => x.Key,
            x => x.Value
                .OrderBy(name => name, StringComparer.Ordinal)
                .Take(MaxApplicationNames)
                .ToList(),
            StringComparer.Ordinal);
    }


    private static async Task<IResult> OverviewLiveAsync(
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyMetricsCache cache,
        CancellationToken ct)
    {
        var info = await access.GetAsync(user, ct);
        if (info.OperatorEnvironmentIds.Count == 0)
            return Results.Ok(Array.Empty<HaproxyOverviewLiveDto>());
        var ids = info.OperatorEnvironmentIds.ToList();
        var instances = await db.HaproxyInstances.AsNoTracking()
            .Where(x => ids.Contains(x.Server!.ProviderEnvironmentId) &&
                        x.MonitoringChoice == "Enabled")
            .OrderBy(x => x.Server!.Name)
            .ThenBy(x => x.Name)
            .Select(x => new
            {
                x.Id,
                x.ServerId,
                x.Name,
                ServerName = x.Server!.Name
            })
            .ToListAsync(ct);
        var result = new List<HaproxyOverviewLiveDto>();
        foreach (var item in instances)
        {
            var live = cache.Get(item.Id);
            if (live is null) continue;
            result.Add(new HaproxyOverviewLiveDto(
                item.Id, item.ServerId, item.Name, item.ServerName,
                live.At, live.Series, live.Process));
        }
        return Results.Ok(result);
    }

    private static async Task<IResult> GlobalMetricsAsync(
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var info = await access.GetAsync(user, ct);
        if (info.OperatorEnvironmentIds.Count == 0)
            return Results.Ok(Array.Empty<HaproxyGlobalMetricsDto>());
        var minutes = Math.Clamp(
            PageRequest.IntQuery(http, "range") ?? 60, 5, 129_600);
        var resolution = minutes > 10_080 ? 5 : 1;
        var since = DateTime.UtcNow.AddMinutes(-minutes);
        var ids = info.OperatorEnvironmentIds.ToList();
        var instances = await db.HaproxyInstances.AsNoTracking()
            .Where(x => ids.Contains(x.Server!.ProviderEnvironmentId))
            .OrderBy(x => x.Server!.Name).ThenBy(x => x.Name)
            .Select(x => new { x.Id, x.Name })
            .ToListAsync(ct);
        var instanceIds = instances.Select(x => x.Id).ToList();
        var rows = await db.HaproxyMetricSamples.AsNoTracking()
            .Where(x => instanceIds.Contains(x.HaproxyInstanceId) &&
                        x.ResolutionMinutes == resolution &&
                        x.Bucket >= since)
            .OrderBy(x => x.HaproxyInstanceId)
            .ThenBy(x => x.Bucket)
            .ThenBy(x => x.Proxy)
            .ThenBy(x => x.Server)
            .ToListAsync(ct);
        var result = new List<HaproxyGlobalMetricsDto>();
        foreach (var instance in instances)
        {
            var instanceRows = rows.Where(x => x.HaproxyInstanceId == instance.Id);
            var previous = new Dictionary<string, HaproxyMetricSample>();
            var points = new Dictionary<DateTime, MetricAccumulator>();
            foreach (var row in instanceRows)
            {
                var key = $"{row.Kind}|{row.Proxy}|{row.Server}";
                previous.TryGetValue(key, out var before);
                previous[key] = row;
                if (!points.TryGetValue(row.Bucket, out var accumulator))
                    points[row.Bucket] = accumulator = new MetricAccumulator();
                accumulator.Add(row, before);
            }
            var list = Downsample(points.OrderBy(x => x.Key)
                .Select(x => x.Value.ToDto(x.Key))
                .ToList());
            result.Add(new HaproxyGlobalMetricsDto(instance.Id, instance.Name, list));
        }
        return Results.Ok(result);
    }

    private static async Task<IResult> GlobalRoutesAsync(
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var ids = await OperatorIdsAsync(access, user, ct);
        if (ids.Count == 0) return Results.Ok(Array.Empty<HaproxyGlobalRouteDto>());
        var limit = Math.Clamp(PageRequest.IntQuery(http, "limit") ?? 200, 1, 1000);
        var serverId = PageRequest.IntQuery(http, "serverId");
        var q = http.Request.Query["q"].ToString().Trim();
        var query = db.HaproxyRouteSnapshots.AsNoTracking()
            .Where(x => ids.Contains(x.HaproxyInstance!.Server!.ProviderEnvironmentId));
        if (serverId is not null)
            query = query.Where(x => x.HaproxyInstance!.ServerId == serverId.Value);
        if (q.Length > 0)
            query = query.Where(x => x.Host.Contains(q) || x.Backend.Contains(q));
        var items = await query.OrderBy(x => x.HaproxyInstanceId)
            .ThenBy(x => x.Host).ThenBy(x => x.Path)
            .Take(limit)
            .Select(x => new HaproxyGlobalRouteDto(
                x.HaproxyInstanceId, x.Id, x.Frontend, x.Bind, x.Mode,
                x.Host, x.Path, x.Backend, x.IsDefault, x.RawCondition,
                x.ConfigurationVersion, x.CollectedAt))
            .ToListAsync(ct);
        return Results.Ok(items);
    }

    private static async Task<IResult> GlobalServersAsync(
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var ids = await OperatorIdsAsync(access, user, ct);
        if (ids.Count == 0) return Results.Ok(Array.Empty<HaproxyGlobalServerDto>());
        var limit = Math.Clamp(PageRequest.IntQuery(http, "limit") ?? 200, 1, 1000);
        var serverId = PageRequest.IntQuery(http, "serverId");
        var q = http.Request.Query["q"].ToString().Trim();
        var query = db.HaproxyServerSnapshots.AsNoTracking()
            .Where(x => ids.Contains(x.HaproxyInstance!.Server!.ProviderEnvironmentId));
        if (serverId is not null)
            query = query.Where(x => x.HaproxyInstance!.ServerId == serverId.Value);
        if (q.Length > 0)
            query = query.Where(x => x.Backend.Contains(q) || x.Server.Contains(q));
        var items = await query.OrderBy(x => x.HaproxyInstanceId)
            .ThenBy(x => x.Backend).ThenBy(x => x.Server)
            .Take(limit)
            .Select(x => new HaproxyGlobalServerDto(
                x.HaproxyInstanceId, x.Id, x.Backend, x.Server, x.Address,
                x.Status, x.CheckStatus, x.Weight, x.Configured, x.Runtime,
                x.Check, x.Backup, x.CollectedAt))
            .ToListAsync(ct);
        return Results.Ok(items);
    }

    private static async Task<IResult> ProtocolLiveAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyStatsClientFactory statsClients,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        if (string.IsNullOrWhiteSpace(instance.StatsBaseUrl))
            throw Guard.Unprocessable(
                "Azione disponibile solo con la pagina stats configurata.");
        try
        {
            await using var client = await statsClients.CreateAsync(
                instance, instance.Server, ct);
            var (columns, rows) = HaproxyStatsCsv.SplitTable(
                await client.GetCsvAsync(ct));
            return Results.Ok(
                new HaproxyProtocolLiveDto(DateTime.UtcNow, columns, rows));
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_stats_failed",
                "Errore nella comunicazione con la pagina stats.", exception);
        }
    }

    private static async Task<List<int>> OperatorIdsAsync(
        EnvironmentAccessService access,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var info = await access.GetAsync(user, ct);
        return info.OperatorEnvironmentIds.ToList();
    }

    private static IReadOnlyList<HaproxyMetricPointDto> Downsample(
        List<HaproxyMetricPointDto> points, int max = 100)
    {
        if (points.Count <= max) return points;
        var size = (int)Math.Ceiling(points.Count / (double)max);
        var result = new List<HaproxyMetricPointDto>();
        for (var i = 0; i < points.Count; i += size)
        {
            var chunk = points.Skip(i).Take(size).ToList();
            result.Add(new HaproxyMetricPointDto(
                chunk[^1].Timestamp,
                chunk.Sum(x => x.Req),
                chunk.Sum(x => x.H4xx),
                chunk.Sum(x => x.H5xx),
                chunk.Sum(x => x.Bin),
                chunk.Sum(x => x.Bout),
                chunk.Sum(x => x.Scur),
                chunk.Sum(x => x.Qcur),
                (long)chunk.Average(x => x.Rtime),
                (long)chunk.Average(x => x.Ctime),
                (long)chunk.Average(x => x.Ttime),
                (long)chunk.Average(x => x.Qtime)));
        }
        return result;
    }

    private static async Task<IResult> ProtocolAsync(
        int id,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var kind = (http.Request.Query["kind"].ToString() is { Length: > 0 } value
            ? value
            : "frontend").ToLowerInvariant();
        if (kind is not ("frontend" or "backend" or "server"))
            throw Guard.Unprocessable("Kind ammesso: frontend, backend, server.");
        var bucket = await db.HaproxyProtocolMetricSamples.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id &&
                        x.ResolutionMinutes == 1 &&
                        x.Kind == kind)
            .OrderByDescending(x => x.Bucket)
            .Select(x => (DateTime?)x.Bucket)
            .FirstOrDefaultAsync(ct);
        if (bucket is null) return Results.Ok(Array.Empty<HaproxyProtocolDto>());
        var items = await db.HaproxyProtocolMetricSamples.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id &&
                        x.ResolutionMinutes == 1 &&
                        x.Kind == kind &&
                        x.Bucket == bucket.Value)
            .OrderBy(x => x.Proxy).ThenBy(x => x.Server)
            .Select(x => new HaproxyProtocolDto(
                x.Proxy, x.Server, x.H2Req, x.H2Sess, x.H3Req, x.H3Sess,
                x.H2OpenConnections, x.H2BackendOpenStreams,
                x.H2ConnErrors, x.H2StreamErrors, x.QuicHandshakeFail,
                x.QuicDroppedPkt, x.QuicLostPkt, x.QuicSentPkt,
                x.QuicRetryError, x.QuicTooShortDgram, x.QuicRxbufFull,
                x.QuicSocketFull, x.H3VersionFallback, x.H3ProtocolErrors,
                x.QuicTransportErrors, x.QpackEncoderErrors,
                x.QpackDecoderErrors, x.SslFailedHandshake, x.Bucket))
            .ToListAsync(ct);
        return Results.Ok(items.Select(x => x with
        {
            Bucket = DateTime.SpecifyKind(x.Bucket, DateTimeKind.Utc)
        }).ToList());
    }

    private static async Task<IResult> ServerActionAsync(
        int id,
        HaproxyServerActionInput input,
        ClaimsPrincipal user,
        HaproxyServerActionRunner runner,
        CancellationToken ct)
    {
        try
        {
            await runner.ExecuteAsync(
                user, id, input.Backend, input.Server, input.Action, ct);
            return Results.NoContent();
        }
        catch (Exception exception) when (exception is not ApiException)
        {
            return Results.Json(
                new { message = "Errore nella comunicazione con la Data Plane API." },
                statusCode: 502);
        }
    }

    private static async Task<IResult> ListCertificatesAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var items = await db.HaproxyCertificateSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id)
            .OrderBy(x => x.NotAfter).ThenBy(x => x.StorageName)
            .Select(x => new HaproxyCertificateDto(
                x.Id, x.StorageName, x.Path, x.Domains, x.Issuer,
                x.NotBefore, x.NotAfter, x.Size, x.CollectedAt,
                false, false))
            .ToListAsync(ct);
        var now = DateTime.UtcNow;
        return Results.Ok(items.Select(x => x with
        {
            CollectedAt = DateTime.SpecifyKind(x.CollectedAt, DateTimeKind.Utc),
            Expiring30 = CertificateExpiry.Within(
                x.NotAfter, now, CertificateExpiry.WarningDays),
            Expiring7 = CertificateExpiry.Within(
                x.NotAfter, now, CertificateExpiry.CriticalDays)
        }).ToList());
    }

    private static async Task<IResult> AdoptCertificateAsync(
        int id,
        string name,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        IAuditService audit,
        CancellationToken ct)
    {
        var loaded = await LoadCertificateTargetAsync(
            id, user, access, db, ct);
        var clean = SafeCertificateName(name);
        string? storagePem;
        try
        {
            await using var downloadClient = await clients.CreateAsync(
                loaded.Instance, loaded.Server, ct);
            storagePem = await downloadClient.DownloadCertificateAsync(clean, ct);
        }
        catch (Exception)
        {
            await audit.RecordAsync(AuditEntries.Failure(
                user, "haproxy.certificate.adopt", "HaproxyInstance", id,
                "data_plane_error",
                detail: new { storageName = clean }), ct);
            throw;
        }
        if (string.IsNullOrWhiteSpace(storagePem))
            throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Certificato HAProxy {clean} non trovato.");

        var publicPem = PublicCertificatePem(storagePem);
        var certificates = CertificateProbe.ParsePem(publicPem);
        if (certificates.Count == 0)
            throw Guard.Unprocessable(
                "Il certificato nello storage non è leggibile.");
        var leaf = certificates[0];
        var thumbprint = CertificateProbe.ThumbprintOf(leaf);
        var now = DateTime.UtcNow;

        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Thumbprint == thumbprint, ct);
        var created = certificate is null;
        if (certificate is null)
        {
            certificate = new Certificate
            {
                Name = CertificateNames.Sanitized(clean) ?? clean,
                Source = "Discovered",
                Status = CertificateProbe.CertificateStatus(
                    leaf.NotAfter.ToUniversalTime(), now,
                    CertificateExpiry.WarningDays),
                Subject = CertificateProbe.Clip(leaf.Subject, 500) ?? "",
                Issuer = CertificateProbe.Clip(leaf.Issuer, 500) ?? "",
                SerialNumber = CertificateProbe.Clip(leaf.SerialNumber, 100) ?? "",
                Thumbprint = thumbprint,
                NotBefore = leaf.NotBefore.ToUniversalTime(),
                NotAfter = leaf.NotAfter.ToUniversalTime(),
                SubjectAlternativeNames =
                    CertificateProbe.Clip(CertificateProbe.DnsNames(leaf), 1000) ?? "",
                KeyAlgorithm = CertificateProbe.KeyAlgorithmOf(leaf),
                HasPrivateKey = false,
                EnvironmentLabel = loaded.Instance.Name,
                RenewalDays = CertificateExpiry.WarningDays
            };
            db.Certificates.Add(certificate);
            await db.SaveChangesAsync(ct);
        }

        var version = await db.CertificateVersions
            .FirstOrDefaultAsync(x => x.CertificateId == certificate.Id &&
                                      x.Thumbprint == thumbprint, ct);
        if (version is null)
        {
            version = new CertificateVersion
            {
                CertificateId = certificate.Id,
                Pem = publicPem,
                Thumbprint = thumbprint,
                NotBefore = leaf.NotBefore.ToUniversalTime(),
                NotAfter = leaf.NotAfter.ToUniversalTime(),
                Issuer = CertificateProbe.Clip(leaf.Issuer, 500) ?? "",
                Subject = CertificateProbe.Clip(leaf.Subject, 500) ?? "",
                Source = certificate.Source
            };
            db.CertificateVersions.Add(version);
        }

        var host = CertificateProbe.NormalizeHost(
            CertificateProbe.DnsNames(leaf)?.Split(',')
                .FirstOrDefault(name => name.Length > 0)
            ?? leaf.GetNameInfo(X509NameType.DnsName, false));
        if (host is not null)
        {
            var target = await db.CertificateTargets.FirstOrDefaultAsync(
                x => x.HaproxyInstanceId == id && x.Host == host &&
                     x.Port == 443, ct);
            if (target is null)
            {
                target = new CertificateTarget
                {
                    Host = host,
                    Port = 443,
                    Source = "Manual",
                    HaproxyInstanceId = id,
                    EnvironmentLabel = loaded.Instance.Name
                };
                db.CertificateTargets.Add(target);
            }
            target.CertificateId = certificate.Id;
            target.MatchStatus = "Managed";
        }

        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.certificate.adopt", "HaproxyInstance", id,
            detail: new
            {
                storageName = clean,
                thumbprint,
                certificateId = certificate.Id,
                created
            }), ct);
        return Results.Ok(new
        {
            certificateId = certificate.Id,
            thumbprint,
            created
        });
    }

    private static string PublicCertificatePem(string pem) =>
        string.Join('\n',
            Regex.Matches(pem,
                    "-----BEGIN CERTIFICATE-----.+?-----END CERTIFICATE-----",
                    RegexOptions.Singleline)
                .Select(x => x.Value)) + "\n";

    private static async Task<IResult> PreviewChangeAsync(
        int id,
        HaproxyConfigInput input,
        int? clusterId,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        CredentialCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        var info = await access.GetAsync(user, ct);
        var visible = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (visible?.Server is null ||
            !info.OperatorEnvironmentIds.Contains(
                visible.Server.ProviderEnvironmentId))
            throw Guard.NotFound("Istanza HAProxy", id);
        var target = await LoadDataPlaneTargetAsync(
            id, user, access, db, admin: true, ct);
        var expectedVersion = RequireConfigurationVersion(http);
        if (clusterId is int targetClusterId)
        {
            var cluster = await db.HaproxyClusters.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == targetClusterId, ct)
                ?? throw new ApiException(StatusCodes.Status400BadRequest,
                    "cluster_instance_mismatch", "Cluster non trovato.");
            if (target.Instance.ClusterId != targetClusterId)
                throw new ApiException(StatusCodes.Status400BadRequest,
                    "cluster_instance_mismatch",
                    "L'istanza non appartiene al cluster indicato.");
            var nodes = await LoadClusterNodesAsync(db, targetClusterId, ct);
            var clusterPreview = await PreviewClusterChangeAsync(
                target.Instance, targetClusterId, input, clients, cipher, db,
                nodes, user, ct);
            return Results.Ok(clusterPreview);
        }
        await using var client = await clients.CreateAsync(
            target.Instance, target.Server, ct);
        var preview = await client.PreviewConfigAsync(input, ct, expectedVersion);
        var before = HaproxyUserlists.Mask(preview.BeforeRaw);
        var after = HaproxyUserlists.Mask(preview.AfterRaw);
        var diff = DiffLines(before, after);
        var warnings = PreviewWarnings(preview.BeforeRaw, input);
        var inputJson = JsonSerializer.Serialize(input);
        var encrypted = cipher.Encrypt(inputJson);
        var now = DateTime.UtcNow;
        var plan = new HaproxyChangePlan
        {
            HaproxyInstanceId = id,
            CreatedBy = user.Identity?.Name,
            ExpiresAt = now.AddMinutes(5),
            BaseVersion = expectedVersion,
            InputCiphertext = encrypted.Ciphertext,
            InputKeyVersion = encrypted.KeyVersion,
            DiffJson = JsonSerializer.Serialize(diff),
            WarningsJson = JsonSerializer.Serialize(warnings),
            Status = "Pending"
        };
        db.HaproxyChangePlans.Add(plan);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.change.preview", "HaproxyInstance", id,
            detail: new { planId = plan.Id, warnings = warnings.Count }), ct);
        return Results.Ok(new HaproxyChangePreviewDto(
            plan.Id, plan.ExpiresAt, diff, warnings));
    }

    private static async Task<IResult> PreviewRawChangeAsync(
        int id,
        HaproxyRawConfigInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        CredentialCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        var target = await LoadDataPlaneTargetAsync(
            id, user, access, db, admin: true, ct);
        var expectedVersion = RequireConfigurationVersion(http);
        var raw = RawBody(input);
        try
        {
            await using var client = await clients.CreateAsync(
                target.Instance, target.Server, ct);
            var current = await client.GetRawConfigurationAsync(ct);
            EnsureBaseVersion(current.ConfigurationVersion, expectedVersion);
            var patched = HaproxyUserlists.Restore(raw, current.Raw);
            await client.ValidateRawConfigurationAsync(patched, ct);
            var (diff, warnings) = await BuildChangeSummaryAsync(
                db, id, current.Raw, patched, ct);
            var encrypted = cipher.Encrypt(raw);
            var plan = await SavePlanAsync(
                db, id, user, "Raw", encrypted, expectedVersion, diff, warnings, ct);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.change.preview", "HaproxyInstance", id,
                detail: new { planId = plan.Id, kind = plan.Kind, warnings = warnings.Count }),
                ct);
            return Results.Ok(new HaproxyChangePreviewDto(
                plan.Id, plan.ExpiresAt, diff, warnings));
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.change.preview", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.change.preview", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<IResult> PreviewListenChangeAsync(
        int id,
        HaproxyListenInput input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        CredentialCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        var target = await LoadDataPlaneTargetAsync(
            id, user, access, db, admin: true, ct);
        var expectedVersion = RequireConfigurationVersion(http);
        var name = RequireListenName(input.Name);
        var block = RequireListenBlock(input.Block);
        try
        {
            await using var client = await clients.CreateAsync(
                target.Instance, target.Server, ct);
            var current = await client.GetRawConfigurationAsync(ct);
            EnsureBaseVersion(current.ConfigurationVersion, expectedVersion);
            var replaced = HaproxyConfigPatch.ReplaceListen(current.Raw, name, block)
                ?? throw Guard.Unprocessable($"Blocco listen {name} non trovato.");
            var patched = HaproxyUserlists.Restore(replaced, current.Raw);
            await client.ValidateRawConfigurationAsync(patched, ct);
            var (diff, warnings) = await BuildChangeSummaryAsync(
                db, id, current.Raw, patched, ct);
            var encrypted = cipher.Encrypt(
                JsonSerializer.Serialize(new HaproxyListenInput(name, block)));
            var plan = await SavePlanAsync(
                db, id, user, "Listen", encrypted, expectedVersion, diff, warnings, ct);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.change.preview", "HaproxyInstance", id,
                detail: new
                {
                    planId = plan.Id,
                    kind = plan.Kind,
                    listen = name,
                    warnings = warnings.Count
                }), ct);
            return Results.Ok(new HaproxyChangePreviewDto(
                plan.Id, plan.ExpiresAt, diff, warnings));
        }
        catch (ApiException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            LogInvalidConfig(http, "haproxy.change.preview", id, exception);
            await AuditConfigErrorAsync(audit, user, "haproxy.change.preview", id,
                exception, ct);
            throw Guard.Unprocessable("Configurazione HAProxy non valida.");
        }
        catch (Exception exception)
            when (exception is HttpRequestException or InvalidOperationException)
        {
            throw new ApiException(
                StatusCodes.Status502BadGateway, "haproxy_config_failed",
                "Errore nella comunicazione con la Data Plane API.", exception);
        }
    }

    private static async Task<(List<HaproxyDiffLineDto> Diff, IReadOnlyList<string> Warnings)>
        BuildChangeSummaryAsync(
            InfraOrgItDbContext db, int id, string before, string after,
            CancellationToken ct)
    {
        var diff = DiffLines(
            HaproxyUserlists.Mask(before), HaproxyUserlists.Mask(after));
        var certificates = await db.HaproxyCertificateSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id)
            .Select(x => x.NotAfter)
            .ToListAsync(ct);
        var warnings = HaproxyConfigWarnings.Analyze(
            before, after, certificates, DateTime.UtcNow);
        return (diff, warnings);
    }

    private static async Task<HaproxyChangePlan> SavePlanAsync(
        InfraOrgItDbContext db,
        int id,
        ClaimsPrincipal user,
        string kind,
        (string Ciphertext, int KeyVersion) input,
        int baseVersion,
        List<HaproxyDiffLineDto> diff,
        IReadOnlyList<string> warnings,
        CancellationToken ct)
    {
        var plan = new HaproxyChangePlan
        {
            HaproxyInstanceId = id,
            CreatedBy = user.Identity?.Name,
            Kind = kind,
            ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            BaseVersion = baseVersion,
            InputCiphertext = input.Ciphertext,
            InputKeyVersion = input.KeyVersion,
            DiffJson = JsonSerializer.Serialize(diff),
            WarningsJson = JsonSerializer.Serialize(warnings),
            Status = "Pending"
        };
        db.HaproxyChangePlans.Add(plan);
        await db.SaveChangesAsync(ct);
        return plan;
    }

    private static void EnsureBaseVersion(int? currentVersion, int expectedVersion)
    {
        if (currentVersion is int version && version != expectedVersion)
            throw new ApiException(
                StatusCodes.Status409Conflict, "configuration_drift",
                "La configurazione HAProxy è cambiata: ricaricare e riprovare.");
    }

    private static string RequireListenName(string? name)
    {
        var clean = name?.Trim() ?? "";
        if (clean.Length == 0 || clean.Any(char.IsWhiteSpace))
            throw Guard.Unprocessable("Nome del blocco listen non valido.");
        return clean;
    }

    private static string RequireListenBlock(string? block)
    {
        var clean = block ?? "";
        if (string.IsNullOrWhiteSpace(clean))
            throw Guard.Unprocessable("Il blocco listen è obbligatorio.");
        if (clean.Length > MaxRawConfigLength)
            throw Guard.Unprocessable(
                $"Blocco listen troppo lungo (max {MaxRawConfigLength} caratteri).");
        return clean;
    }

    private static string PatchListenTarget(string inputJson, string currentRaw)
    {
        var input = JsonSerializer.Deserialize<HaproxyListenInput>(inputJson)
            ?? throw new InvalidOperationException("Input del piano non valido.");
        var name = RequireListenName(input.Name);
        var block = RequireListenBlock(input.Block);
        var replaced = HaproxyConfigPatch.ReplaceListen(currentRaw, name, block)
            ?? throw new ApiException(
                StatusCodes.Status409Conflict, "listen_block_missing",
                $"Il blocco listen {name} non esiste più: ricaricare e riprovare.");
        return HaproxyUserlists.Restore(replaced, currentRaw);
    }

    private static async Task<int> SnapshotAsync(
        InfraOrgItDbContext db,
        CredentialCipher cipher,
        int instanceId,
        ClaimsPrincipal user,
        int? configurationVersion,
        string raw,
        string reason,
        int? planId,
        CancellationToken ct)
    {
        var encrypted = cipher.Encrypt(raw);
        var snapshot = new HaproxyConfigSnapshot
        {
            HaproxyInstanceId = instanceId,
            CreatedBy = user.Identity?.Name,
            ConfigurationVersion = configurationVersion,
            RawCiphertext = encrypted.Ciphertext,
            RawKeyVersion = encrypted.KeyVersion,
            Reason = reason,
            PlanId = planId
        };
        db.HaproxyConfigSnapshots.Add(snapshot);
        await db.SaveChangesAsync(ct);
        return snapshot.Id;
    }

    private static async Task<IResult> ApplyChangeAsync(
        int planId,
        int? canaryInstanceId,
        int? healthCheckTimeoutSeconds,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        HaproxyClusterLocks clusterLocks,
        CredentialCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        var plan = await db.HaproxyChangePlans
            .Include(x => x.HaproxyInstance).ThenInclude(x => x!.Server)
            .SingleOrDefaultAsync(x => x.Id == planId, ct);
        var info = await access.GetAsync(user, ct);
        if (plan?.HaproxyInstance?.Server is null ||
            !info.OperatorEnvironmentIds.Contains(
                plan.HaproxyInstance.Server.ProviderEnvironmentId))
            throw Guard.NotFound("Piano HAProxy", planId);
        await access.RequireAdminAsync(
            user, [plan.HaproxyInstance.Server.ProviderEnvironmentId], ct);
        if (plan.ParentPlanId is not null)
            throw new ApiException(StatusCodes.Status400BadRequest,
                "child_plan_not_appliable",
                "Il piano appartiene a un cluster: applicare il piano padre.");
        if (!string.Equals(plan.CreatedBy, user.Identity?.Name,
                StringComparison.OrdinalIgnoreCase))
            throw new ApiException(
                StatusCodes.Status403Forbidden, "forbidden",
                "Il piano può essere applicato solo dal creatore.");
        if (plan.ExpiresAt <= DateTime.UtcNow)
            throw new ApiException(
                StatusCodes.Status409Conflict, "plan_expired",
                "Il piano è scaduto: creare una nuova anteprima.");
        if (plan.InputKeyVersion is not int keyVersion)
            throw new ApiException(
                StatusCodes.Status409Conflict, "plan_invalid",
                "Il piano non ha una versione di chiave valida.");
        if (plan.ClusterId is int clusterId)
        {
            var nodes = await LoadClusterNodesAsync(db, clusterId, ct);
            if (nodes.Count == 0)
                throw new ApiException(StatusCodes.Status400BadRequest,
                    "cluster_instance_mismatch",
                    "Il cluster non ha nodi configurati.");
            var nowCluster = DateTime.UtcNow;
            var claimedCluster = await db.HaproxyChangePlans
                .Where(x => x.Id == planId && x.Status == "Pending" &&
                            x.AppliedAt == null)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.AppliedAt,
                    nowCluster), ct);
            if (claimedCluster == 0)
                throw new ApiException(
                    StatusCodes.Status409Conflict, "plan_applied",
                    "Il piano è già stato applicato o non è più disponibile.");
            return await ApplyClusterPlanAsync(plan,
                new HaproxyClusterApplyInput(canaryInstanceId,
                    healthCheckTimeoutSeconds),
                user, db, clients, clientCache, clusterLocks, cipher, audit,
                clusterId, nodes, ct);
        }
        if (canaryInstanceId is not null || healthCheckTimeoutSeconds is not null)
            throw new ApiException(StatusCodes.Status400BadRequest,
                "cluster_instance_mismatch",
                "Il piano non è un piano di cluster.");

        var now = DateTime.UtcNow;
        var claimed = await db.HaproxyChangePlans
            .Where(x => x.Id == planId && x.Status == "Pending" &&
                        x.AppliedAt == null)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.AppliedAt, now), ct);
        if (claimed == 0)
            throw new ApiException(
                StatusCodes.Status409Conflict, "plan_applied",
                "Il piano è già stato applicato o non è più disponibile.");

        var instance = plan.HaproxyInstance;
        if (instance.ApiVersion == "stats" ||
            string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
        {
            plan.Status = "Error";
            plan.LastError = "Credenziali Data Plane API non configurate.";
            await db.SaveChangesAsync(ct);
            throw Guard.Unprocessable(plan.LastError);
        }

        await using var client = await clients.CreateAsync(
            instance, instance.Server!, ct);
        try
        {
            var inputJson = cipher.Decrypt(
                plan.InputCiphertext, keyVersion);
            if (plan.Kind is "Raw" or "Listen")
            {
                var current = await client.GetRawConfigurationAsync(ct);
                var expectedVersion = plan.BaseVersion
                    ?? current.ConfigurationVersion ?? 0;
                var target = plan.Kind == "Raw"
                    ? HaproxyUserlists.Restore(inputJson, current.Raw)
                    : PatchListenTarget(inputJson, current.Raw);
                await client.ValidateRawConfigurationAsync(target, ct);
                await SnapshotAsync(db, cipher, instance.Id, user,
                    current.ConfigurationVersion, current.Raw, "Pre-apply",
                    plan.Id, ct);
                await client.ApplyRawConfigurationAsync(
                    target, ct, expectedVersion);
                var afterRaw = await client.GetRawConfigurationAsync(ct);
                await SnapshotAsync(db, cipher, instance.Id, user,
                    afterRaw.ConfigurationVersion, afterRaw.Raw, "Post-apply",
                    plan.Id, ct);
            }
            else
            {
                var input = JsonSerializer.Deserialize<HaproxyConfigInput>(
                    inputJson)
                    ?? throw new InvalidOperationException("Input del piano non valido.");
                var current = await client.GetRawConfigurationAsync(ct);
                await SnapshotAsync(db, cipher, instance.Id, user,
                    current.ConfigurationVersion, current.Raw, "Pre-apply",
                    plan.Id, ct);
                await client.ApplyConfigAsync(
                    input, ct, plan.BaseVersion ?? 0);
                var after = await client.GetRawConfigurationAsync(ct);
                await SnapshotAsync(db, cipher, instance.Id, user,
                    after.ConfigurationVersion, after.Raw, "Post-apply",
                    plan.Id, ct);
            }
            plan.Status = "Applied";
            plan.AppliedAt = DateTime.UtcNow;
            plan.LastError = null;
            await db.SaveChangesAsync(ct);
            await clientCache.InvalidateAsync(instance.Id);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.change.apply", "HaproxyInstance", instance.Id,
                detail: new { planId = plan.Id, kind = plan.Kind }), ct);
            return Results.Ok(new { planId = plan.Id, status = "Applied" });
        }
        catch (Exception exception)
        {
            plan.Status = "Error";
            plan.LastError = Trim(exception.Message, 500);
            await db.SaveChangesAsync(CancellationToken.None);
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.change.apply", "HaproxyInstance", instance.Id,
                detail: new { planId = plan.Id, error = plan.LastError }),
                CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Loads the nodes of a cluster that the caller administers. Returns the
    /// instances with Server and ServerApplication so the apply can resolve the
    /// default canary from HaRole.
    /// </summary>
    private static async Task<List<HaproxyInstance>> LoadClusterNodesAsync(
        InfraOrgItDbContext db, int clusterId, CancellationToken ct) =>
        await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .Include(x => x.ServerApplication)
            .Where(x => x.ClusterId == clusterId)
            .OrderBy(x => x.Id)
            .ToListAsync(ct);

    /// <summary>
    /// Preview for every node of a cluster: pre-flight is read-only and refuses
    /// to create any plan when one node cannot be reached or validated.
    /// </summary>
    private static async Task<HaproxyClusterChangePreviewDto> PreviewClusterChangeAsync(
        HaproxyInstance seed,
        int clusterId,
        HaproxyConfigInput input,
        HaproxyClientFactory clients,
        CredentialCipher cipher,
        InfraOrgItDbContext db,
        List<HaproxyInstance> nodes,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var failures = new List<string>();
        var prepared = new List<(HaproxyInstance Instance, int Version,
            (string Ciphertext, int KeyVersion) Input,
            List<HaproxyDiffLineDto> Diff, List<string> Warnings,
            HaproxyConfigPreview Preview)>();
        foreach (var node in nodes)
        {
            if (node.Server is null)
            {
                failures.Add($"{node.Name}: server non configurato");
                continue;
            }
            if (node.ApiVersion == "stats" ||
                string.IsNullOrEmpty(node.Username) ||
                string.IsNullOrEmpty(node.EncryptedPassword))
            {
                failures.Add($"{node.Name}: credenziali Data Plane API mancanti");
                continue;
            }
            try
            {
                await using var client =
                    await clients.CreateAsync(node, node.Server, ct);
                var current = await client.GetRawConfigurationAsync(ct);
                var version = current.ConfigurationVersion
                    ?? throw new InvalidOperationException(
                        "Configuration-Version non disponibile.");
                var preview = await client.PreviewConfigAsync(input, ct, version);
                var diff = DiffLines(
                    HaproxyUserlists.Mask(preview.BeforeRaw),
                    HaproxyUserlists.Mask(preview.AfterRaw));
                var warnings = PreviewWarnings(preview.BeforeRaw, input);
                prepared.Add((node, version, cipher.Encrypt(
                    JsonSerializer.Serialize(input)), diff, warnings, preview));
            }
            catch (ApiException)
            {
                throw;
            }
            catch (Exception exception)
            {
                failures.Add($"{node.Name}: {Trim(exception.Message, 200)}");
            }
        }
        if (failures.Count > 0)
            throw new ApiException(StatusCodes.Status409Conflict,
                "cluster_preflight_failed",
                "Pre-flight del cluster fallito: " + string.Join("; ", failures));

        var expires = DateTime.UtcNow.AddMinutes(5);
        var parent = new HaproxyChangePlan
        {
            HaproxyInstanceId = seed.Id,
            CreatedBy = user.Identity?.Name,
            Kind = "Config",
            ExpiresAt = expires,
            BaseVersion = prepared.FirstOrDefault().Version,
            InputCiphertext = prepared[0].Input.Ciphertext,
            InputKeyVersion = prepared[0].Input.KeyVersion,
            DiffJson = JsonSerializer.Serialize(prepared.Select(x =>
                new HaproxyClusterNodePreviewDto(
                    x.Instance.Id, x.Instance.Name, x.Diff, x.Warnings))),
            WarningsJson = JsonSerializer.Serialize(
                prepared.SelectMany(x => x.Warnings).Distinct()),
            Status = "Pending",
            ClusterId = clusterId
        };
        db.HaproxyChangePlans.Add(parent);
        await db.SaveChangesAsync(ct);
        foreach (var node in prepared)
        {
            db.HaproxyChangePlans.Add(new HaproxyChangePlan
            {
                HaproxyInstanceId = node.Instance.Id,
                CreatedBy = user.Identity?.Name,
                Kind = "Config",
                ExpiresAt = expires,
                BaseVersion = node.Version,
                InputCiphertext = node.Input.Ciphertext,
                InputKeyVersion = node.Input.KeyVersion,
                DiffJson = JsonSerializer.Serialize(node.Diff),
                WarningsJson = JsonSerializer.Serialize(node.Warnings),
                Status = "Pending",
                ClusterId = clusterId,
                ParentPlanId = parent.Id,
                NodeState = "Pending"
            });
        }
        await db.SaveChangesAsync(ct);
        return new HaproxyClusterChangePreviewDto(parent.Id, expires,
            prepared.Select(x => new HaproxyClusterNodePreviewDto(
                x.Instance.Id, x.Instance.Name, x.Diff, x.Warnings)).ToList());
    }

    /// <summary>
    /// Applies one node plan after the caller took its pre-apply snapshot: write,
    /// reload wait and health check, then the post-apply snapshot. The pre-apply
    /// snapshot lives in the loop so a failure after the commit can still restore
    /// this node.
    /// </summary>
    private static async Task ApplyNodePlanAsync(
        HaproxyClient client,
        HaproxyChangePlan plan,
        HaproxyInstance instance,
        ClaimsPrincipal user,
        InfraOrgItDbContext db,
        HaproxyClientCache clientCache,
        CredentialCipher cipher,
        int healthCheckTimeoutSeconds,
        CancellationToken ct)
    {
        var inputJson = cipher.Decrypt(plan.InputCiphertext,
            plan.InputKeyVersion!.Value);
        var input = JsonSerializer.Deserialize<HaproxyConfigInput>(inputJson)
            ?? throw new InvalidOperationException("Input del piano non valido.");
        await client.ApplyConfigAsync(input, ct, plan.BaseVersion ?? 0);
        await WaitNodeHealthyAsync(client, healthCheckTimeoutSeconds, ct);
        var after = await client.GetRawConfigurationAsync(ct);
        await SnapshotAsync(db, cipher, instance.Id, user,
            after.ConfigurationVersion, after.Raw, "Post-apply", plan.Id, ct);
        await clientCache.InvalidateAsync(instance.Id);
    }

    /// <summary>
    /// Canary health check: the Data Plane API answers and the reload finished,
    /// bounded by an explicit timeout.
    /// </summary>
    private static async Task WaitNodeHealthyAsync(
        HaproxyClient client, int timeoutSeconds, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await client.ProcessAsync(ct);
                return;
            }
            catch (Exception exception) when (
                exception is HttpRequestException or InvalidOperationException)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new HttpRequestException(
                        "Health check del nodo non superato entro il timeout: " +
                        Trim(exception.Message, 200));
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    /// <summary>
    /// Read-only pre-flight repeated right before the first write: every node
    /// must be reachable, still on the version recorded by its child plan, and
    /// must accept the change. Any failure aborts the whole apply before a
    /// single node is written.
    /// </summary>
    private static async Task PreflightClusterAsync(
        List<(HaproxyChangePlan Plan, HaproxyInstance Instance)> targets,
        HaproxyClientFactory clients,
        CredentialCipher cipher,
        CancellationToken ct)
    {
        var failures = new List<string>();
        var drifted = new List<string>();
        foreach (var (plan, node) in targets)
        {
            if (node.Server is null)
            {
                failures.Add($"{node.Name}: server non configurato");
                continue;
            }
            try
            {
                var input = await ReadPlanInputAsync(plan, cipher);
                await using var client = await clients.CreateAsync(
                    node, node.Server, ct);
                var current = await client.GetRawConfigurationAsync(ct);
                if (current.ConfigurationVersion != plan.BaseVersion)
                {
                    drifted.Add($"{node.Name}: attesa {plan.BaseVersion}, " +
                                $"trovata {current.ConfigurationVersion}");
                    continue;
                }
                await client.PreviewConfigAsync(input, ct,
                    current.ConfigurationVersion ?? 0);
            }
            catch (ApiException)
            {
                throw;
            }
            catch (Exception exception)
            {
                failures.Add($"{node.Name}: {Trim(exception.Message, 200)}");
            }
        }
        if (drifted.Count > 0)
            throw new ApiException(StatusCodes.Status409Conflict,
                "configuration_drift",
                "La configurazione HAProxy è cambiata su: " +
                string.Join("; ", drifted) +
                ". Ricaricare e ripetere l'anteprima.");
        if (failures.Count > 0)
            throw new ApiException(StatusCodes.Status409Conflict,
                "cluster_preflight_failed",
                "Pre-flight del cluster fallito: " + string.Join("; ", failures));
    }

    private static async Task<HaproxyConfigInput> ReadPlanInputAsync(
        HaproxyChangePlan plan, CredentialCipher cipher)
    {
        if (plan.InputKeyVersion is not int keyVersion)
            throw new ApiException(StatusCodes.Status409Conflict, "plan_invalid",
                "Il piano non ha una versione di chiave valida.");
        var json = cipher.Decrypt(plan.InputCiphertext, keyVersion);
        return JsonSerializer.Deserialize<HaproxyConfigInput>(json)
            ?? throw new ApiException(StatusCodes.Status409Conflict,
                "plan_invalid", "Input del piano non valido.");
    }

    /// <summary>
    /// Applies a cluster parent plan: lock per cluster, pre-flight drift on
    /// every node, canary first with health check, then the remaining nodes
    /// sequentially. Stops at the first failure and rolls back only the nodes
    /// already written.
    /// </summary>
    private static async Task<IResult> ApplyClusterPlanAsync(
        HaproxyChangePlan parent,
        HaproxyClusterApplyInput input,
        ClaimsPrincipal user,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        HaproxyClusterLocks clusterLocks,
        CredentialCipher cipher,
        IAuditService audit,
        int clusterId,
        List<HaproxyInstance> nodes,
        CancellationToken ct)
    {
        var gate = await clusterLocks.TryAcquireAsync(clusterId, ct);
        if (gate is null)
            throw new ApiException(StatusCodes.Status409Conflict,
                "cluster_apply_in_progress",
                "Un apply su questo cluster è già in corso.");
        try
        {
            var children = await db.HaproxyChangePlans
                .Where(x => x.ParentPlanId == parent.Id)
                .OrderBy(x => x.Id)
                .ToListAsync(ct);
            if (children.Count == 0)
                throw new ApiException(StatusCodes.Status400BadRequest,
                    "child_plan_not_appliable",
                    "Il piano non contiene piani per nodo.");
            var byInstance = children.ToDictionary(x => x.HaproxyInstanceId);
            var canary = ResolveCanary(input.CanaryInstanceId, nodes, byInstance);
            var timeout = input.HealthCheckTimeoutSeconds ?? 30;
            if (timeout is < 5 or > 300)
                throw new ApiException(StatusCodes.Status400BadRequest,
                    "invalid_health_check_timeout",
                    "healthCheckTimeoutSeconds deve essere tra 5 e 300 secondi.");

            var ordered = new List<HaproxyInstance> { canary };
            ordered.AddRange(nodes.Where(x => x.Id != canary.Id));

            // Pre-flight ripetuto prima della prima scrittura: nessun nodo viene
            // toccato se uno non risponde, è in drift o rifiuta il cambiamento.
            await PreflightClusterAsync(
                ordered.Select(node => (byInstance[node.Id], node)).ToList(),
                clients, cipher, ct);

            var applied = new List<(HaproxyChangePlan Plan,
                HaproxyInstance Instance, int SnapshotId)>();
            var failedNode = (HaproxyChangePlan?)null;
            // The node being written: its commit may or may not have landed, so
            // the rollback has to consider it too.
            (HaproxyChangePlan Plan, HaproxyInstance Instance, int SnapshotId,
                int StartingVersion)? current = null;
            try
            {
                foreach (var node in ordered)
                {
                    var child = byInstance[node.Id];
                    if (node.Server is null)
                        throw new InvalidOperationException(
                            $"{node.Name}: server non configurato.");

                    await using var client = await clients.CreateAsync(
                        node, node.Server, ct);

                    // Pre-apply snapshot inside the loop: the node current can
                    // fail after its commit, so it needs a way back as much as
                    // the ones already finished.
                    var before = await client.GetRawConfigurationAsync(ct);
                    var startingVersion = before.ConfigurationVersion
                        ?? throw new InvalidOperationException(
                            $"{node.Name}: Configuration-Version non disponibile.");
                    var snapshotId = await SnapshotAsync(db, cipher, node.Id,
                        user, before.ConfigurationVersion, before.Raw,
                        "Pre-apply", child.Id, ct);
                    current = (child, node, snapshotId, startingVersion);

                    await ApplyNodePlanAsync(client, child, node, user, db,
                        clientCache, cipher, timeout, ct);
                    child.NodeState = "Applied";
                    child.Status = "Applied";
                    child.AppliedAt = DateTime.UtcNow;
                    child.LastError = null;
                    await db.SaveChangesAsync(ct);
                    applied.Add((child, node, snapshotId));
                    current = null;
                }
            }
            catch (Exception exception)
            {
                // Timeouts and interruptions are failures too: the catch used to
                // exclude OperationCanceledException, which skipped the rollback
                // of nodes already written and left the states unsaved.
                failedNode = current?.Plan
                    ?? (applied.Count < ordered.Count
                        ? byInstance[ordered[Math.Min(applied.Count,
                            ordered.Count - 1)].Id]
                        : null);
                if (failedNode is not null)
                {
                    failedNode.NodeState = "Failed";
                    failedNode.Status = "Error";
                    failedNode.LastError = Trim(exception.Message, 500);
                }
                var rollbackFailed = false;

                // The node current: restore it when the commit may have landed.
                // A cancellation or timeout leaves the outcome unknown (the commit
                // can land after the read), so no comparison is made. Otherwise
                // the version read back decides: moved, restore; unchanged, the
                // commit did not happen.
                if (current is { } pending)
                {
                    var changed = exception is OperationCanceledException ||
                                  await NodeVersionChangedAsync(
                                      pending.Instance, pending.StartingVersion,
                                      clients, CancellationToken.None);
                    if (changed)
                    {
                        if (await RollbackNodeAsync(pending.SnapshotId, user, db,
                                clients, cipher, pending.Instance,
                                CancellationToken.None))
                        {
                            pending.Plan.NodeState = "RolledBack";
                            pending.Plan.Status = "Error";
                        }
                        else
                        {
                            pending.Plan.NodeState = "RollbackFailed";
                            pending.Plan.Status = "RollbackFailed";
                            rollbackFailed = true;
                            await RecordRollbackFailureAsync(
                                audit, user, pending.Instance.Id, parent.Id,
                                pending.SnapshotId);
                        }
                    }
                }

                foreach (var (plan, instance, snapshotId) in applied)
                {
                    if (await RollbackNodeAsync(snapshotId, user, db, clients,
                            cipher, instance, CancellationToken.None))
                    {
                        plan.NodeState = "RolledBack";
                        plan.Status = "Error";
                    }
                    else
                    {
                        plan.NodeState = "RollbackFailed";
                        plan.Status = "RollbackFailed";
                        rollbackFailed = true;
                        await RecordRollbackFailureAsync(
                            audit, user, instance.Id, parent.Id, snapshotId);
                    }
                }
                parent.Status = rollbackFailed
                    ? "RollbackFailed"
                    : "Error";
                parent.LastError = Trim(exception.Message, 500);
                parent.AppliedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
                await audit.RecordAsync(AuditEntries.Change(user,
                    "haproxy.cluster.apply", "HaproxyCluster", clusterId,
                    detail: new
                    {
                        parentPlanId = parent.Id,
                        status = parent.Status,
                        canary = canary.Name,
                        nodes = ordered.Select(x => x.Name).ToList(),
                        error = parent.LastError
                    }), CancellationToken.None);
                throw new ApiException(
                    StatusCodes.Status502BadGateway,
                    rollbackFailed
                        ? "cluster_rollback_failed"
                        : "cluster_apply_failed",
                    rollbackFailed
                        ? "Apply del cluster fallito e rollback non riuscito: " +
                          Trim(exception.Message, 300)
                        : "Apply del cluster fallito: " +
                          Trim(exception.Message, 300));
            }

            parent.Status = "Applied";
            parent.AppliedAt = DateTime.UtcNow;
            parent.LastError = null;
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(AuditEntries.Change(user,
                "haproxy.cluster.apply", "HaproxyCluster", clusterId,
                detail: new
                {
                    parentPlanId = parent.Id,
                    status = "Applied",
                    canary = canary.Name,
                    nodes = ordered.Select(x => x.Name).ToList()
                }), ct);
            return Results.Ok(new HaproxyClusterPlanDto(
                parent.Id, clusterId, parent.Status, parent.ExpiresAt,
                children.Select(x => new HaproxyClusterNodeResultDto(
                    x.HaproxyInstanceId,
                    nodes.FirstOrDefault(n => n.Id == x.HaproxyInstanceId)?.Name
                        ?? x.HaproxyInstanceId.ToString(),
                    x.NodeState ?? "Pending",
                    x.LastError)).ToList()));
        }
        finally
        {
            if (gate is not null) await gate.DisposeAsync();
        }
    }

    private static HaproxyInstance ResolveCanary(
        int? canaryInstanceId,
        List<HaproxyInstance> nodes,
        Dictionary<int, HaproxyChangePlan> byInstance)
    {
        if (canaryInstanceId is int requested)
            return nodes.FirstOrDefault(x => x.Id == requested &&
                byInstance.ContainsKey(x.Id))
                ?? throw new ApiException(StatusCodes.Status400BadRequest,
                    "canary_required",
                    "Il nodo scelto come canary non appartiene al cluster.");
        var primaries = nodes.Where(x =>
            string.Equals(x.ServerApplication?.HaRole, "Primary",
                StringComparison.OrdinalIgnoreCase)).ToList();
        if (primaries.Count == 1) return primaries[0];
        if (nodes.Count == 1) return nodes[0];
        throw new ApiException(StatusCodes.Status400BadRequest,
            "canary_required",
            "Scegliere il nodo canary: nessun nodo Primary univoco.");
    }

    /// <summary>
    /// True when the node is no longer on the version read before the write, i.e.
    /// the commit landed. An unreadable version counts as changed: refusing a
    /// restore is recoverable, leaving new config on a node is not.
    /// </summary>
    private static async Task<bool> NodeVersionChangedAsync(
        HaproxyInstance instance,
        int startingVersion,
        HaproxyClientFactory clients,
        CancellationToken ct)
    {
        if (instance.Server is null) return true;
        try
        {
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var current = await client.GetRawConfigurationAsync(ct);
            return current.ConfigurationVersion != startingVersion;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static Task RecordRollbackFailureAsync(
        IAuditService audit,
        ClaimsPrincipal user,
        int instanceId,
        int parentPlanId,
        int snapshotId) =>
        audit.RecordAsync(AuditEntries.Change(user,
            "haproxy.cluster.rollback_failed",
            "HaproxyInstance", instanceId,
            detail: new
            {
                parentPlanId,
                snapshotId
            }), CancellationToken.None);

    private static async Task<bool> RollbackNodeAsync(
        int snapshotId,
        ClaimsPrincipal user,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        CredentialCipher cipher,
        HaproxyInstance instance,
        CancellationToken ct)
    {
        try
        {
            var snapshot = await db.HaproxyConfigSnapshots
                .SingleOrDefaultAsync(x => x.Id == snapshotId, ct);
            if (snapshot is null || instance.Server is null) return false;
            var raw = cipher.Decrypt(snapshot.RawCiphertext,
                snapshot.RawKeyVersion);
            await using var client = await clients.CreateAsync(
                instance, instance.Server, ct);
            var current = await client.GetRawConfigurationAsync(ct);
            await client.ApplyRawConfigurationAsync(raw, ct,
                current.ConfigurationVersion ?? 0);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static List<string> PreviewWarnings(
        string raw, HaproxyConfigInput input)
    {
        var warnings = new List<string> { "reload" };
        if (input.NewFrontend) warnings.Add("bind");
        if (input.NewBackend) warnings.Add("new-backend");
        if (raw.Contains("global", StringComparison.OrdinalIgnoreCase))
            warnings.Add("reload-impact");
        return warnings;
    }

    private static List<HaproxyDiffLineDto> DiffLines(string before, string after)
    {
        var a = before.Length == 0 ? [] : before.Split('\n');
        var b = after.Length == 0 ? [] : after.Split('\n');
        var result = new List<HaproxyDiffLineDto>();
        var rows = a.Length;
        var cols = b.Length;
        var lcs = new int[rows + 1, cols + 1];
        for (var i = rows - 1; i >= 0; i--)
            for (var j = cols - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j]
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var x = 0;
        var y = 0;
        while (x < rows && y < cols)
        {
            if (a[x] == b[y])
            {
                result.Add(new("same", a[x]));
                x++;
                y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
                result.Add(new("remove", a[x++]));
            else
                result.Add(new("add", b[y++]));
        }
        while (x < rows) result.Add(new("remove", a[x++]));
        while (y < cols) result.Add(new("add", b[y++]));
        return result;
    }

    private static async Task<IResult> ListSnapshotsAsync(
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var instanceId = PageRequest.IntQuery(http, "instanceId")
                         ?? throw Guard.Unprocessable("instanceId è obbligatorio.");
        var info = await access.GetAsync(user, ct);
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == instanceId, ct);
        if (instance?.Server is null ||
            !info.OperatorEnvironmentIds.Contains(
                instance.Server.ProviderEnvironmentId))
            throw Guard.NotFound("Istanza HAProxy", instanceId);
        await access.RequireAdminAsync(
            user, [instance.Server.ProviderEnvironmentId], ct);

        var items = await db.HaproxyConfigSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId)
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Select(x => new HaproxyConfigSnapshotDto(
                x.Id, x.HaproxyInstanceId, x.CreatedAt, x.CreatedBy,
                x.ConfigurationVersion, x.Reason, x.PlanId))
            .ToListAsync(ct);
        return Results.Ok(items);
    }

    private static async Task<IResult> RollbackSnapshotAsync(
        int snapshotId,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyClientFactory clients,
        HaproxyClientCache clientCache,
        CredentialCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        var snapshot = await db.HaproxyConfigSnapshots
            .Include(x => x.HaproxyInstance).ThenInclude(x => x!.Server)
            .SingleOrDefaultAsync(x => x.Id == snapshotId, ct);
        var info = await access.GetAsync(user, ct);
        if (snapshot?.HaproxyInstance?.Server is null ||
            !info.OperatorEnvironmentIds.Contains(
                snapshot.HaproxyInstance.Server.ProviderEnvironmentId))
            throw Guard.NotFound("Snapshot HAProxy", snapshotId);
        await access.RequireAdminAsync(
            user, [snapshot.HaproxyInstance.Server.ProviderEnvironmentId], ct);
        var expectedVersion = RequireConfigurationVersion(http);
        var instance = snapshot.HaproxyInstance;
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "Il rollback richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable(
                "Credenziali Data Plane API non configurate.");

        await using var client = await clients.CreateAsync(
            instance, instance.Server, ct);
        var current = await client.GetRawConfigurationAsync(ct);
        if (current.ConfigurationVersion is int currentVersion &&
            currentVersion != expectedVersion)
            throw new ApiException(
                StatusCodes.Status409Conflict, "configuration_drift",
                "La configurazione HAProxy è cambiata: ricaricare e riprovare.");

        var target = cipher.Decrypt(
            snapshot.RawCiphertext, snapshot.RawKeyVersion);
        await client.ValidateRawConfigurationAsync(target, ct);

        var pre = cipher.Encrypt(current.Raw);
        db.HaproxyConfigSnapshots.Add(new HaproxyConfigSnapshot
        {
            HaproxyInstanceId = instance.Id,
            CreatedBy = user.Identity?.Name,
            ConfigurationVersion = current.ConfigurationVersion,
            RawCiphertext = pre.Ciphertext,
            RawKeyVersion = pre.KeyVersion,
            Reason = "Pre-rollback",
            PlanId = null
        });
        await db.SaveChangesAsync(ct);

        var result = await client.ApplyRawConfigurationAsync(
            target, ct, expectedVersion);
        await clientCache.InvalidateAsync(instance.Id);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.snapshot.rollback", "HaproxyInstance", instance.Id,
            detail: new
            {
                snapshotId,
                configurationVersion = expectedVersion
            }), ct);
        return Results.Ok(result);
    }

    private static async Task<IResult> UploadCertificateAsync(
        int id,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CertificateImportService imports,
        ICertificateDeploymentExecutor executor,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var loaded = await LoadCertificateTargetAsync(
            id, user, access, db, ct);
        var (name, pem) = await ReadCertificateFormAsync(http, null, ct);
        return await ImportAndDeployCertificateAsync(
            loaded, id, name, pem, "upload", user, access, db, imports, executor,
            clientCache, audit, ct);
    }

    /// <summary>
    /// A certificate write reaches the environments of every target of the
    /// record it touches, not only the environment of this instance. The record
    /// is the one the import will write to: the current one already deployed
    /// here under this storage name (a replace carries a new thumbprint, so the
    /// thumbprint alone would resolve to nothing), otherwise the record the
    /// incoming thumbprint matches. If any target sits in an environment the
    /// caller does not administer, the answer is 403 before anything is written.
    /// </summary>
    private static async Task RequireAccessToCertificateEnvironmentsAsync(
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        int instanceId,
        string storageName,
        string pem,
        CertificateImportService imports,
        CancellationToken ct)
    {
        // The record this write lands on: the one already deployed to this
        // instance under the same storage name wins, because that is what a
        // replace rewrites. A brand-new certificate resolves to nothing.
        var certificateId = await db.CertificateDeployments.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId &&
                        x.Kind == "HaproxyStorage" &&
                        x.StorageName == storageName)
            .OrderByDescending(x => x.Id)
            .Select(x => (int?)x.CertificateId)
            .FirstOrDefaultAsync(ct);
        certificateId ??= await imports.ResolveTargetCertificateIdAsync(
            new CertificateImportRequest(CombinedPem: pem), ct);
        if (certificateId is null) return;

        var environmentIds = await db.CertificateTargets.AsNoTracking()
            .Where(x => x.CertificateId == certificateId &&
                        x.ProviderEnvironmentId != null)
            .Select(x => x.ProviderEnvironmentId!.Value)
            .Distinct()
            .ToListAsync(ct);
        if (environmentIds.Count == 0) return;

        await access.RequireAdminAsync(user, environmentIds, ct);
    }

    /// <summary>
    /// The shared shape of the HAProxy upload and replace: the catalogue import
    /// goes through <see cref="CertificateImportService"/>, the instance gets
    /// (or reuses) its HaproxyStorage target, and the deploy writes the file on
    /// the node through the deployment service.
    /// </summary>
    private static async Task<IResult> ImportAndDeployCertificateAsync(
        (HaproxyInstance Instance, Server Server) loaded,
        int id,
        string name,
        string pem,
        string operation,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CertificateImportService imports,
        ICertificateDeploymentExecutor executor,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        try
        {
            // The certificate may already exist and be linked to targets in
            // other environments. Importing a new version writes to that shared
            // record, so the caller must administer every environment those
            // targets belong to, not just the instance's.
            await RequireAccessToCertificateEnvironmentsAsync(
                user, access, db, id, name, pem, imports, ct);

            var imported = await imports.ImportAsync(
                new CertificateImportRequest(
                    CombinedPem: pem,
                    Name: name,
                    Environment: loaded.Instance.Name),
                user, ct);

            var deployment = await db.CertificateDeployments
                .FirstOrDefaultAsync(x =>
                    x.CertificateId == imported.Certificate.Id &&
                    x.HaproxyInstanceId == id &&
                    x.Kind == "HaproxyStorage" &&
                    x.StorageName == name, ct);
            if (deployment is null)
            {
                deployment = new CertificateDeployment
                {
                    CertificateId = imported.Certificate.Id,
                    Kind = "HaproxyStorage",
                    HaproxyInstanceId = id,
                    ServerId = loaded.Server.Id,
                    StorageName = name,
                    Status = "Pending"
                };
                db.CertificateDeployments.Add(deployment);
                await db.SaveChangesAsync(ct);
            }

            await executor.ExecuteAsync(deployment, user, ct);
        }
        catch (ApiException)
        {
            throw;
        }
        catch (Exception)
        {
            await audit.RecordAsync(AuditEntries.Failure(
                user, "haproxy.certificate", "HaproxyInstance", id,
                "data_plane_error",
                detail: new { name, operation }), ct);
            return Results.Json(
                new { message = "Errore nella comunicazione con la Data Plane API." },
                statusCode: 502);
        }
        await clientCache.InvalidateAsync(id);
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.certificate", "HaproxyInstance", id,
            detail: new { name, operation }), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ReplaceCertificateAsync(
        int id,
        string name,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CertificateImportService imports,
        ICertificateDeploymentExecutor executor,
        HaproxyClientCache clientCache,
        IAuditService audit,
        CancellationToken ct)
    {
        var loaded = await LoadCertificateTargetAsync(
            id, user, access, db, ct);
        var (formName, pem) = await ReadCertificateFormAsync(http, name, ct);
        return await ImportAndDeployCertificateAsync(
            loaded, id, formName, pem, "replace", user, access, db, imports,
            executor, clientCache, audit, ct);
    }

    private static async Task<IResult> DeleteCertificateAsync(
        int id,
        string name,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        ICertificateDeploymentExecutor executor,
        IAuditService audit,
        CancellationToken ct)
    {
        var loaded = await LoadCertificateTargetAsync(
            id, user, access, db, ct);
        var clean = SafeCertificateName(name);
        try
        {
            await executor.RemoveFromStorageAsync(
                loaded.Instance.Id, clean, user, ct);
        }
        catch (ApiException)
        {
            await audit.RecordAsync(AuditEntries.Failure(
                user, "haproxy.certificate", "HaproxyInstance", id,
                "certificate_in_use",
                detail: new { name = clean, operation = "delete" }), ct);
            throw;
        }
        catch (Exception)
        {
            await audit.RecordAsync(AuditEntries.Failure(
                user, "haproxy.certificate", "HaproxyInstance", id,
                "data_plane_error",
                detail: new { name = clean, operation = "delete" }), ct);
            return Results.Json(
                new { message = "Errore nella comunicazione con la Data Plane API." },
                statusCode: 502);
        }
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.certificate", "HaproxyInstance", id,
            detail: new { name = clean, operation = "delete" }), ct);
        return Results.NoContent();
    }

    private static async Task<(HaproxyInstance Instance, Server Server)>
        LoadCertificateTargetAsync(
            int id,
            ClaimsPrincipal user,
            EnvironmentAccessService access,
            InfraOrgItDbContext db,
            CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireAdminAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        if (instance.ApiVersion == "stats")
            throw Guard.Unprocessable(
                "La gestione dei certificati richiede la Data Plane API.");
        if (string.IsNullOrEmpty(instance.Username) ||
            string.IsNullOrEmpty(instance.EncryptedPassword))
            throw Guard.Unprocessable("Credenziali Data Plane API non configurate.");
        return (instance, instance.Server);
    }

    private static async Task<(string Name, string Pem)> ReadCertificateFormAsync(
        HttpContext http,
        string? pathName,
        CancellationToken ct)
    {
        string name;
        string pem;
        try
        {
            var form = await http.Request.ReadFormAsync(ct);
            var file = form.Files["file"] ?? form.Files.FirstOrDefault()
                       ?? throw Guard.Unprocessable("File PEM mancante.");
            if (file.Length is <= 0 or > 1_048_576)
                throw Guard.Unprocessable("Il PEM deve essere tra 1 byte e 1 MiB.");
            name = pathName ?? form["name"].ToString();
            if (string.IsNullOrWhiteSpace(name))
                name = Path.GetFileName(file.FileName);
            using var reader = new StreamReader(file.OpenReadStream());
            pem = await reader.ReadToEndAsync(ct);
        }
        catch (InvalidDataException)
        {
            throw Guard.Unprocessable("Multipart non valido.");
        }

        name = SafeCertificateName(name);
        if (!pem.Contains("PRIVATE KEY", StringComparison.Ordinal) ||
            !pem.Contains("CERTIFICATE", StringComparison.Ordinal))
            throw new ApiException(
                StatusCodes.Status400BadRequest,
                "private_key_required",
                "HAProxy non serve TLS senza chiave: caricare un PEM con certificato e chiave privata.");
        HaproxyCertificatePem.Validate(pem);
        return (name, pem);
    }

    /// <summary>
    /// The absolute paths the running configuration points at for a given
    /// certificate name, taken from every "ssl crt" and "crt-list" line. Used to
    /// tell "managed by the Data Plane API storage" from "a file someone placed
    /// by hand", and to say where the configuration actually expects it.
    ///
    /// A "crt" operand may be a directory: HAProxy then loads every PEM inside
    /// it. Such an operand covers any file directly in that directory, so
    /// /etc/haproxy/ssl/x.pem is referenced by "ssl crt /etc/haproxy/ssl/".
    /// </summary>
    internal static IReadOnlyList<string> ReferencedCertificatePaths(
        string raw, string name, string? fullPath = null)
    {
        var paths = new List<string>();
        foreach (var (kind, targets) in CertificateOperands(raw))
        {
            foreach (var target in targets)
            {
                if (!CoversCertificate(kind, target, name, fullPath)) continue;
                if (paths.Contains(target, StringComparer.OrdinalIgnoreCase)) continue;
                paths.Add(target);
            }
        }
        return paths;
    }

    /// <summary>
    /// True when an operand covers the given certificate.
    ///
    /// A "crt" operand is either a file or a directory: with a directory HAProxy
    /// loads every PEM inside it, so "/etc/haproxy/ssl/" covers any file in that
    /// directory. Deciding that needs the file's own path, which the storage
    /// listing provides; when it is not known, a directory operand is treated as
    /// covering the name, because refusing a delete is recoverable and breaking
    /// a running frontend is not.
    ///
    /// A "crt-list" points at a file whose lines name the certificates: its
    /// content is not in the raw configuration, so it is an unresolved reference
    /// and counts as covering the name.
    /// </summary>
    private static bool CoversCertificate(
        string kind, string operand, string name, string? fullPath)
    {
        if (kind == "crt-list") return true;

        if (operand.Contains(name, StringComparison.OrdinalIgnoreCase)) return true;

        // A file operand that is not this file covers nothing.
        var isDirectory = operand.EndsWith('/');
        if (!isDirectory) return false;

        if (fullPath is null) return true;
        return fullPath.StartsWith(
            operand.EndsWith('/') ? operand : operand + "/",
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Every "ssl crt" and "crt-list" operand in the raw configuration, with
    /// the keyword that introduced it. Comments are skipped; a line with both
    /// keywords is read twice, once per keyword.
    /// </summary>
    private static IEnumerable<(string Kind, List<string> Targets)>
        CertificateOperands(string raw)
    {
        foreach (var line in raw.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var hash = trimmed.IndexOf('#');
            if (hash > 0) trimmed = trimmed[..hash].TrimEnd();
            var tokens = trimmed.Split(
                new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < tokens.Length - 1; i++)
            {
                var kind = tokens[i].ToLowerInvariant();
                if (kind is not ("crt" or "crt-list")) continue;
                // Only the "ssl crt" form counts for crt; a bare "crt" is not a
                // certificate binding in HAProxy.
                var previous = i > 0 ? tokens[i - 1].ToLowerInvariant() : "";
                if (kind == "crt" && previous != "ssl") continue;
                var targets = new List<string>();
                for (var j = i + 1; j < tokens.Length; j++)
                {
                    var token = tokens[j];
                    if (!token.StartsWith('/')) break;
                    targets.Add(token);
                }
                if (targets.Count > 0)
                    yield return (kind, targets);
                i += targets.Count;
            }
        }
    }

    /// <summary>
    /// True when the running configuration references the certificate, whether
    /// by naming the file, through a directory operand that holds it, or through
    /// a crt-list.
    /// </summary>
    internal static bool ReferencesCertificate(
        string raw, string name, string? fullPath = null) =>
        ReferencedCertificatePaths(raw, name, fullPath).Count > 0;

    private static string SafeCertificateName(string value)
    {
        var name = Path.GetFileName(value.Trim());
        if (!Regex.IsMatch(name, @"^[A-Za-z0-9._-]{1,200}$"))
            throw Guard.Unprocessable(
                "Nome certificato non valido (lettere, numeri, punto, trattino, underscore).");
        return name;
    }

    private static async Task<IResult> LiveAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyMetricsCache cache,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        return Results.Ok(cache.Get(id));
    }

    private static async Task<IResult> MetricsAsync(
        int id,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);

        var minutes = Math.Clamp(
            PageRequest.IntQuery(http, "minutes") ?? 60, 5, 129_600);
        var kind = (http.Request.Query["kind"].ToString() is { Length: > 0 } value
            ? value
            : "frontend").ToLowerInvariant();
        if (kind is not ("frontend" or "backend" or "server"))
            throw Guard.Unprocessable("Kind ammesso: frontend, backend, server.");
        var proxy = http.Request.Query["proxy"].ToString();
        var server = http.Request.Query["server"].ToString();
        var resolution = minutes > 10_080 ? 5 : 1;
        var since = DateTime.UtcNow.AddMinutes(-minutes);
        var rows = await db.HaproxyMetricSamples.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id &&
                        x.ResolutionMinutes == resolution &&
                        x.Kind == kind &&
                        x.Bucket >= since &&
                        (proxy == "" || x.Proxy == proxy) &&
                        (server == "" || x.Server == server))
            .OrderBy(x => x.Bucket)
            .ThenBy(x => x.Proxy)
            .ThenBy(x => x.Server)
            .ToListAsync(ct);

        var previous = new Dictionary<string, HaproxyMetricSample>();
        var points = new Dictionary<DateTime, MetricAccumulator>();
        foreach (var row in rows)
        {
            var key = $"{row.Kind}|{row.Proxy}|{row.Server}";
            previous.TryGetValue(key, out var before);
            previous[key] = row;
            var point = points.TryGetValue(row.Bucket, out var current)
                ? current
                : points[row.Bucket] = new MetricAccumulator();
            point.Add(row, before);
        }

        return Results.Ok(Downsample(points.OrderBy(x => x.Key)
            .Select(x => x.Value.ToDto(x.Key))
            .ToList()));
    }

    private static async Task<IResult> MetricsSeriesAsync(
        int id,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances.AsNoTracking()
            .Include(x => x.Server)
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", id);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);

        var minutes = Math.Clamp(
            PageRequest.IntQuery(http, "minutes") ?? 60, 5, 129_600);
        var kind = (http.Request.Query["kind"].ToString() is { Length: > 0 } value
            ? value
            : "server").ToLowerInvariant();
        if (kind is not ("frontend" or "backend" or "server"))
            throw Guard.Unprocessable("Kind ammesso: frontend, backend, server.");
        var resolution = minutes > 10_080 ? 5 : 1;
        var since = DateTime.UtcNow.AddMinutes(-minutes);
        var summary = http.Request.Query["summary"]
            .Any(value => string.Equals(
                value, "true", StringComparison.OrdinalIgnoreCase));
        var rows = await db.HaproxyMetricSamples.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id &&
                        x.ResolutionMinutes == resolution &&
                        x.Kind == kind &&
                        x.Bucket >= since)
            .OrderBy(x => x.Bucket)
            .ThenBy(x => x.Proxy)
            .ThenBy(x => x.Server)
            .ToListAsync(ct);
        var snapshotServers = await db.HaproxyServerSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id)
            .Select(x => new { x.Backend, x.Server })
            .ToListAsync(ct);
        var snapshotRoutes = await db.HaproxyRouteSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == id)
            .Select(x => new { x.Frontend, x.Backend })
            .ToListAsync(ct);
        var configuredServers = snapshotServers
            .Select(x => $"{x.Backend}\u0000{x.Server}")
            .ToHashSet(StringComparer.Ordinal);
        var configuredBackends = snapshotServers.Select(x => x.Backend)
            .Concat(snapshotRoutes.Select(x => x.Backend))
            .ToHashSet(StringComparer.Ordinal);
        var configuredFrontends = snapshotRoutes.Select(x => x.Frontend)
            .ToHashSet(StringComparer.Ordinal);
        bool IsInConfiguration(string proxy, string server) => kind switch
        {
            "server" => snapshotServers.Count == 0 ||
                configuredServers.Contains($"{proxy}\u0000{server}"),
            "backend" => (snapshotServers.Count == 0 &&
                snapshotRoutes.Count == 0) ||
                configuredBackends.Contains(proxy),
            _ => snapshotRoutes.Count == 0 ||
                configuredFrontends.Contains(proxy)
        };

        var previous = new Dictionary<string, HaproxyMetricSample>();
        var series = new Dictionary<string, (string Proxy, string Server,
            bool InConfiguration, List<HaproxyMetricPointDto> Points)>();
        foreach (var row in rows)
        {
            var key = $"{row.Proxy}|{row.Server}";
            previous.TryGetValue(key, out var before);
            previous[key] = row;
            if (!series.TryGetValue(key, out var item))
            {
                item = (row.Proxy, row.Server,
                    IsInConfiguration(row.Proxy, row.Server), []);
                series[key] = item;
            }
            if (summary) continue;
            var accumulator = new MetricAccumulator();
            accumulator.Add(row, before);
            item.Points.Add(accumulator.ToDto(row.Bucket));
        }

        return Results.Ok(series.Values
            .OrderBy(x => x.Proxy).ThenBy(x => x.Server)
            .Select(x => new HaproxyMetricSeriesDto(
                x.Proxy, x.Server, x.Points, x.InConfiguration))
            .ToList());
    }

    private static async Task<IResult> RunDiscoveryAsync(
        int? serverId,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        HaproxyDiscoveryRunner runner,
        IAuditService audit,
        CancellationToken ct)
    {
        if (serverId is null)
        {
            EnvironmentAccessService.RequireSystemAdmin(user);
            var (actorUserId, actorUsername, clientId) =
                AuditEntries.Actor(user);
            await audit.RecordAsync(new AuditEntry(
                "AdminChange", "haproxy.discovery.run", "Ok",
                ActorUserId: actorUserId,
                ActorUsername: actorUsername,
                ClientId: clientId,
                Detail: new { scope = "all" }), ct);
            _ = Task.Run(() => runner.RunAllAsync(CancellationToken.None));
            return Results.Accepted(value: new { started = true });
        }

        var server = await db.Servers.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == serverId.Value, ct)
            ?? throw Guard.NotFound("Server", serverId.Value);
        await access.RequireAdminAsync(user, [server.ProviderEnvironmentId], ct);
        if (!runner.Start(server.Id))
        {
            var (actorUserId, actorUsername, clientId) =
                AuditEntries.Actor(user);
            await audit.RecordAsync(new AuditEntry(
                "AdminChange", "haproxy.discovery.run", "Error",
                ActorUserId: actorUserId,
                ActorUsername: actorUsername,
                ClientId: clientId,
                TargetType: "Server",
                TargetId: server.Id,
                ServerId: server.Id,
                ErrorCode: "discovery_running"), ct);
            throw Guard.Conflict("Scoperta HAProxy già in corso per questo server.");
        }
        await audit.RecordAsync(AuditEntries.Change(
            user, "haproxy.discovery.run", "Server", server.Id,
            serverId: server.Id, detail: new { scope = "server" }), ct);
        return Results.Accepted(value: new { started = true });
    }

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private const string LogCategory =
        "InfraOrgIt.Api.Features.Haproxy.HaproxyEndpoints";

    private static void LogInvalidConfig(
        HttpContext http, string action, int id, ArgumentException exception) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger(LogCategory)
            .LogWarning(exception,
                "HAProxy {Action} failed for instance {InstanceId}", action, id);

    private static Task AuditConfigErrorAsync(
        IAuditService audit,
        ClaimsPrincipal user,
        string action,
        int id,
        Exception exception,
        CancellationToken ct)
    {
        var (userId, username, clientId) = AuditEntries.Actor(user);
        return audit.RecordAsync(new AuditEntry(
            "AdminChange",
            action,
            "Error",
            ActorUserId: userId,
            ActorUsername: username,
            ClientId: clientId,
            TargetType: "HaproxyInstance",
            TargetId: id,
            ErrorCode: "invalid_config",
            Detail: new { error = Trim(exception.Message, 500) }), ct);
    }

    private static ApiException RouteNotFound(HaproxyRouteKey key) =>
        new(StatusCodes.Status404NotFound, "not_found",
            $"Rotta HAProxy {key.Host}{key.Path} non trovata.");

    private static int RequireConfigurationVersion(HttpContext http)
    {
        var value = http.Request.Headers.IfMatch.ToString().Trim().Trim('"');
        if (!int.TryParse(value, out var version))
            throw new ApiException(
                StatusCodes.Status400BadRequest,
                "configuration_version_required",
                "Header If-Match con la Configuration-Version obbligatorio.");
        return version;
    }

    /// <summary>
    /// A structured write on an instance that belongs to a cluster would diverge
    /// it silently: refuse unless the caller confirms it explicitly with
    /// <c>allowClusterDivergence=true</c>.
    /// </summary>
    private static void RequireClusterWriteConfirmation(
        HttpContext http, HaproxyInstance instance)
    {
        if (instance.ClusterId is null) return;
        var confirmed = http.Request.Query["allowClusterDivergence"]
            .Any(value => string.Equals(
                value, "true", StringComparison.OrdinalIgnoreCase));
        if (!confirmed)
            throw new ApiException(
                StatusCodes.Status409Conflict, "cluster_member",
                "L'istanza fa parte di un cluster: confermare la scrittura " +
                "strutturata con allowClusterDivergence=true.");
    }

    private static HaproxyInstanceDto ToDto(HaproxyInstance instance) =>
        new(
            instance.Id,
            instance.ServerId,
            instance.Server?.Name ?? "",
            instance.Server?.ProviderEnvironmentId ?? 0,
            (instance.Server?.ProviderEnvironment?.Provider?.Name ?? "") + " / " +
            (instance.Server?.ProviderEnvironment?.EnvironmentDefinition?.Name ?? ""),
            instance.ServerApplicationId,
            instance.ClusterId,
            instance.Cluster?.Name,
            instance.ServerApplication?.HaRole,
            instance.Name,
            instance.BaseUrl,
            instance.Transport,
            instance.ApiHost,
            instance.ApiPort,
            instance.ApiVersion,
            instance.EffectiveApiVersion,
            instance.MonitoringChoice,
            instance.DiscoveryStatus,
            instance.DetectedVersion,
            instance.DetectedConfigPath,
            instance.LastSeenAt,
            instance.LastTestAt,
            instance.LastTestStatus,
            instance.LastTestDetail,
            instance.LastRefreshAt,
            instance.LastRefreshStatus,
            instance.LastRefreshDetail,
            0,
            0,
            0,
            instance.Username,
            instance.StatsUsername,
            instance.StatsBaseUrl,
            instance.CaPem,
            !string.IsNullOrEmpty(instance.EncryptedPassword),
            instance.AllowSelfSigned,
            instance.ConfigurationVersion,
            instance.MonitoringChangedAt);

    private static string? OptionalUrl(string? value, string field)
    {
        var text = Guard.OptionalText(value, field, 300);
        if (text is null) return null;
        HaproxyUrlRules.Parse(text, field);
        return text.TrimEnd('/');
    }
}

public sealed record MonitoringInput(string? Choice);

public sealed record HaproxySettingsInput(
    string? Name,
    string? BaseUrl,
    string? Transport,
    string? ApiHost,
    int? ApiPort,
    string? ApiVersion,
    string? Username,
    string? StatsUsername,
    string? CaPem,
    bool? AllowSelfSigned,
    int? ServerApplicationId,
    int? ClusterId = null,
    string? StatsBaseUrl = null);

public sealed record HaproxyInstanceCreateInput(
    int? ServerId,
    string? Name,
    string? BaseUrl,
    string? Transport,
    string? ApiHost,
    int? ApiPort,
    string? ApiVersion,
    string? Username,
    string? StatsUsername,
    string? CaPem,
    bool? AllowSelfSigned,
    int? ServerApplicationId,
    int? ClusterId = null,
    string? StatsBaseUrl = null)
{
    public HaproxySettingsInput ToSettings() => new(
        Name, BaseUrl, Transport, ApiHost, ApiPort, ApiVersion, Username,
        StatsUsername, CaPem, AllowSelfSigned, ServerApplicationId, ClusterId,
        StatsBaseUrl);
}

public sealed record HaproxyDiscoveryItemDto(
    int Id,
    int ServerId,
    string ServerName,
    int ProviderEnvironmentId,
    string EnvironmentLabel,
    string Name,
    string BaseUrl,
    string Transport,
    string ApiVersion,
    string MonitoringChoice,
    string DiscoveryStatus,
    string? DetectedVersion,
    string? DetectedConfigPath,
    DateTime? LastSeenAt,
    DateTime? MonitoringChangedAt);

public sealed record HaproxyClusterInput(
    int? ProviderEnvironmentId,
    string? Name,
    string? Mode,
    string? Vip,
    string? Notes);

public sealed record HaproxyServerActionInput(
    string? Backend,
    string? Server,
    string? Action);

public sealed record HaproxySecretsInput(
    string? Password,
    string? StatsPassword,
    bool ClearPassword = false,
    bool ClearStatsPassword = false);

public sealed record HaproxyRawConfigDto(string Raw, int? ConfigurationVersion);

public sealed record HaproxyInstanceDto(
    int Id,
    int ServerId,
    string ServerName,
    int ProviderEnvironmentId,
    string EnvironmentLabel,
    int? ServerApplicationId,
    int? ClusterId,
    string? ClusterName,
    /// <summary>HaRole of the linked ServerApplication: Primary or Secondary.</summary>
    string? HaRole,
    string Name,
    string BaseUrl,
    string Transport,
    string ApiHost,
    int ApiPort,
    string ApiVersion,
    string? EffectiveApiVersion,
    string MonitoringChoice,
    string DiscoveryStatus,
    string? DetectedVersion,
    string? DetectedConfigPath,
    DateTime? LastSeenAt,
    DateTime? LastTestAt,
    string? LastTestStatus,
    string? LastTestDetail,
    DateTime? LastRefreshAt,
    string? LastRefreshStatus,
    string? LastRefreshDetail,
    int RouteCount,
    int ServerCount,
    int CertificateCount,
    string? Username,
    string? StatsUsername,
    string? StatsBaseUrl,
    string? CaPem,
    bool HasCredentials,
    bool AllowSelfSigned,
    int? ConfigurationVersion,
    DateTime? MonitoringChangedAt);

public sealed record HaproxyRouteDto(
    int Id,
    string Frontend,
    string Bind,
    string Mode,
    string Host,
    string Path,
    string Backend,
    bool IsDefault,
    string? RawCondition,
    int? ConfigurationVersion,
    DateTime CollectedAt,
    int? ProxyRouteId,
    string? ProxyRouteLabel,
    string? ApplicationName,
    int? HostPort);

public sealed record HaproxyServerDto(
    int Id,
    string Backend,
    string Server,
    string Address,
    string Status,
    string? CheckStatus,
    int? Weight,
    bool Configured,
    bool Runtime,
    string? Check,
    bool Backup,
    DateTime CollectedAt,
    IReadOnlyList<string> ApplicationNames);

public sealed record HaproxyDeploymentDto(
    int ServerId,
    string ServerName,
    string ServerAddress,
    int? HostPort,
    string? ApplicationName);

public sealed record HaproxyOverviewLiveDto(
    int InstanceId,
    int ServerId,
    string Name,
    string ServerName,
    DateTime At,
    IReadOnlyList<HaproxyLiveSeries> Series,
    HaproxyLiveProcess? Process);

public sealed record HaproxyGlobalMetricsDto(
    int InstanceId,
    string Name,
    IReadOnlyList<HaproxyMetricPointDto> Points);

public sealed record HaproxyGlobalRouteDto(
    int InstanceId,
    int Id,
    string Frontend,
    string Bind,
    string Mode,
    string Host,
    string Path,
    string Backend,
    bool IsDefault,
    string? RawCondition,
    int? ConfigurationVersion,
    DateTime CollectedAt);

public sealed record HaproxyGlobalServerDto(
    int InstanceId,
    int Id,
    string Backend,
    string Server,
    string Address,
    string Status,
    string? CheckStatus,
    int? Weight,
    bool Configured,
    bool Runtime,
    string? Check,
    bool Backup,
    DateTime CollectedAt);

public sealed record HaproxyProtocolLiveDto(
    DateTime At,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows);

public sealed record HaproxyMetricPointDto(
    DateTime Timestamp,
    long Req,
    long H4xx,
    long H5xx,
    long Bin,
    long Bout,
    long Scur,
    long Qcur,
    long Rtime,
    long Ctime,
    long Ttime,
    long Qtime);

public sealed record HaproxyMetricSeriesDto(
    string Proxy,
    string Server,
    IReadOnlyList<HaproxyMetricPointDto> Points,
    bool InConfiguration);

public sealed record HaproxyDiffLineDto(string Type, string Text);

public sealed record HaproxyListenInput(string Name, string Block);

public sealed record HaproxyChangePreviewDto(
    int PlanId,
    DateTime ExpiresAt,
    IReadOnlyList<HaproxyDiffLineDto> Diff,
    IReadOnlyList<string> Warnings);

/// <summary>Optional canary and health-check timeout used to apply a cluster plan.</summary>
public sealed record HaproxyClusterApplyInput(
    int? CanaryInstanceId,
    int? HealthCheckTimeoutSeconds);

public sealed record HaproxyClusterNodePreviewDto(
    int InstanceId,
    string InstanceName,
    IReadOnlyList<HaproxyDiffLineDto> Diff,
    IReadOnlyList<string> Warnings);

public sealed record HaproxyClusterChangePreviewDto(
    int PlanId,
    DateTime ExpiresAt,
    IReadOnlyList<HaproxyClusterNodePreviewDto> Nodes);

public sealed record HaproxyClusterNodeResultDto(
    int InstanceId,
    string InstanceName,
    string NodeState,
    string? Error);

public sealed record HaproxyClusterPlanDto(
    int PlanId,
    int ClusterId,
    string Status,
    DateTime ExpiresAt,
    IReadOnlyList<HaproxyClusterNodeResultDto> Nodes);

public sealed record HaproxyConfigSnapshotDto(
    int Id,
    int HaproxyInstanceId,
    DateTime CreatedAt,
    string? CreatedBy,
    int? ConfigurationVersion,
    string? Reason,
    int? PlanId);

public sealed record HaproxyCertificateDto(
    int Id,
    string StorageName,
    string Path,
    string Domains,
    string Issuer,
    DateTime? NotBefore,
    DateTime? NotAfter,
    long Size,
    DateTime CollectedAt,
    bool Expiring30,
    bool Expiring7);

/// <summary>A proposed or decided link between a HAProxy route and the inventory.</summary>
public sealed record HaproxyRouteBindingDto(
    int Id,
    int HaproxyInstanceId,
    string InstanceName,
    int HaproxyRouteSnapshotId,
    string Host,
    string Path,
    string Backend,
    int? ProxyRouteId,
    string? ProxyRouteRoute,
    string? ProxyRouteVirtualHost,
    int? ApplicationId,
    string Status,
    string? DecidedBy,
    DateTime? DecidedAt,
    // Progetti derivati: ApplicationEnvironment.Hostname + Project.Applications.
    IReadOnlyList<HaproxyBindingProjectDto> Projects,
    // Host senza progetto: da assegnare o ignorare, mai creato in automatico.
    bool ProjectUnmatched);

public sealed record HaproxyBindingProjectDto(int Id, string Name);

/// <summary>Inventory route an admin can assign to a binding.</summary>
public sealed record HaproxyRouteChoiceDto(
    int Id,
    string Route,
    string? VirtualHost,
    int? ListenPort);

/// <summary>Admin decision on a suggested binding.</summary>
public sealed record HaproxyRouteBindingInput(string Status, int? ProxyRouteId);

/// <summary>Bulk confirm of the suggested bindings that already point at a route.</summary>
public sealed record HaproxyRouteBindingBulkInput(List<int> BindingIds);

public sealed record HaproxyRouteBindingBulkResult(int Confirmed, int Skipped);

/// <summary>One runtime action applied to every node of a cluster.</summary>
public sealed record HaproxyClusterActionInput(
    string Backend,
    string Server,
    string Action,
    int? InstanceId);

public sealed record HaproxyClusterActionNodeDto(
    int InstanceId,
    string InstanceName,
    bool Succeeded,
    string? Error);

public sealed record HaproxyClusterActionDto(
    int ClusterId,
    int? ActiveInstanceId,
    IReadOnlyList<HaproxyClusterActionNodeDto> Nodes);

public sealed record HaproxyClusterDto(
    int Id,
    int ProviderEnvironmentId,
    string Name,
    string Mode,
    string? Vip,
    string? Notes,
    int InstanceCount,
    bool Divergent,
    int? LastPlanId);

public sealed record HaproxyClusterConsistencyDto(
    int ClusterId,
    bool? Consistent,
    IReadOnlyList<HaproxyClusterConsistencyNodeDto> Nodes);

public sealed record HaproxyClusterConsistencyNodeDto(
    int InstanceId,
    string Name,
    string? ConfigHash,
    string? Reason);

public sealed record HaproxyProtocolDto(
    string Proxy,
    string Server,
    long H2Req,
    long H2Sess,
    long H3Req,
    long H3Sess,
    long H2OpenConnections,
    long H2BackendOpenStreams,
    long H2ConnErrors,
    long H2StreamErrors,
    long QuicHandshakeFail,
    long QuicDroppedPkt,
    long QuicLostPkt,
    long QuicSentPkt,
    long QuicRetryError,
    long QuicTooShortDgram,
    long QuicRxbufFull,
    long QuicSocketFull,
    long H3VersionFallback,
    long H3ProtocolErrors,
    long QuicTransportErrors,
    long QpackEncoderErrors,
    long QpackDecoderErrors,
    long SslFailedHandshake,
    DateTime Bucket);

internal sealed class MetricAccumulator
{
    private long req;
    private long h4xx;
    private long h5xx;
    private long bin;
    private long bout;
    private long scur;
    private long qcur;
    private long rtime;
    private long ctime;
    private long ttime;
    private long qtime;
    private int samples;

    public void Add(HaproxyMetricSample row, HaproxyMetricSample? previous)
    {
        req += Delta(row.Req, previous?.Req);
        h4xx += Delta(row.H4xx, previous?.H4xx);
        h5xx += Delta(row.H5xx, previous?.H5xx);
        bin += Delta(row.Bin, previous?.Bin);
        bout += Delta(row.Bout, previous?.Bout);
        scur += row.Scur;
        qcur += row.Qcur;
        rtime += row.Rtime;
        ctime += row.Ctime;
        ttime += row.Ttime;
        qtime += row.Qtime;
        samples++;
    }

    public HaproxyMetricPointDto ToDto(DateTime timestamp) =>
        new(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc),
            req,
            h4xx,
            h5xx,
            bin,
            bout,
            scur,
            qcur,
            samples == 0 ? 0 : rtime / samples,
            samples == 0 ? 0 : ctime / samples,
            samples == 0 ? 0 : ttime / samples,
            samples == 0 ? 0 : qtime / samples);

    private static long Delta(long current, long? previous) =>
        previous is null ? 0 : current >= previous.Value
            ? current - previous.Value
            : current;
}
