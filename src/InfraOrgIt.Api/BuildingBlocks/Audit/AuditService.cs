using System.Security.Claims;
using System.Text.Json;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.BuildingBlocks.Audit;

public sealed record AuditEntry(
    string Kind,
    string Action,
    string Outcome,
    int? ActorUserId = null,
    string? ActorUsername = null,
    string? ClientId = null,
    string? TargetType = null,
    int? TargetId = null,
    int? ServerId = null,
    string? TargetHost = null,
    int? TargetPort = null,
    int? LocalPort = null,
    string? ErrorCode = null,
    int DurationMs = 0,
    string? CorrelationId = null,
    object? Detail = null);

public interface IAuditService
{
    Task RecordAsync(AuditEntry entry, CancellationToken ct = default);
}

/// <summary>Builds audit entries with the identity of the calling principal.</summary>
public static class AuditEntries
{
    public static AuditEntry Change(
        ClaimsPrincipal user,
        string action,
        string targetType,
        int targetId,
        int? serverId = null,
        object? detail = null)
    {
        var (userId, username, clientId) = Actor(user);
        return new AuditEntry(
            "AdminChange",
            action,
            "Ok",
            ActorUserId: userId,
            ActorUsername: username,
            ClientId: clientId,
            TargetType: targetType,
            TargetId: targetId,
            ServerId: serverId,
            Detail: detail);
    }

    public static (int? UserId, string Username, string? ClientId) Actor(
        ClaimsPrincipal user)
    {
        // Session principals put the username in NameIdentifier; bearer
        // principals put the numeric user id there.
        var identifier = user.FindFirstValue(ClaimTypes.NameIdentifier);
        int? userId = int.TryParse(identifier, out var id) ? id : null;
        return (userId, user.Identity?.Name ?? "", user.FindFirstValue("api_token_id"));
    }

    /// <summary>
    /// Failed admin change: same shape as <see cref="Change"/> with an error
    /// outcome. The detail must stay generic, never the raw exception message.
    /// </summary>
    public static AuditEntry Failure(
        ClaimsPrincipal user,
        string action,
        string targetType,
        int targetId,
        string errorCode,
        int? serverId = null,
        object? detail = null)
    {
        var (userId, username, clientId) = Actor(user);
        return new AuditEntry(
            "AdminChange",
            action,
            "Error",
            ActorUserId: userId,
            ActorUsername: username,
            ClientId: clientId,
            TargetType: targetType,
            TargetId: targetId,
            ServerId: serverId,
            ErrorCode: errorCode,
            Detail: detail);
    }
}

/// <summary>
/// Append-only audit writer shared by MCP tool calls and tunnel sessions.
/// Callers pass already-redacted detail; the writer only caps its size.
/// Every new row extends a SHA-256 hash chain (see <see cref="AuditChain"/>).
/// </summary>
public sealed class AuditService(InfraOrgItDbContext db) : IAuditService
{
    private const int DetailLimit = 4096;
    private static readonly string[] Kinds =
    [
        "McpToolCall", "TunnelStart", "TunnelStop", "TunnelError",
        "ClientCheck", "CredentialDownload", "FileTransfer", "AdminChange"
    ];
    private static readonly string[] Outcomes = ["Ok", "Error", "Denied"];
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    // One API process serializes the chain. Multi-instance deployments need a
    // database lock or a single-writer queue; otherwise two processes can read
    // the same predecessor and fork the chain.
    private static readonly SemaphoreSlim ChainLock = new(1, 1);

    public async Task RecordAsync(AuditEntry entry, CancellationToken ct = default)
    {
        if (!Kinds.Contains(entry.Kind))
            throw Guard.Unprocessable($"Tipo audit non ammesso: {entry.Kind}.");
        if (!Outcomes.Contains(entry.Outcome))
            throw Guard.Unprocessable($"Esito audit non ammesso: {entry.Outcome}.");

        var detail = entry.Detail is null
            ? null
            : JsonSerializer.Serialize(entry.Detail, JsonOptions);
        if (detail is { Length: > DetailLimit })
            detail = detail[..DetailLimit];

        var row = new AuditEvent
        {
            OccurredAt = AuditChain.NormalizeTimestamp(DateTime.UtcNow),
            Kind = entry.Kind,
            ActorUserId = entry.ActorUserId,
            ActorUsername = entry.ActorUsername ?? "",
            ClientId = entry.ClientId,
            Action = entry.Action,
            TargetType = entry.TargetType,
            TargetId = entry.TargetId,
            ServerId = entry.ServerId,
            TargetHost = entry.TargetHost,
            TargetPort = entry.TargetPort,
            LocalPort = entry.LocalPort,
            Outcome = entry.Outcome,
            ErrorCode = entry.ErrorCode,
            DurationMs = entry.DurationMs,
            CorrelationId = entry.CorrelationId,
            DetailJson = detail
        };

        await ChainLock.WaitAsync(ct);
        try
        {
            row.PrevHash = await db.AuditEvents.AsNoTracking()
                                .Where(x => x.Hash != null)
                                .OrderByDescending(x => x.Id)
                                .Select(x => x.Hash)
                                .FirstOrDefaultAsync(ct)
                            ?? AuditChain.Genesis;
            row.Hash = AuditChain.Compute(row, row.PrevHash);
            db.AuditEvents.Add(row);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            ChainLock.Release();
        }
    }
}
