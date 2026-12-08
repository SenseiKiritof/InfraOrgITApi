using System.Security.Claims;
using InfraOrgIt.Api.BuildingBlocks.Authorization;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.Infrastructure.Ssh;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Remote;

/// <summary>
/// Runs a global server action on any server. Shared by the HTTP endpoint and
/// the MCP action tool; the same script, audit row, idempotency and redaction
/// apply as for <see cref="ApplicationActionRunner"/>.
/// </summary>
public sealed class ServerActionRunner(
    ISshConnector ssh,
    ServerCredentialResolver credentials,
    IOptions<ServerAccessOptions> options,
    EnvironmentAccessService access,
    InfraOrgItDbContext db)
{
    public async Task<CommandResultDto> RunAsync(
        ClaimsPrincipal user,
        int serverId,
        int actionId,
        string? idempotencyKey,
        bool confirm,
        CancellationToken ct,
        string? command = null,
        bool requireCommand = false)
    {
        var prepared = await PrepareAsync(
            user, serverId, actionId, idempotencyKey, confirm, ct,
            command, requireCommand);
        return await ActionExecution.RunAsync(
            ssh, credentials, options, db, prepared, ct);
    }

    public async Task<ApplicationActionRunner.PreparedAction> PrepareAsync(
        ClaimsPrincipal user,
        int serverId,
        int actionId,
        string? idempotencyKey,
        bool confirm,
        CancellationToken ct,
        string? command = null,
        bool requireCommand = false)
    {
        var server = await db.Servers
                         .Include(x => x.ProviderEnvironment)
                         .Include(x => x.Credential)
                         .FirstOrDefaultAsync(x => x.Id == serverId, ct)
                     ?? throw Guard.NotFound("Server", serverId);

        await access.RequireOperatorAsync(
            user, [server.ProviderEnvironmentId], ct);

        var action = await db.ServerActions.AsNoTracking()
                         .Include(x => x.CommandTemplate)
                         .SingleOrDefaultAsync(x => x.Id == actionId, ct)
                     ?? throw Guard.NotFound("Azione", actionId);

        if (action.RequiresConfirmation && !confirm)
            throw new ApiException(
                StatusCodes.Status422UnprocessableEntity,
                "confirmation_required",
                $"L'azione {action.Label} richiede una conferma esplicita.");

        var requiresSudo =
            action.RequiresSudo ||
            (action.CommandTemplate?.RequiresSudo ?? false);
        var script = action.CommandTemplate?.Script ?? action.CustomScript ?? "";
        var custom = ApplicationActionRunner.ParseParameterValues(
            action.ParameterValuesJson);

        var isFreeCommand = string.Equals(
            action.CommandTemplate?.Name,
            ApplicationActionRunner.FreeCommandTemplateName,
            StringComparison.Ordinal);
        string? freeCommandText = null;
        if (!string.IsNullOrWhiteSpace(command))
        {
            if (!isFreeCommand)
                throw Guard.Unprocessable(
                    "Il comando custom è ammesso solo per le azioni 'Comando libero'.");
            freeCommandText = Guard.Text(command, "command", 500);
            custom["cmd"] = freeCommandText;
        }
        if (requireCommand && isFreeCommand && freeCommandText is null)
            throw Guard.Unprocessable(
                "Il comando è obbligatorio per le azioni 'Comando libero'.");

        CommandRenderer.CheckValues(script, custom);

        var builtIns = new Dictionary<string, string>
        {
            ["ServerName"] = server.Name,
            ["Hostname"] = server.Hostname,
            ["IpAddress"] = server.IpAddress
        };
        CommandRenderer.CheckValues(script, builtIns);

        var values = new Dictionary<string, string>(custom);
        foreach (var pair in builtIns)
            values[pair.Key] = pair.Value;
        var rendered = CommandRenderer.Render(script, values);

        if (idempotencyKey is { Length: > 100 })
            throw Guard.Unprocessable("Idempotency-Key supera 100 caratteri.");
        if (!string.IsNullOrEmpty(idempotencyKey) &&
            await db.CommandExecutions.AnyAsync(
                x => x.IdempotencyKey == idempotencyKey, ct))
            throw Guard.Conflict("Idempotency-Key già usata.");

        var username = user.Identity?.Name ?? "";
        var label = $"{server.Name}: {action.Label}";
        var auditScript = freeCommandText is null ? script : rendered;
        var execution = CommandAudit.Start(
            db, username, server, "Action", label, auditScript, DateTime.UtcNow,
            string.IsNullOrEmpty(idempotencyKey) ? null : idempotencyKey,
            requiresSudo);
        db.CommandExecutions.Add(execution);
        await db.SaveChangesAsync(ct);

        return new ApplicationActionRunner.PreparedAction(
            execution, server, rendered, label, custom, requiresSudo);
    }
}
