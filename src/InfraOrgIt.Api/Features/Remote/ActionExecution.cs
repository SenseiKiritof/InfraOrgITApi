using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Ssh;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Remote;

/// <summary>
/// Executes an action already authorized and rendered by a runner. Shared by
/// <see cref="ApplicationActionRunner"/> and <see cref="ServerActionRunner"/>:
/// the SSH call, audit completion and redaction are identical.
/// </summary>
internal static class ActionExecution
{
    public static async Task<CommandResultDto> RunAsync(
        ISshConnector ssh,
        ServerCredentialResolver credentials,
        IOptions<ServerAccessOptions> options,
        InfraOrgItDbContext db,
        ApplicationActionRunner.PreparedAction prepared,
        CancellationToken ct)
    {
        string? sudoPassword = null;
        if (prepared.RequiresSudo)
        {
            var credential = prepared.Server.Credential
                ?? throw Guard.Unprocessable(
                    "Serve una credenziale SSH per eseguire l'azione con sudo.");
            sudoPassword = credentials.ResolveSudo(credential);
        }
        try
        {
            await using var session = await ssh.ConnectAsync(prepared.Server, ct);
            await db.SaveChangesAsync(ct);

            var timeout = TimeSpan.FromMinutes(options.Value.CommandTimeoutMinutes);
            var result = prepared.RequiresSudo
                ? await session.RunSudoAsync(
                    prepared.Script,
                    sudoPassword,
                    timeout,
                    ct)
                : await session.RunAsync(prepared.Script, timeout, ct);

            CommandAudit.Complete(
                prepared.Execution,
                result,
                options.Value,
                prepared.CustomValues);
            await db.SaveChangesAsync(ct);
            return new CommandResultDto(
                result.ExitCode, result.Output, result.TimedOut);
        }
        catch (Exception exception)
        {
            CommandAudit.Complete(
                prepared.Execution,
                new SshCommandResult(null, exception.Message),
                options.Value,
                prepared.CustomValues);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }
}
