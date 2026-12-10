using InfraOrgIt.Api.Features.Haproxy;

namespace InfraOrgIt.Api.Features.Mcp;

/// <summary>
/// Response shapes of the read tools. The property names and their order are
/// the ones the tools used to project anonymously: the serialised text is a
/// public contract for the MCP clients and the skill, so renaming or reordering
/// a property changes what every client reads.
/// </summary>
public sealed record ServersResponse(List<ServerRow> Items);

public sealed record ServerRow(
    int Id,
    string Name,
    string Hostname,
    string IpAddress,
    string? PublicIpAddress,
    string? OperatingSystem,
    string Environment);

public sealed record ServerActionsResponse(List<ServerActionRow> Items);

public sealed record ServerActionRow(
    int Id,
    string Label,
    int Order,
    bool RequiresConfirmation,
    bool RequiresSudo);

public sealed record ApplicationActionsResponse(
    int ApplicationId,
    string ApplicationName,
    List<ApplicationActionRow> Items);

public sealed record ApplicationActionRow(
    int Id,
    string Label,
    int Order,
    bool RequiresConfirmation,
    bool RequiresSudo,
    string? CommandTemplateName,
    bool RequiresCommand);

public sealed record ProvidersResponse(List<ProviderRow> Items);

public sealed record ProviderRow(
    int Id,
    string Name,
    List<ProviderEnvironmentRow> Environments);

public sealed record ProviderEnvironmentRow(
    int Id,
    int EnvironmentDefinitionId,
    string Name);

public sealed record ServerDetailResponse(
    int Id,
    string Name,
    string Hostname,
    string IpAddress,
    string? PublicIpAddress,
    int? CpuCores,
    int? MemoryGb,
    int? DiskGb,
    string? OperatingSystem,
    string? HaNode,
    string? ManagedBy,
    string Environment,
    List<ServerDeploymentRow> Deployments);

public sealed record ServerDeploymentRow(
    int Id,
    string Application,
    string Version,
    int ExposedPort,
    string? RunTime,
    string? ContainerName,
    int? HostPort,
    string? HaRole);

public sealed record ApplicationsResponse(List<ApplicationRow> Items);

public sealed record ApplicationRow(
    int Id,
    string Name,
    string Description,
    string BasePath,
    int ListeningOnPort,
    string Type,
    int VersionCount);

public sealed record ApplicationDetailResponse(
    int Id,
    string Name,
    string Description,
    string BasePath,
    int ListeningOnPort,
    string Type,
    List<ApplicationVersionRow> Versions,
    List<ApplicationDeploymentRow> Deployments);

public sealed record ApplicationVersionRow(
    int Id,
    string VersionNumber,
    DateTime CreatedAt);

public sealed record ApplicationDeploymentRow(
    int Id,
    int ServerId,
    string ServerName,
    string Version,
    int ExposedPort,
    int? HostPort,
    string? ContainerName);

public sealed record ProjectsResponse(List<ProjectRow> Items);

public sealed record ProjectRow(
    int Id,
    string Name,
    string? Description,
    int ApplicationCount);

public sealed record ProjectDetailResponse(
    int Id,
    string Name,
    string? Description,
    List<ProjectApplicationRow> Applications);

public sealed record ProjectApplicationRow(
    int Id,
    string Name,
    string Description,
    string BasePath,
    int ListeningOnPort,
    string Type,
    int VersionCount);

public sealed record DeploymentsResponse(List<DeploymentRow> Items);

public sealed record DeploymentRow(
    int Id,
    int ServerId,
    string ServerName,
    int ApplicationId,
    string Application,
    string Version,
    int ExposedPort,
    string? RunTime,
    string? ContainerImage,
    string? ContainerName,
    string? ComposeDirectory,
    int? HostPort,
    string? HaRole);

public sealed record ReachabilityTestsResponse(List<ReachabilityTestRow> Items);

public sealed record ReachabilityTestRow(
    int Id,
    int? ServerId,
    string? ServerName,
    string Hostname,
    int Port,
    string Description);

public sealed record ExecutionsResponse(List<ExecutionRow> Items);

public sealed record ExecutionRow(
    int Id,
    string Username,
    int ServerId,
    string ServerName,
    string Kind,
    string Label,
    int? ExitCode,
    string Output,
    DateTime StartedAt,
    DateTime? EndedAt);

public sealed record HaproxyInstancesResponse(List<HaproxyInstanceRow> Items);

public sealed record HaproxyInstanceRow(
    int Id,
    string Name,
    int ServerId,
    string ServerName,
    string Environment,
    string Transport,
    string ApiVersion,
    string? EffectiveApiVersion,
    string MonitoringChoice,
    string DiscoveryStatus,
    DateTime? LastRefreshAt,
    string? LastRefreshStatus,
    int Routes,
    int Servers,
    int Certificates);

public sealed record HaproxyRoutesResponse(List<HaproxyRouteRow> Items);

public sealed record HaproxyRouteRow(
    string Frontend,
    string Bind,
    string Mode,
    string Host,
    string Path,
    string Backend,
    bool IsDefault,
    string? RawCondition,
    int? ConfigurationVersion,
    DateTime CollectedAt);

public sealed record HaproxyServersResponse(List<HaproxyServerRow> Items);

public sealed record HaproxyServerRow(
    string Backend,
    string Server,
    string Address,
    string Status,
    string? CheckStatus,
    int? Weight,
    bool Configured,
    bool Runtime,
    string? Check,
    bool Backup,
    DateTime CollectedAt);

public sealed record HaproxyMetricsResponse(
    int InstanceId,
    int Minutes,
    HaproxyLiveSnapshot? Live,
    List<HaproxySeriesRow> Series);

public sealed record HaproxySeriesRow(
    DateTime Bucket,
    string Kind,
    string Proxy,
    string Server,
    string Status,
    string? CheckStatus,
    long Req,
    long H4xx,
    long H5xx,
    long Bin,
    long Bout,
    long Scur,
    long Qcur,
    long Rtime,
    long Ctime,
    long Ttime);

public sealed record HaproxyCertificatesResponse(List<HaproxyCertificateRow> Items);

public sealed record HaproxyCertificateRow(
    int InstanceId,
    string StorageName,
    string Path,
    string Domains,
    string Issuer,
    DateTime? NotBefore,
    DateTime? NotAfter,
    long Size,
    DateTime CollectedAt);
