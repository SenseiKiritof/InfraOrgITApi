namespace InfraOrgIt.Api.Features.Monitoring;

public sealed class HostMonitoringOptions
{
    public const string SectionName = "Monitoring";

    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 60;
    public int Concurrency { get; set; } = 4;
    public int RawRetentionDays { get; set; } = 7;
    public int RetentionDays { get; set; } = 90;
    public double CpuWarningPercent { get; set; } = 80;
    public double CpuCriticalPercent { get; set; } = 90;
    public double MemoryWarningPercent { get; set; } = 85;
    public double MemoryCriticalPercent { get; set; } = 95;
    public double SwapWarningPercent { get; set; } = 50;
    public double SwapCriticalPercent { get; set; } = 80;
    public double DiskWarningPercent { get; set; } = 85;
    public double DiskCriticalPercent { get; set; } = 95;
    public double LoadWarningPerCore { get; set; } = 1.0;
    public double LoadCriticalPerCore { get; set; } = 2.0;
}
