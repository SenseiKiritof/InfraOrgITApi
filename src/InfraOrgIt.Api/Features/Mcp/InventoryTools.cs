using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Audit;
using InfraOrgIt.Api.BuildingBlocks.Authorization;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Remote;
using InfraOrgIt.Api.Features.Topology;
using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace InfraOrgIt.Api.Features.Mcp;

/// <summary>
/// Read-only MCP tools over the inventory and operational history. Every
/// call writes an audit row; action tools live in <see cref="ActionTools"/>.
/// </summary>
[McpServerToolType]
public static class InventoryTools
{
    [McpServerTool(Name = "list_servers", ReadOnly = true, UseStructuredContent = true)]
    [Description("List the servers in the inventory with name, IP, hostname, public IP and environment.")]
    public static async Task<ServersResponse> ListServers(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional text filter on name, IP or hostname")] string? q = null,
        [Description("Maximum rows, 1-200")] int limit = 50,
        [Description("Rows to skip, default 0")] int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(offset, 0);
        var query = db.Servers.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim();
            query = query.Where(x =>
                x.Name.Contains(text) ||
                x.IpAddress.Contains(text) ||
                x.Hostname.Contains(text));
        }

        var items = await query
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .Select(x => new ServerRow(
                x.Id,
                x.Name,
                x.Hostname,
                x.IpAddress,
                x.PublicIpAddress,
                x.OperatingSystem,
                x.ProviderEnvironment!.Provider!.Name + " / " +
                x.ProviderEnvironment!.EnvironmentDefinition!.Name))
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_servers", new { q, limit, count = items.Count }, ct);
        return new ServersResponse(items);
    }

    [McpServerTool(Name = "list_server_actions", ReadOnly = true, UseStructuredContent = true)]
    [Description("List the global server actions available on every server (id, label, flags).")]
    public static async Task<ServerActionsResponse> ListServerActions(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional text filter on label")] string? q = null,
        [Description("Maximum rows, 1-200")] int limit = 50,
        [Description("Rows to skip, default 0")] int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(offset, 0);
        var query = db.ServerActions.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim();
            query = query.Where(x => x.Label.Contains(text));
        }

        var items = await query
            .OrderBy(x => x.Order)
            .ThenBy(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .Select(x => new ServerActionRow(
                x.Id,
                x.Label,
                x.Order,
                x.RequiresConfirmation,
                x.RequiresSudo ||
                (x.CommandTemplate != null && x.CommandTemplate.RequiresSudo)))
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_server_actions", new { q, limit, count = items.Count }, ct);
        return new ServerActionsResponse(items);
    }

    [McpServerTool(Name = "list_application_actions", ReadOnly = true, UseStructuredContent = true)]
    [Description("List the configured actions of an application deployment with their flags and command template (never the script).")]
    public static async Task<ApplicationActionsResponse> ListApplicationActions(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Server application deployment id")] int serverApplicationId,
        [Description("Optional text filter on label")] string? q = null,
        [Description("Maximum rows, 1-200")] int limit = 50,
        [Description("Rows to skip, default 0")] int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(offset, 0);
        var deployment = await db.ServerApplications.AsNoTracking()
            .Where(x => x.Id == serverApplicationId)
            .Select(x => new
            {
                applicationId = x.ApplicationVersion!.ApplicationId,
                applicationName = x.ApplicationVersion!.Application!.Name
            })
            .SingleOrDefaultAsync(ct);
        if (deployment is null)
        {
            await McpToolAudit.RecordAsync(audit, user, "list_application_actions",
                "Error", new { serverApplicationId }, "not_found", ct,
                targetType: "ServerApplication", targetId: serverApplicationId);
            throw new McpException($"Deployment {serverApplicationId} non trovato.");
        }

        var query = db.ApplicationActions.AsNoTracking()
            .Where(x => x.ApplicationId == deployment.applicationId);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim();
            query = query.Where(x => x.Label.Contains(text));
        }

        var items = await query
            .OrderBy(x => x.Order)
            .ThenBy(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .Select(x => new ApplicationActionRow(
                x.Id,
                x.Label,
                x.Order,
                x.RequiresConfirmation,
                x.RequiresSudo ||
                (x.CommandTemplate != null && x.CommandTemplate.RequiresSudo),
                x.CommandTemplate == null ? null : x.CommandTemplate.Name,
                x.CommandTemplate != null &&
                x.CommandTemplate.Name == ApplicationActionRunner.FreeCommandTemplateName))
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_application_actions",
            new { serverApplicationId, q, limit, count = items.Count }, ct);
        return new ApplicationActionsResponse(
            deployment.applicationId, deployment.applicationName, items);
    }

    [McpServerTool(Name = "list_providers", ReadOnly = true, UseStructuredContent = true)]
    [Description("List the providers with their provider environments (id and name labels).")]
    public static async Task<ProvidersResponse> ListProviders(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional text filter on provider name")] string? q = null,
        [Description("Maximum providers, 1-200")] int limit = 50,
        [Description("Providers to skip, default 0")] int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(offset, 0);
        var query = db.Providers.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim();
            query = query.Where(x => x.Name.Contains(text));
        }

        var items = await query
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .Select(x => new ProviderRow(
                x.Id,
                x.Name,
                x.ProviderEnvironments
                    .OrderBy(pe => pe.Id)
                    .Select(pe => new ProviderEnvironmentRow(
                        pe.Id,
                        pe.EnvironmentDefinitionId,
                        pe.EnvironmentDefinition!.Name))
                    .ToList()))
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_providers", new { q, limit, count = items.Count }, ct);
        return new ProvidersResponse(items);
    }

    [McpServerTool(Name = "get_server", ReadOnly = true, UseStructuredContent = true)]
    [Description("Get one server with sizing, OS, HA node, operator and deployments.")]
    public static async Task<ServerDetailResponse> GetServer(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Server id")] int id)
    {
        var item = await LoadServerAsync(db, id, ct);
        if (item is null)
        {
            await McpToolAudit.RecordAsync(audit, user, "get_server", "Error", new { id }, "not_found", ct,
                serverId: id, targetType: "Server", targetId: id);
            throw new McpException($"Server {id} non trovato.");
        }

        await McpToolAudit.OkAsync(audit, user, "get_server", new { id }, ct,
            serverId: id, targetType: "Server", targetId: id);
        return item;
    }

    internal static async Task<ServerDetailResponse?> LoadServerAsync(
        InfraOrgItDbContext db,
        int id,
        CancellationToken ct) =>
        await db.Servers.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new ServerDetailResponse(
                x.Id,
                x.Name,
                x.Hostname,
                x.IpAddress,
                x.PublicIpAddress,
                x.CpuCores,
                x.MemoryGb,
                x.DiskGb,
                x.OperatingSystem,
                x.HaNode,
                x.ManagedBy,
                x.ProviderEnvironment!.Provider!.Name + " / " +
                x.ProviderEnvironment!.EnvironmentDefinition!.Name,
                x.ServerApplications.Select(sa => new ServerDeploymentRow(
                    sa.Id,
                    sa.ApplicationVersion!.Application!.Name,
                    sa.ApplicationVersion.VersionNumber,
                    sa.ExposedPort,
                    sa.Runtime,
                    sa.ContainerName,
                    sa.HostPort,
                    sa.HaRole)).ToList()))
            .SingleOrDefaultAsync(ct);

    /// <summary>
    /// The text form of <see cref="LoadServerAsync"/>, used by the resource
    /// templates: resources keep returning a JSON string.
    /// </summary>
    internal static async Task<string?> LoadServerJsonAsync(
        InfraOrgItDbContext db,
        int id,
        CancellationToken ct) =>
        await LoadServerAsync(db, id, ct) is { } item
            ? JsonSerializer.Serialize(item, McpJson.Options)
            : null;

    internal static async Task<ApplicationDetailResponse?> LoadApplicationAsync(
        InfraOrgItDbContext db,
        int id,
        CancellationToken ct) =>
        await db.Applications.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new ApplicationDetailResponse(
                x.Id,
                x.Name,
                x.Description,
                x.BasePath,
                x.ListeningOnPort,
                x.Type,
                x.Versions
                    .OrderByDescending(v => v.CreatedAt)
                    .Select(v => new ApplicationVersionRow(
                        v.Id,
                        v.VersionNumber,
                        v.CreatedAt))
                    .ToList(),
                x.Versions
                    .SelectMany(v => v.ServerApplications)
                    .Select(sa => new ApplicationDeploymentRow(
                        sa.Id,
                        sa.ServerId,
                        sa.Server!.Name,
                        sa.ApplicationVersion!.VersionNumber,
                        sa.ExposedPort,
                        sa.HostPort,
                        sa.ContainerName))
                    .ToList()))
            .SingleOrDefaultAsync(ct);

    /// <summary>
    /// The text form of <see cref="LoadApplicationAsync"/>, used by the
    /// resource templates.
    /// </summary>
    internal static async Task<string?> LoadApplicationJsonAsync(
        InfraOrgItDbContext db,
        int id,
        CancellationToken ct) =>
        await LoadApplicationAsync(db, id, ct) is { } item
            ? JsonSerializer.Serialize(item, McpJson.Options)
            : null;

    [McpServerTool(Name = "list_applications", ReadOnly = true, UseStructuredContent = true)]
    [Description("List the application catalog with type, base path, listening port and version count.")]
    public static async Task<ApplicationsResponse> ListApplications(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional text filter on application name")] string? q = null,
        [Description("Maximum rows, 1-200")] int limit = 50,
        [Description("Rows to skip, default 0")] int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(offset, 0);
        var query = db.Applications.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim();
            query = query.Where(x => x.Name.Contains(text));
        }

        var items = await query
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .Select(x => new ApplicationRow(
                x.Id,
                x.Name,
                x.Description,
                x.BasePath,
                x.ListeningOnPort,
                x.Type,
                x.Versions.Count))
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_applications", new { q, limit, count = items.Count }, ct);
        return new ApplicationsResponse(items);
    }

    [McpServerTool(Name = "get_application", ReadOnly = true, UseStructuredContent = true)]
    [Description("Get one application with its versions and deployments.")]
    public static async Task<ApplicationDetailResponse> GetApplication(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Application id")] int id)
    {
        var item = await LoadApplicationAsync(db, id, ct);
        if (item is null)
        {
            await McpToolAudit.RecordAsync(audit, user, "get_application", "Error", new { id }, "not_found", ct,
                targetType: "Application", targetId: id);
            throw new McpException($"Applicazione {id} non trovata.");
        }

        await McpToolAudit.OkAsync(audit, user, "get_application", new { id }, ct,
            targetType: "Application", targetId: id);
        return item;
    }

    [McpServerTool(Name = "list_projects", ReadOnly = true, UseStructuredContent = true)]
    [Description("List the projects with their application count.")]
    public static async Task<ProjectsResponse> ListProjects(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var items = await db.Projects.AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new ProjectRow(
                x.Id,
                x.Name,
                x.Description,
                x.Applications.Count))
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(audit, user, "list_projects", new { count = items.Count }, ct);
        return new ProjectsResponse(items);
    }

    [McpServerTool(Name = "get_project", ReadOnly = true, UseStructuredContent = true)]
    [Description("Get one project with its applications.")]
    public static async Task<ProjectDetailResponse> GetProject(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Project id")] int id)
    {
        var item = await db.Projects.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new ProjectDetailResponse(
                x.Id,
                x.Name,
                x.Description,
                x.Applications
                    .OrderBy(a => a.Name)
                    .Select(a => new ProjectApplicationRow(
                        a.Id,
                        a.Name,
                        a.Description,
                        a.BasePath,
                        a.ListeningOnPort,
                        a.Type,
                        a.Versions.Count))
                    .ToList()))
            .SingleOrDefaultAsync(ct);

        if (item is null)
        {
            await McpToolAudit.RecordAsync(audit, user, "get_project", "Error", new { id }, "not_found", ct,
                targetType: "Project", targetId: id);
            throw new McpException($"Progetto {id} non trovato.");
        }

        await McpToolAudit.OkAsync(audit, user, "get_project", new { id }, ct,
            targetType: "Project", targetId: id);
        return item;
    }

    [McpServerTool(Name = "list_deployments", ReadOnly = true, UseStructuredContent = true)]
    [Description("List application deployments, optionally filtered by application or server.")]
    public static async Task<DeploymentsResponse> ListDeployments(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional application id")] int? applicationId = null,
        [Description("Optional server id")] int? serverId = null,
        [Description("Maximum rows, 1-200")] int limit = 100,
        [Description("Rows to skip, default 0")] int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(offset, 0);
        var query = db.ServerApplications.AsNoTracking();
        if (applicationId is not null)
            query = query.Where(x => x.ApplicationVersion!.ApplicationId == applicationId);
        if (serverId is not null)
            query = query.Where(x => x.ServerId == serverId);

        var items = await query
            .OrderBy(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .Select(x => new DeploymentRow(
                x.Id,
                x.ServerId,
                x.Server!.Name,
                x.ApplicationVersion!.ApplicationId,
                x.ApplicationVersion!.Application!.Name,
                x.ApplicationVersion.VersionNumber,
                x.ExposedPort,
                x.Runtime,
                x.ContainerImage,
                x.ContainerName,
                x.ComposeDirectory,
                x.HostPort,
                x.HaRole))
            .ToListAsync(ct);

        var targetType = applicationId is not null
            ? "Application"
            : serverId is not null ? "Server" : null;
        await McpToolAudit.OkAsync(audit, user, "list_deployments",
            new { applicationId, serverId, count = items.Count }, ct,
            serverId: serverId, targetType: targetType,
            targetId: applicationId ?? serverId);
        return new DeploymentsResponse(items);
    }

    [McpServerTool(Name = "list_reachability_tests", ReadOnly = true, UseStructuredContent = true)]
    [Description("List the configured reachability tests, optionally filtered by server, with the server name.")]
    public static async Task<ReachabilityTestsResponse> ListReachabilityTests(
        InfraOrgItDbContext db,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional server id")] int? serverId = null,
        [Description("Maximum rows, 1-200")] int limit = 100,
        [Description("Rows to skip, default 0")] int offset = 0)
    {
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(offset, 0);
        if (serverId is not null &&
            !await db.Servers.AnyAsync(x => x.Id == serverId, ct))
        {
            await McpToolAudit.RecordAsync(
                audit, user, "list_reachability_tests", "Error",
                new { serverId }, "not_found", ct, serverId,
                serverId is null ? null : "Server", serverId);
            throw new McpException($"Server {serverId} non trovato.");
        }

        var query = db.ReachabilityTests.AsNoTracking();
        if (serverId is not null)
            query = query.Where(x => x.ServerId == serverId);

        var items = await query
            .OrderBy(x => x.Hostname)
            .ThenBy(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .Select(x => new ReachabilityTestRow(
                x.Id,
                x.ServerId,
                x.Server == null ? null : x.Server.Name,
                x.Hostname,
                x.Port,
                x.Description))
            .ToListAsync(ct);

        await McpToolAudit.OkAsync(
            audit, user, "list_reachability_tests",
            new { serverId, limit, count = items.Count }, ct, serverId,
            serverId is null ? null : "Server", serverId);
        return new ReachabilityTestsResponse(items);
    }

    [McpServerTool(Name = "get_topology", ReadOnly = true, UseStructuredContent = true)]
    [Description("Get the read-only topology model with providers, environments, servers, applications and proxy connections. Narrow it with the filters when the inventory is large.")]
    public static async Task<TopologyDto> GetTopology(
        TopologyService topology,
        IAuditService audit,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional provider id")] int? providerId = null,
        [Description("Optional environment definition id")] int? environmentId = null,
        [Description("Optional project id")] int? projectId = null,
        [Description("Maximum servers in the model, 1-1000")] int maxServers = 100)
    {
        maxServers = Math.Clamp(maxServers, 1, 1000);
        var model = await topology.BuildAsync(
            new TopologyFilter(providerId, environmentId, projectId), ct);
        var serverCount = model.Providers
            .SelectMany(p => p.Environments)
            .SelectMany(e => e.Servers)
            .Count();

        var detail = new
        {
            providerId,
            environmentId,
            projectId,
            maxServers,
            servers = serverCount,
            connections = model.ProxyConnections.Count
        };
        if (serverCount > maxServers)
        {
            await McpToolAudit.RecordAsync(
                audit, user, "get_topology", "Error", detail, "too_large", ct);
            throw new McpException(
                $"Topologia troppo grande: {serverCount} server, massimo {maxServers}. Restringi con providerId, environmentId o projectId.");
        }

        await McpToolAudit.OkAsync(audit, user, "get_topology", detail, ct);
        return model;
    }

    [McpServerTool(Name = "list_executions", ReadOnly = true, UseStructuredContent = true)]
    [Description("List recent command executions with their output. Requires SystemAdmin.")]
    public static async Task<ExecutionsResponse> ListExecutions(
        InfraOrgItDbContext db,
        IAuditService audit,
        EnvironmentAccessService access,
        ClaimsPrincipal user,
        CancellationToken ct,
        [Description("Optional server id")] int? serverId = null,
        [Description("Optional kind: Action, Reachability or Console")] string? kind = null,
        [Description("Maximum rows, 1-100")] int limit = 50,
        [Description("Rows to skip, default 0")] int offset = 0)
    {
        try
        {
            await access.RequireSystemAdminAsync(user, ct);
        }
        catch (ApiException)
        {
            await McpToolAudit.RecordAsync(
                audit, user, "list_executions", "Denied",
                new { serverId, kind, limit }, "forbidden", ct, serverId,
                serverId is null ? null : "Server", serverId);
            throw new McpException("Operazione riservata a SystemAdmin.");
        }

        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(offset, 0);
        var query = db.CommandExecutions.AsNoTracking();
        if (serverId is not null)
            query = query.Where(x => x.ServerId == serverId);
        if (!string.IsNullOrWhiteSpace(kind))
        {
            var value = kind.Trim();
            query = query.Where(x => x.Kind == value);
        }

        var rows = await query
            .OrderByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .Select(x => new ExecutionRow(
                x.Id,
                x.Username,
                x.ServerId,
                x.ServerName,
                x.Kind,
                x.Label,
                x.ExitCode,
                x.Output,
                x.StartedAt,
                x.EndedAt))
            .ToListAsync(ct);

        var items = rows
            .Select(x => x with
            {
                Output = x.Output.Length > 4000 ? x.Output[..4000] : x.Output
            })
            .ToList();

        await McpToolAudit.OkAsync(
            audit, user, "list_executions",
            new { serverId, kind, limit, count = items.Count }, ct, serverId,
            serverId is null ? null : "Server", serverId);
        return new ExecutionsResponse(items);
    }
}
