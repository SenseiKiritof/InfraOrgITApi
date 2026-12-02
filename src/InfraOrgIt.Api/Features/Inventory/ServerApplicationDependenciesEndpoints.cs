using System.Linq.Expressions;
using System.Security.Claims;
using InfraOrgIt.Api.BuildingBlocks.Authorization;
using InfraOrgIt.Api.BuildingBlocks.Pagination;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.Features.Inventory;

public static class ServerApplicationDependenciesEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/server-application-dependencies").RequireAuthorization();

        group.MapGet("", ListAsync);
        group.MapGet("/{id:int}", GetAsync);
        group.MapPost("", CreateAsync);
        group.MapPut("/{id:int}", UpdateAsync);
        group.MapDelete("/{id:int}", DeleteAsync);
    }

    private static async Task<IResult> ListAsync(
        HttpContext http,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var page = PageRequest.From(http);
        var serverApplicationId = PageRequest.IntQuery(http, "serverApplicationId");

        var query = db.ServerApplicationDependencies.AsNoTracking();
        if (serverApplicationId is not null)
            query = query.Where(x => x.SourceServerApplicationId == serverApplicationId);
        if (page.Q is not null)
            query = query.Where(x => x.Url.Contains(page.Q) ||
                                     (x.Description != null && x.Description.Contains(page.Q)));

        query = page.Sort switch
        {
            "url" => query.OrderBy(x => x.Url).ThenBy(x => x.Id),
            "-url" => query.OrderByDescending(x => x.Url).ThenBy(x => x.Id),
            _ => query.OrderBy(x => x.Id)
        };

        var total = await query.CountAsync(ct);
        var items = await query
            .Skip((page.Page - 1) * page.PageSize)
            .Take(page.PageSize)
            .Select(ToDto)
            .ToListAsync(ct);

        return Results.Ok(new PagedResult<ServerApplicationDependencyDto>(items, total, page.Page, page.PageSize));
    }

    private static async Task<IResult> GetAsync(int id, InfraOrgItDbContext db, CancellationToken ct)
    {
        var dto = await db.ServerApplicationDependencies.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(ToDto)
            .SingleOrDefaultAsync(ct);
        return dto is null ? throw Guard.NotFound("Dipendenza", id) : Results.Ok(dto);
    }

    private static async Task<IResult> CreateAsync(
        ServerApplicationDependencyInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var sourceEnvironmentId = await SourceEnvironmentAsync(db, input.SourceServerApplicationId, ct);
        await access.RequireAdminAsync(user, [sourceEnvironmentId], ct);

        var url = ValidateUrl(input.Url);
        var description = Guard.OptionalText(input.Description, "Description", 200);
        var sourceId = input.SourceServerApplicationId!.Value;
        await EnsureUniqueAsync(db, sourceId, url, null, ct);

        var entity = new ServerApplicationDependency
        {
            SourceServerApplicationId = sourceId,
            Url = url,
            Description = description
        };
        db.ServerApplicationDependencies.Add(entity);
        await db.SaveChangesAsync(ct);

        return Results.Ok(await LoadAsync(db, entity.Id, ct));
    }

    private static async Task<IResult> UpdateAsync(
        int id,
        ServerApplicationDependencyInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var entity = await db.ServerApplicationDependencies.SingleOrDefaultAsync(x => x.Id == id, ct)
                     ?? throw Guard.NotFound("Dipendenza", id);

        var originalEnvironmentId = await SourceEnvironmentAsync(db, entity.SourceServerApplicationId, ct);
        var targetEnvironmentId = await SourceEnvironmentAsync(db, input.SourceServerApplicationId, ct);
        await access.RequireAdminAsync(
            user,
            originalEnvironmentId == targetEnvironmentId
                ? [originalEnvironmentId]
                : [originalEnvironmentId, targetEnvironmentId],
            ct);

        var url = ValidateUrl(input.Url);
        var description = Guard.OptionalText(input.Description, "Description", 200);
        var sourceId = input.SourceServerApplicationId!.Value;
        await EnsureUniqueAsync(db, sourceId, url, id, ct);

        entity.SourceServerApplicationId = sourceId;
        entity.Url = url;
        entity.Description = description;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var entity = await db.ServerApplicationDependencies.SingleOrDefaultAsync(x => x.Id == id, ct)
                     ?? throw Guard.NotFound("Dipendenza", id);

        var environmentId = await SourceEnvironmentAsync(db, entity.SourceServerApplicationId, ct);
        await access.RequireAdminAsync(user, [environmentId], ct);

        db.ServerApplicationDependencies.Remove(entity);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<int> SourceEnvironmentAsync(
        InfraOrgItDbContext db, int? serverApplicationId, CancellationToken ct)
    {
        if (serverApplicationId is null)
            throw Guard.Unprocessable("Il campo SourceServerApplicationId è obbligatorio.");

        return await db.ServerApplications.AsNoTracking()
                   .Where(x => x.Id == serverApplicationId.Value)
                   .Select(x => (int?)x.Server!.ProviderEnvironmentId)
                   .SingleOrDefaultAsync(ct)
               ?? throw Guard.NotFound("Applicazione deployata", serverApplicationId.Value);
    }

    private static async Task EnsureUniqueAsync(
        InfraOrgItDbContext db, int sourceId, string url, int? exceptId, CancellationToken ct)
    {
        if (await db.ServerApplicationDependencies.AnyAsync(
                x => x.SourceServerApplicationId == sourceId && x.Url == url &&
                     (exceptId == null || x.Id != exceptId), ct))
            throw Guard.Conflict($"La dipendenza {url} è già registrata per questa applicazione.");
    }

    internal static string ValidateUrl(string? value)
    {
        var text = Guard.Text(value, "Url", 500);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw Guard.Unprocessable(
                "Il campo Url deve essere un URL assoluto http/https, es. https://host:8443/api.");
        if (uri.UserInfo.Length != 0)
            throw Guard.Unprocessable("Il campo Url non può contenere credenziali.");
        if (uri.Query.Length != 0 || text.Contains('?'))
            throw Guard.Unprocessable("Il campo Url non può contenere una query string.");
        if (uri.Fragment.Length != 0 || text.Contains('#'))
            throw Guard.Unprocessable("Il campo Url non può contenere un frammento.");
        return text;
    }

    private static async Task<ServerApplicationDependencyDto> LoadAsync(
        InfraOrgItDbContext db, int id, CancellationToken ct) =>
        await db.ServerApplicationDependencies.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(ToDto)
            .SingleAsync(ct);

    private static readonly Expression<Func<ServerApplicationDependency, ServerApplicationDependencyDto>> ToDto =
        x => new ServerApplicationDependencyDto(
            x.Id,
            x.SourceServerApplicationId,
            x.Url,
            x.Description,
            x.CreatedAt,
            x.UpdatedAt,
            x.Version);
}

public sealed record ServerApplicationDependencyInput(
    int? SourceServerApplicationId,
    string? Url,
    string? Description);

public sealed record ServerApplicationDependencyDto(
    int Id,
    int SourceServerApplicationId,
    string Url,
    string? Description,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    int Version);
