using InfraOrgIt.Api.Infrastructure.Persistence.Entities;

namespace InfraOrgIt.Api.Features.Topology;

/// <summary>
/// Resolves the URLs called by deployed applications against the proxy routes
/// and servers already loaded for a topology. It works only on in-scope data:
/// servers with their applications, connections with their routes.
/// </summary>
public static class DependencyResolver
{
    private const int MaxHops = 5;

    public static (List<TopologyVirtualHostDto> VirtualHosts, List<TopologyDependencyDto> Dependencies) Resolve(
        IReadOnlyCollection<Server> servers,
        IReadOnlyCollection<ProxyConnection> connections,
        IReadOnlyCollection<ServerApplicationDependency> dependencies)
    {
        var environmentByServer = servers.ToDictionary(x => x.Id, x => x.ProviderEnvironmentId);
        var serverByApplication = servers
            .SelectMany(s => s.ServerApplications.Select(a => (ApplicationId: a.Id, Server: s)))
            .ToDictionary(x => x.ApplicationId, x => x.Server);
        var connectionById = connections.ToDictionary(x => x.Id);

        // Entry routes: the proxy that receives the host first, i.e. whose source
        // server is not the target of another connection serving the same host.
        var entriesByHost = connections
            .SelectMany(c => c.Routes
                .Where(r => !string.IsNullOrWhiteSpace(r.VirtualHost))
                .Select(r => (Host: HostOf(r)!, Route: r, Connection: c)))
            .GroupBy(x => x.Host)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var targets = g.Select(x => x.Connection.TargetServerId).ToHashSet();
                    return g.Where(x => !targets.Contains(x.Connection.SourceServerId))
                        .Select(x => (x.Route, x.Connection))
                        .ToList();
                });

        var virtualHosts = new Dictionary<(int EnvironmentId, string Host), SortedSet<int>>();
        foreach (var (host, entries) in entriesByHost)
        {
            foreach (var (_, connection) in entries)
            {
                if (!environmentByServer.TryGetValue(connection.SourceServerId, out var environmentId))
                    continue;
                if (!virtualHosts.TryGetValue((environmentId, host), out var entryServers))
                    virtualHosts[(environmentId, host)] = entryServers = [];
                entryServers.Add(connection.SourceServerId);
            }
        }

        var resolved = new List<TopologyDependencyDto>();
        foreach (var dependency in dependencies.OrderBy(x => x.Id))
        {
            if (!serverByApplication.TryGetValue(dependency.SourceServerApplicationId, out var sourceServer))
                continue;

            if (!Uri.TryCreate(dependency.Url, UriKind.Absolute, out var uri))
            {
                resolved.Add(new TopologyDependencyDto(
                    dependency.Id, dependency.SourceServerApplicationId, dependency.Url,
                    dependency.Description, null, null, null, []));
                continue;
            }

            var host = uri.IdnHost.ToLowerInvariant();
            var target =
                ResolveVirtualHost(host, uri.Port, uri.AbsolutePath, entriesByHost, connectionById, environmentByServer) ??
                ResolveServer(host, uri.Port, servers);
            if (target is null)
            {
                target = new Target(host, sourceServer.ProviderEnvironmentId, null, []);
                virtualHosts.TryAdd((sourceServer.ProviderEnvironmentId, host), []);
            }

            resolved.Add(new TopologyDependencyDto(
                dependency.Id,
                dependency.SourceServerApplicationId,
                dependency.Url,
                dependency.Description,
                target.Host,
                target.HostEnvironmentId,
                target.TargetServerApplicationId,
                target.ProxyRouteIds));
        }

        return (
            virtualHosts
                .OrderBy(x => x.Key.EnvironmentId)
                .ThenBy(x => x.Key.Host, StringComparer.Ordinal)
                .Select(x => new TopologyVirtualHostDto(x.Key.EnvironmentId, x.Key.Host, x.Value.ToList()))
                .ToList(),
            resolved);
    }

    // shortcut: the MappedTo rewrite is ignored while following routes, so a chain
    // whose next hop matches only the rewritten path is not followed; apply the
    // rewrite here if proxies start renaming path prefixes between hops.
    private static Target? ResolveVirtualHost(
        string host,
        int port,
        string path,
        Dictionary<string, List<(ProxyRoute Route, ProxyConnection Connection)>> entriesByHost,
        Dictionary<int, ProxyConnection> connectionById,
        Dictionary<int, int> environmentByServer)
    {
        if (!entriesByHost.TryGetValue(host, out var entries))
            return null;
        var candidates = entries
            .Where(x => x.Route.ListenPort is null || x.Route.ListenPort == port)
            .ToList();
        if (candidates.Count == 0)
            return null;

        var first = LongestPrefix(candidates.Select(x => x.Route), path);
        if (first is null)
        {
            var entryServerId = candidates.Min(x => x.Connection.SourceServerId);
            return new Target(host, environmentByServer.GetValueOrDefault(entryServerId), null, []);
        }

        var entryConnection = candidates.First(x => x.Route.Id == first.Id).Connection;
        var routeIds = new List<int> { first.Id };
        int? targetApplicationId = null;
        var current = first;
        while (true)
        {
            if (current.TargetServerApplicationId is int applicationId)
            {
                targetApplicationId = applicationId;
                break;
            }
            if (routeIds.Count >= MaxHops ||
                current.TargetProxyConnectionId is not int nextId ||
                !connectionById.TryGetValue(nextId, out var next))
                break;

            var nextRoute = LongestPrefix(next.Routes.Where(r => HostOf(r) == host), path);
            if (nextRoute is null)
                break;
            routeIds.Add(nextRoute.Id);
            current = nextRoute;
        }

        return new Target(
            host,
            environmentByServer.GetValueOrDefault(entryConnection.SourceServerId),
            targetApplicationId,
            routeIds);
    }

    private static Target? ResolveServer(string host, int port, IReadOnlyCollection<Server> servers)
    {
        foreach (var server in servers
                     .Where(s => string.Equals(s.IpAddress, host, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(s.Hostname, host, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(s => s.Id))
        {
            var application =
                server.ServerApplications.Where(a => a.HostPort == port).MinBy(a => a.Id) ??
                server.ServerApplications.Where(a => a.ExposedPort == port).MinBy(a => a.Id);
            if (application is not null)
                return new Target(null, null, application.Id, []);
        }
        return null;
    }

    private static ProxyRoute? LongestPrefix(IEnumerable<ProxyRoute> routes, string path) =>
        routes
            .Select(r => (Route: r, Prefix: NormalizePrefix(r.Route)))
            .Where(x => x.Prefix.Length == 0 ||
                        path == x.Prefix ||
                        path.StartsWith(x.Prefix + "/", StringComparison.Ordinal))
            .OrderByDescending(x => x.Prefix.Length)
            .ThenBy(x => x.Route.Id)
            .Select(x => x.Route)
            .FirstOrDefault();

    // "/" and "" become the empty prefix, which matches every path.
    private static string NormalizePrefix(string route)
    {
        var prefix = route.Trim().TrimEnd('/');
        return prefix.Length == 0 || prefix[0] == '/' ? prefix : "/" + prefix;
    }

    private static string? HostOf(ProxyRoute route) =>
        string.IsNullOrWhiteSpace(route.VirtualHost) ? null : route.VirtualHost.Trim().ToLowerInvariant();

    private sealed record Target(
        string? Host,
        int? HostEnvironmentId,
        int? TargetServerApplicationId,
        List<int> ProxyRouteIds);
}
