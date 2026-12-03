using InfraOrgIt.Api.BuildingBlocks.Pagination;
using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Monitoring;

public static class MonitoringEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/monitoring").RequireAuthorization();

        group.MapGet("/overview", OverviewAsync);
        group.MapGet("/series", SeriesAsync);
    }

    private static async Task<IResult> OverviewAsync(
        InfraOrgItDbContext db,
        HostMetricsCache cache,
        IOptions<HostMonitoringOptions> options,
        CancellationToken ct)
    {
        var servers = await db.Servers.AsNoTracking()
            .Where(x => x.CredentialId != null)
            .Include(x => x.ProviderEnvironment).ThenInclude(x => x!.Provider)
            .Include(x => x.ProviderEnvironment)
                .ThenInclude(x => x!.EnvironmentDefinition)
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .ToListAsync(ct);

        var items = new List<MonitoringServerDto>(servers.Count);
        long cores = 0;
        double coresUsed = 0;
        long memoryTotal = 0;
        long memoryUsed = 0;
        long swapTotal = 0;
        long swapUsed = 0;
        double diskTotal = 0;
        double diskUsed = 0;
        int online = 0;
        int warning = 0;
        int critical = 0;
        int offline = 0;
        int unknown = 0;
        DateTime? capturedAt = null;

        foreach (var server in servers)
        {
            var snapshot = cache.Get(server.Id);
            var status = snapshot?.Status ?? "Unknown";
            switch (status)
            {
                case "Warning": warning++; break;
                case "Critical": critical++; break;
                case "Offline": offline++; break;
                case "Unknown": unknown++; break;
            }
            if (snapshot is not null &&
                (capturedAt is null || snapshot.CapturedAtUtc > capturedAt))
                capturedAt = snapshot.CapturedAtUtc;

            var reading = snapshot?.Reading;
            if (reading is not null)
            {
                online++;
                cores += reading.CpuCores;
                coresUsed += reading.CpuPercent / 100d * reading.CpuCores;
                memoryTotal += reading.MemoryTotalMb;
                memoryUsed += reading.MemoryUsedMb;
                swapTotal += reading.SwapTotalMb;
                swapUsed += reading.SwapUsedMb;
                diskTotal += reading.DiskTotalGb;
                diskUsed += reading.DiskUsedGb;
            }

            items.Add(new MonitoringServerDto(
                server.Id,
                server.Name,
                server.IpAddress,
                server.ProviderEnvironment?.Label ?? "",
                status,
                snapshot?.Issues ?? [],
                Round(reading?.CpuPercent),
                reading?.CpuCores,
                reading?.MemoryUsedMb,
                reading?.MemoryTotalMb,
                Percent(reading?.MemoryUsedMb, reading?.MemoryTotalMb),
                reading?.SwapUsedMb,
                reading?.SwapTotalMb,
                Percent(reading?.SwapUsedMb, reading?.SwapTotalMb),
                Round(reading?.DiskUsedGb),
                Round(reading?.DiskTotalGb),
                Percent(reading?.DiskUsedGb, reading?.DiskTotalGb),
                Round(reading?.Load1),
                Round(reading?.Load5),
                Round(reading?.Load15),
                reading?.UptimeSeconds,
                reading?.ProcessCount,
                snapshot is null
                    ? null
                    : DateTime.SpecifyKind(snapshot.CapturedAtUtc, DateTimeKind.Utc),
                snapshot?.Error));
        }

        var thresholds = options.Value;
        return Results.Ok(new MonitoringOverviewDto(
            capturedAt is null
                ? null
                : DateTime.SpecifyKind(capturedAt.Value, DateTimeKind.Utc),
            new MonitoringThresholdsDto(
                thresholds.CpuWarningPercent,
                thresholds.CpuCriticalPercent,
                thresholds.MemoryWarningPercent,
                thresholds.MemoryCriticalPercent,
                thresholds.SwapWarningPercent,
                thresholds.SwapCriticalPercent,
                thresholds.DiskWarningPercent,
                thresholds.DiskCriticalPercent,
                thresholds.LoadWarningPerCore,
                thresholds.LoadCriticalPerCore),
            new MonitoringTotalsDto(
                (int)cores,
                Math.Round(coresUsed, 1),
                cores > 0 ? Math.Round(100d * coresUsed / cores, 1) : 0,
                memoryTotal,
                memoryUsed,
                memoryTotal > 0 ? Math.Round(100d * memoryUsed / memoryTotal, 1) : 0,
                swapTotal,
                swapUsed,
                swapTotal > 0 ? Math.Round(100d * swapUsed / swapTotal, 1) : 0,
                Math.Round(diskTotal, 1),
                Math.Round(diskUsed, 1),
                diskTotal > 0 ? Math.Round(100d * diskUsed / diskTotal, 1) : 0,
                servers.Count,
                online,
                warning,
                critical,
                offline,
                unknown),
            items));
    }

    private static async Task<IResult> SeriesAsync(
        HttpContext http,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var minutes = Math.Clamp(
            PageRequest.IntQuery(http, "minutes") ?? 60, 5, 129_600);
        var resolution = minutes > 10_080 ? 5 : 1;
        var since = DateTime.UtcNow.AddMinutes(-minutes);

        var rows = await db.ServerMetricSamples.AsNoTracking()
            .Where(x => x.ResolutionMinutes == resolution && x.Bucket >= since)
            .GroupBy(x => x.Bucket)
            .Select(g => new
            {
                Bucket = g.Key,
                Cores = g.Sum(x => x.CpuCores),
                CpuWeighted = g.Sum(x => x.CpuPercent * x.CpuCores),
                MemoryUsedMb = g.Sum(x => x.MemoryUsedMb),
                MemoryTotalMb = g.Sum(x => x.MemoryTotalMb),
                DiskUsedGb = g.Sum(x => x.DiskUsedGb),
                DiskTotalGb = g.Sum(x => x.DiskTotalGb),
                Servers = g.Count()
            })
            .OrderBy(x => x.Bucket)
            .ToListAsync(ct);

        var points = rows.Select(row => new MonitoringPointDto(
            DateTime.SpecifyKind(row.Bucket, DateTimeKind.Utc),
            row.Cores > 0 ? Math.Round(row.CpuWeighted / row.Cores, 1) : 0,
            row.MemoryUsedMb,
            row.MemoryTotalMb,
            row.MemoryTotalMb > 0
                ? Math.Round(100d * row.MemoryUsedMb / row.MemoryTotalMb, 1)
                : 0,
            Math.Round(row.DiskUsedGb, 1),
            Math.Round(row.DiskTotalGb, 1),
            row.DiskTotalGb > 0
                ? Math.Round(100d * row.DiskUsedGb / row.DiskTotalGb, 1)
                : 0,
            row.Servers)).ToList();

        return Results.Ok(new MonitoringSeriesDto(resolution, points));
    }

    private static double? Round(double? value) =>
        value is null ? null : Math.Round(value.Value, 1);

    private static double? Percent(long? used, long? total) =>
        used is null || total is null || total <= 0
            ? null
            : Math.Round(100d * used.Value / total.Value, 1);

    private static double? Percent(double? used, double? total) =>
        used is null || total is null || total <= 0
            ? null
            : Math.Round(100d * used.Value / total.Value, 1);
}

