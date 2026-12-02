namespace InfraOrgIt.Api.Infrastructure.Persistence.Entities;

/// <summary>
/// One host resource sample read over SSH. ResolutionMinutes is 1 or 5 and
/// Bucket is the UTC minute (or 5-minute slot) the reading belongs to.
/// </summary>
public sealed class ServerMetricSample : EntityBase
{
    public int ServerId { get; set; }
    public Server? Server { get; set; }
    public DateTime CapturedAtUtc { get; set; }
    public int ResolutionMinutes { get; set; }
    public DateTime Bucket { get; set; }
    public double CpuPercent { get; set; }
    public int CpuCores { get; set; }
    public long MemoryTotalMb { get; set; }
    public long MemoryUsedMb { get; set; }
    public long SwapTotalMb { get; set; }
    public long SwapUsedMb { get; set; }
    public double DiskTotalGb { get; set; }
    public double DiskUsedGb { get; set; }
    public double Load1 { get; set; }
    public double Load5 { get; set; }
    public double Load15 { get; set; }
    public long UptimeSeconds { get; set; }
    public int ProcessCount { get; set; }
}
