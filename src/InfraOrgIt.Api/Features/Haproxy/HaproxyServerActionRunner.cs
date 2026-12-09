using System.Security.Claims;
using InfraOrgIt.Api.BuildingBlocks.Audit;
using InfraOrgIt.Api.BuildingBlocks.Authorization;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// Server state change on one HAProxy backend server, shared by the HTTP
/// endpoint and the MCP action tool. Success and downstream failures are
/// audited here; validation and authorization errors propagate unchanged.
/// </summary>
public sealed class HaproxyServerActionRunner(
    InfraOrgItDbContext db,
    EnvironmentAccessService access,
    HaproxyClientFactory clients,
    HaproxyStatsClientFactory statsClients,
    IAuditService audit)
{
    public async Task ExecuteAsync(
        ClaimsPrincipal user,
        int instanceId,
        string? backend,
        string? server,
        string? action,
        CancellationToken ct)
    {
        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .SingleOrDefaultAsync(x => x.Id == instanceId, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", instanceId);
        await access.RequireOperatorAsync(
            user, [instance.Server!.ProviderEnvironmentId], ct);
        var normalizedAction = action?.Trim().ToLowerInvariant() ?? "";
        var stateActions = normalizedAction is "ready" or "drain" or "maint";
        if (!stateActions &&
            normalizedAction is not ("check-on" or "check-off" or "force-up"
                or "force-nolb" or "force-down" or "shutdown"))
            throw Guard.Unprocessable(
                "Azione ammessa: ready, drain, maint, check-on, check-off, " +
                "force-up, force-nolb, force-down, shutdown.");
        var normalizedBackend = Guard.Text(backend, "Backend", 100);
        var normalizedServer = Guard.Text(server, "Server", 200);
        var statsOnly = instance.ApiVersion == "stats";
        var useStats = statsOnly || !stateActions;
        if (!stateActions && string.IsNullOrWhiteSpace(instance.StatsBaseUrl))
            throw Guard.Unprocessable(
                "Azione disponibile solo con la pagina stats configurata.");
        try
        {
            if (useStats)
            {
                await using var statsClient = await statsClients.CreateAsync(
                    instance, instance.Server, ct);
                await statsClient.SetServerActionAsync(
                    normalizedBackend, normalizedServer, normalizedAction, ct);
            }
            else
            {
                await using var client = await clients.CreateAsync(
                    instance, instance.Server, ct);
                await client.SetServerStateAsync(
                    normalizedBackend, normalizedServer, normalizedAction, ct);
            }
            await audit.RecordAsync(AuditEntries.Change(
                user, "haproxy.server-action", "HaproxyInstance", instanceId,
                detail: new
                {
                    backend = normalizedBackend,
                    server = normalizedServer,
                    action = normalizedAction
                }), ct);
        }
        catch (Exception)
        {
            var (actorUserId, actorUsername, clientId) =
                AuditEntries.Actor(user);
            await audit.RecordAsync(new AuditEntry(
                "AdminChange", "haproxy.server-action", "Error",
                ActorUserId: actorUserId,
                ActorUsername: actorUsername,
                ClientId: clientId,
                TargetType: "HaproxyInstance",
                TargetId: instanceId,
                ErrorCode: "downstream_error",
                Detail: new
                {
                    backend = normalizedBackend,
                    server = normalizedServer,
                    action = normalizedAction
                }), ct);
            throw;
        }
    }
}