public sealed record MonitoringOverviewDto(
    DateTime? CapturedAtUtc,
    MonitoringThresholdsDto Thresholds,
    MonitoringTotalsDto Totals,
    IReadOnlyList<MonitoringServerDto> Servers);

public sealed record MonitoringThresholdsDto(
    double CpuWarningPercent,
    double CpuCriticalPercent,
    double MemoryWarningPercent,
    double MemoryCriticalPercent,
    double SwapWarningPercent,
    double SwapCriticalPercent,
    double DiskWarningPercent,
    double DiskCriticalPercent,
    double LoadWarningPerCore,
    double LoadCriticalPerCore);

public sealed record MonitoringTotalsDto(
    int CpuCores,
    double CpuCoresUsed,
    double CpuPercent,
    long MemoryTotalMb,
    long MemoryUsedMb,
    double MemoryPercent,
    long SwapTotalMb,
    long SwapUsedMb,
    double SwapPercent,
    double DiskTotalGb,
    double DiskUsedGb,
    double DiskPercent,
    int Servers,
    int Online,
    int Warning,
    int Critical,
    int Offline,
    int Unknown);

public sealed record MonitoringServerDto(
    int Id,
    string Name,
    string IpAddress,
    string Environment,
    string Status,
    IReadOnlyList<string> Issues,
    double? CpuPercent,
    int? CpuCores,
    long? MemoryUsedMb,
    long? MemoryTotalMb,
    double? MemoryPercent,
    long? SwapUsedMb,
    long? SwapTotalMb,
    double? SwapPercent,
    double? DiskUsedGb,
    double? DiskTotalGb,
    double? DiskPercent,
    double? Load1,
    double? Load5,
    double? Load15,
    long? UptimeSeconds,
    int? ProcessCount,
    DateTime? CapturedAtUtc,
    string? Error);

public sealed record MonitoringSeriesDto(
    int ResolutionMinutes,
    IReadOnlyList<MonitoringPointDto> Points);

public sealed record MonitoringPointDto(
    DateTime Bucket,
    double CpuPercent,
    long MemoryUsedMb,
    long MemoryTotalMb,
    double MemoryPercent,
    double DiskUsedGb,
    double DiskTotalGb,
    double DiskPercent,
    int Servers);
