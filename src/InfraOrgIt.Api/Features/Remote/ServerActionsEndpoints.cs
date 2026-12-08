using System.Security.Claims;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Authorization;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Features.Settings;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.Infrastructure.Ssh;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Remote;

public static class ServerActionsEndpoints
{
    private static readonly string[] BuiltInNames =
    [
        "ServerName", "Hostname", "IpAddress"
    ];

    public static void Map(WebApplication app)
    {
        var actions = app.MapGroup("/api/server-actions").RequireAuthorization();
        actions.MapGet("", ListAsync);
        actions.MapPost("", CreateAsync);
        actions.MapPut("/{id:int}", UpdateAsync);
        actions.MapDelete("/{id:int}", DeleteAsync);

        var servers = app.MapGroup("/api/servers").RequireAuthorization();
        servers.MapGet("/{id:int}/actions", ListForServerAsync);
        servers.MapPost("/{id:int}/actions/{actionId:int}/run", RunAsync)
            .RequireRateLimiting("remote-run");
        servers.MapPost("/{id:int}/actions/{actionId:int}/intent", PrepareAsync)
            .RequireRateLimiting("remote-run");
    }

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal user,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        EnvironmentAccessService.RequireSystemAdmin(user);
        var actions = await db.ServerActions.AsNoTracking()
            .Include(x => x.CommandTemplate)
            .OrderBy(x => x.Order)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);
        return Results.Ok(actions.Select(ToConfigDto).ToList());
    }

    private static async Task<IResult> CreateAsync(
        ServerActionInput input,
        ClaimsPrincipal user,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        EnvironmentAccessService.RequireSystemAdmin(user);
        var entity = await ValidateAsync(input, db, ct);
        db.ServerActions.Add(entity);
        await db.SaveChangesAsync(ct);

        entity = await db.ServerActions.AsNoTracking()
            .Include(x => x.CommandTemplate)
            .SingleAsync(x => x.Id == entity.Id, ct);
        return Results.Ok(ToConfigDto(entity));
    }

    private static async Task<IResult> UpdateAsync(
        int id,
        ServerActionInput input,
        ClaimsPrincipal user,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        EnvironmentAccessService.RequireSystemAdmin(user);
        var entity = await db.ServerActions.SingleOrDefaultAsync(x => x.Id == id, ct)
                     ?? throw Guard.NotFound("Azione", id);

        var validated = await ValidateAsync(input, db, ct);
        entity.Label = validated.Label;
        entity.Order = validated.Order;
        entity.CommandTemplateId = validated.CommandTemplateId;
        entity.CustomScript = validated.CustomScript;
        entity.ParameterValuesJson = validated.ParameterValuesJson;
        entity.RequiresConfirmation = validated.RequiresConfirmation;
        entity.RequiresSudo = validated.RequiresSudo;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteAsync(
        int id,
        ClaimsPrincipal user,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        EnvironmentAccessService.RequireSystemAdmin(user);
        var entity = await db.ServerActions.SingleOrDefaultAsync(x => x.Id == id, ct)
                     ?? throw Guard.NotFound("Azione", id);

        db.ServerActions.Remove(entity);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ListForServerAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var server = await db.Servers
                         .Include(x => x.ProviderEnvironment)
                         .FirstOrDefaultAsync(x => x.Id == id, ct)
                     ?? throw Guard.NotFound("Server", id);
        await access.RequireOperatorAsync(user, [server.ProviderEnvironmentId], ct);

        var actions = await db.ServerActions.AsNoTracking()
            .Include(x => x.CommandTemplate)
            .OrderBy(x => x.Order)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);
        return Results.Ok(actions.Select(x => new ServerActionButtonDto(
            x.Id, x.Label, x.Order, x.RequiresConfirmation,
            x.RequiresSudo || (x.CommandTemplate?.RequiresSudo ?? false))).ToList());
    }

    private static async Task<IResult> RunAsync(
        int id,
        int actionId,
        ServerActionRunInput? input,
        HttpContext http,
        ClaimsPrincipal user,
        ServerActionRunner runner,
        ConnectionPolicyService policy,
        CancellationToken ct)
    {
        await policy.RequireServerTransportAsync(ct);
        var result = await runner.RunAsync(
            user, id, actionId, http.Request.Headers["Idempotency-Key"].ToString(),
            input?.Confirm ?? false, ct);
        return Results.Ok(result);
    }

    private static async Task<IResult> PrepareAsync(
        int id,
        int actionId,
        ServerActionRunInput? input,
        HttpContext http,
        ClaimsPrincipal user,
        ServerActionRunner runner,
        ConnectionPolicyService policy,
        IOptions<ServerAccessOptions> options,
        CancellationToken ct)
    {
        await policy.RequireClientIntentAllowedAsync(ct);
        var prepared = await runner.PrepareAsync(
            user,
            id,
            actionId,
            http.Request.Headers["Idempotency-Key"].ToString(),
            input?.Confirm ?? false,
            ct);
        return Results.Ok(new ApplicationActionIntentDto(
            prepared.Execution.Id,
            prepared.Server.Id,
            prepared.Label,
            prepared.Script,
            prepared.CustomValues,
            options.Value.CommandTimeoutMinutes * 60,
            prepared.RequiresSudo));
    }

    private static async Task<ServerAction> ValidateAsync(
        ServerActionInput input,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var label = Guard.Text(input.Label, "Label", 100);
        var hasTemplate = input.CommandTemplateId is not null;
        var hasCustom = !string.IsNullOrWhiteSpace(input.CustomScript);
        if (hasTemplate == hasCustom)
            throw Guard.Unprocessable("Indicare un comando base oppure uno script custom.");

        string script;
        if (hasTemplate)
        {
            var template = await db.CommandTemplates.AsNoTracking()
                               .SingleOrDefaultAsync(x => x.Id == input.CommandTemplateId, ct)
                           ?? throw Guard.NotFound("Comando", input.CommandTemplateId!.Value);
            script = template.Script;
        }
        else
        {
            script = input.CustomScript!;
        }

        var values = input.ParameterValues ?? [];
        if (values.Count > 50)
            throw Guard.Unprocessable("Troppi parametri: massimo 50.");

        foreach (var pair in values)
        {
            if (pair.Key.Length is 0 or > 100 || pair.Value.Length > 500)
                throw Guard.Unprocessable("Parametro non valido: nome massimo 100, valore massimo 500.");
        }

        CommandRenderer.CheckValues(script, values);
        var missing = CommandRenderer.Placeholders(script)
            .Where(name => !BuiltInNames.Contains(name) && !values.ContainsKey(name))
            .ToList();
        if (missing.Count > 0)
            throw Guard.Unprocessable($"Segnaposto senza valore: {string.Join(", ", missing)}.");

        return new ServerAction
        {
            Label = label,
            Order = input.Order,
            CommandTemplateId = hasTemplate ? input.CommandTemplateId : null,
            CustomScript = hasTemplate ? null : script,
            ParameterValuesJson = JsonSerializer.Serialize(values),
            RequiresConfirmation = input.RequiresConfirmation,
            RequiresSudo = input.RequiresSudo
        };
    }

    private static ServerActionConfigDto ToConfigDto(ServerAction action) => new(
        action.Id,
        action.Label,
        action.Order,
        action.CommandTemplateId,
        action.CommandTemplate?.Name,
        action.CustomScript,
        ApplicationActionRunner.ParseParameterValues(action.ParameterValuesJson),
        action.RequiresConfirmation,
        action.RequiresSudo || (action.CommandTemplate?.RequiresSudo ?? false));
}

public sealed record ServerActionInput(
    string? Label,
    int Order,
    int? CommandTemplateId,
    string? CustomScript,
    Dictionary<string, string>? ParameterValues,
    bool RequiresConfirmation,
    bool RequiresSudo);

public sealed record ServerActionConfigDto(
    int Id,
    string Label,
    int Order,
    int? CommandTemplateId,
    string? CommandTemplateName,
    string? CustomScript,
    Dictionary<string, string> ParameterValues,
    bool RequiresConfirmation,
    bool RequiresSudo);

public sealed record ServerActionButtonDto(
    int Id,
    string Label,
    int Order,
    bool RequiresConfirmation,
    bool RequiresSudo);

public sealed record ServerActionRunInput(bool Confirm = false);
