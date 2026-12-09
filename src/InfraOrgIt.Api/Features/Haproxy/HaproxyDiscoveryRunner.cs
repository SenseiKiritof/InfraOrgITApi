using System.Collections.Concurrent;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.Infrastructure.Ssh;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// Discovers HAProxy over SSH and updates the candidate instance. Discovery is
/// read-only, never starts monitoring and never touches credentials.
/// </summary>
public sealed class HaproxyDiscoveryRunner(
    IServiceScopeFactory scopes,
    ILogger<HaproxyDiscoveryRunner> logger)
{
    private const int Concurrency = 4;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly ConcurrentDictionary<int, byte> running = new();
    private int runningAll;

    public async Task RunAllAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref runningAll, 1) == 1) return;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var ids = await db.Servers.AsNoTracking()
                .Where(x => x.CredentialId != null)
                .Where(x => !db.HaproxyInstances.Any(h =>
                    h.ServerId == x.Id && h.MonitoringChoice == "Disabled"))
                .OrderByDescending(x => db.ProxyConnections.Any(p =>
                    p.SourceServerId == x.Id))
                .ThenByDescending(x => db.ServerApplications.Any(a =>
                    a.ServerId == x.Id &&
                    a.ApplicationVersion!.Application!.Type == "HAProxy"))
                .ThenBy(x => x.Id)
                .Select(x => x.Id)
                .ToListAsync(ct);

            using var semaphore = new SemaphoreSlim(Concurrency);
            await Task.WhenAll(ids.Select(async id =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    await DiscoverServerAsync(id, ct);
                }
                finally
                {
                    semaphore.Release();
                }
            }));
        }
        finally
        {
            Interlocked.Exchange(ref runningAll, 0);
        }
    }

    public bool Start(int serverId)
    {
        if (!running.TryAdd(serverId, 0)) return false;
        _ = Task.Run(() => DiscoverClaimedAsync(serverId, CancellationToken.None));
        return true;
    }

    private async Task DiscoverServerAsync(int serverId, CancellationToken ct)
    {
        if (!running.TryAdd(serverId, 0)) return;
        await DiscoverClaimedAsync(serverId, ct);
    }

    private async Task DiscoverClaimedAsync(int serverId, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var server = await db.Servers
                .Include(x => x.Credential)
                .SingleOrDefaultAsync(x => x.Id == serverId, ct);
            if (server is null || server.CredentialId is null) return;

            var ssh = scope.ServiceProvider.GetRequiredService<ISshConnector>();
            await using var session = await ssh.ConnectAsync(server, ct);
            var result = await session.RunAsync(HaproxyDiscovery.Script, Timeout, ct);
            if (result.TimedOut)
            {
                logger.LogInformation(
                    "Scoperta HAProxy sul server {ServerId}: timeout", serverId);
                return;
            }

            var info = HaproxyDiscovery.Parse(result.Output);
            var endpoint = EndpointFor(server, info);
            var instances = await db.HaproxyInstances
                .Where(x => x.ServerId == serverId)
                .OrderBy(x => x.Id)
                .ToListAsync(ct);
            if (instances.Count == 0)
            {
                if (!info.HasHaproxy) return;
                instances.Add(new HaproxyInstance
                {
                    ServerId = server.Id,
                    Name = NameFor(server),
                    BaseUrl = endpoint.BaseUrl,
                    Transport = endpoint.Transport,
                    ApiHost = endpoint.ApiHost,
                    ApiPort = endpoint.ApiPort,
                    ApiVersion = endpoint.ApiVersion,
                    AllowSelfSigned = endpoint.AllowSelfSigned,
                    MonitoringChoice = "Undecided",
                    DiscoverySource = "Auto",
                    DiscoveryStatus = "Found"
                });
                db.HaproxyInstances.Add(instances[0]);
            }

            // Deduplicate by (ServerId, BaseUrl); an admin-edited URL is never
            // rewritten, so a server with a different stored endpoint keeps it.
            var instance = instances.FirstOrDefault(x => x.BaseUrl == endpoint.BaseUrl)
                           ?? instances[0];

            if (!KeepsDiscoveryStatus(instance.DiscoveryStatus))
                instance.DiscoveryStatus = info.HasHaproxy
                    ? info.ApiPort is not null ? "Found" : "Inactive"
                    : "Inactive";
            instance.LastSeenAt = DateTime.UtcNow;
            instance.DetectedVersion = info.Version ?? instance.DetectedVersion;
            instance.DetectedConfigPath = info.ConfigPath ?? instance.DetectedConfigPath;
            if (instance.ServerApplicationId is null)
                instance.ServerApplicationId = await db.ServerApplications
                    .Where(x => x.ServerId == server.Id &&
                                x.ApplicationVersion!.Application!.Type == "HAProxy")
                    .Select(x => (int?)x.Id)
                    .FirstOrDefaultAsync(ct);

            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // host shutting down
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Scoperta HAProxy non riuscita sul server {ServerId}",
                serverId);
        }
        finally
        {
            running.TryRemove(serverId, out _);
        }
    }

    /// <summary>
    /// A working connection (Ready) or a pending credential (CredentialsRequired)
    /// must not be downgraded by a read-only discovery pass.
    /// </summary>
    public static bool KeepsDiscoveryStatus(string status) =>
        status is "Ready" or "CredentialsRequired";

    private static string NameFor(Server server)
    {
        var raw = $"haproxy-{server.Name}".Trim();
        return raw.Length <= 64 ? raw : raw[..64];
    }

    private sealed record DiscoveryEndpoint(
        string BaseUrl,
        string Transport,
        string ApiHost,
        int ApiPort,
        string ApiVersion,
        bool AllowSelfSigned);

    /// <summary>
    /// Defaults the endpoint from the local API probe: https when the probe
    /// answered on TLS, Direct when the port is bound on a non-loopback
    /// interface, SshForward on loopback otherwise.
    /// </summary>
    private static DiscoveryEndpoint EndpointFor(
        Server server, HaproxyDiscoveryInfo info)
    {
        var version = info.ApiVersion ?? "auto";
        if (info.ApiPort is not int port)
            return new DiscoveryEndpoint(
                "", "SshForward", "127.0.0.1", 5555, version, false);
        var scheme = info.ApiScheme ?? "http";
        var host = string.IsNullOrWhiteSpace(server.IpAddress)
            ? server.Hostname
            : server.IpAddress;
        if (info.ApiExposed && scheme == "https" &&
            !string.IsNullOrWhiteSpace(host))
            return new DiscoveryEndpoint(
                $"https://{host}:{port}", "Direct", host, port, version, false);
        return new DiscoveryEndpoint(
            $"{scheme}://127.0.0.1:{port}", "SshForward", "127.0.0.1", port,
            version, scheme == "https");
    }
}
