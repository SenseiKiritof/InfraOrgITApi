namespace InfraOrgIt.Api.Features.Topology;

public sealed record TopologyDto(
    List<TopologyProviderDto> Providers,
    List<TopologyProxyConnectionDto> ProxyConnections,
    List<TopologyVirtualHostDto> VirtualHosts,
    List<TopologyDependencyDto> Dependencies,
    // Archi derivati dai soli binding Confirmed: mai persistiti nel diagramma.
    List<TopologyHaproxyEdgeDto> HaproxyEdges);

public sealed record TopologyProviderDto(
    int Id,
    string Name,
    List<TopologyEnvironmentDto> Environments,
    List<TopologyProjectDto> Projects);

public sealed record TopologyEnvironmentDto(
    int Id,
    int EnvironmentId,
    string EnvironmentName,
    List<TopologyServerDto> Servers,
    List<TopologyProjectDto> Projects);

public sealed record TopologyServerDto(
    int Id,
    string Name,
    string IpAddress,
    string Hostname,
    List<TopologyApplicationDto> Applications,
    List<TopologyProjectDto> Projects);

public sealed record TopologyApplicationDto(
    int Id,
    int ApplicationVersionId,
    string ApplicationName,
    string VersionNumber,
    string Type,
    string? Runtime,
    int ExposedPort,
    List<TopologyProjectDto> Projects);

public sealed record TopologyProjectDto(int Id, string Name);

public sealed record TopologyProxyConnectionDto(
    int Id,
    int SourceServerId,
    int TargetServerId,
    string Direction,
    List<TopologyProjectDto> Projects,
    List<TopologyProxyRouteDto> Routes);

public sealed record TopologyProxyRouteDto(
    int Id,
    string Route,
    string? MappedTo,
    int? TargetServerApplicationId,
    string? VirtualHost,
    int? ListenPort);

public sealed record TopologyVirtualHostDto(
    int EnvironmentId,
    string Host,
    List<int> EntryServerIds);

public sealed record TopologyDependencyDto(
    int Id,
    int SourceServerApplicationId,
    string Url,
    string? Description,
    string? Host,
    int? HostEnvironmentId,
    int? TargetServerApplicationId,
    List<int> ProxyRouteIds);

/// <summary>
/// Edge derived from a confirmed HAProxy route binding. The diagram draws it
/// from the instance server (or its deployment) to the target the linked
/// ProxyConnection already has; it is never persisted.
/// </summary>
public sealed record TopologyHaproxyEdgeDto(
    int BindingId,
    int SourceServerId,
    int? SourceServerApplicationId,
    int ProxyRouteId,
    int ProxyConnectionId,
    string Host,
    string Route);

public sealed record TopologyFilter(int? ProviderId, int? EnvironmentId, int? ProjectId);

public sealed record DeletePreviewDto(
    int Environments,
    List<string> Servers,
    List<string> Applications,
    int ProxyConnections,
    int ProxyRoutes,
    int RoutesLosingTarget,
    int GroupRoles);

public enum DiagramNodeType
{
    Provider,
    ProviderEnvironment,
    Server,
    ServerApplication,
    VirtualHost
}

public enum DiagramScopeType
{
    Provider,
    ProviderEnvironment,
    Project
}
