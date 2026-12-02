using InfraOrgIt.Api.Features.Monitoring;

namespace InfraOrgIt.UnitTests;

public sealed class HostMetricsProbeTests
{
    private const string Sample = """
        ###CORES
        4
        ###CPU1
        cpu  100 0 100 700 100 0 0 0 0 0
        ###CPU2
        cpu  400 0 300 1100 200 0 0 0 0 0
        ###MEM
        MemTotal:        8192000 kB
        MemFree:          500000 kB
        MemAvailable:    4096000 kB
        Buffers:          100000 kB
        Cached:          1000000 kB
        SwapTotal:       2048000 kB
        SwapFree:        1024000 kB
        ###LOAD
        0.50 0.40 0.30 1/234 5678
        ###UPTIME
        123456.78 234567.89
        ###DISK
        Filesystem     1024-blocks    Used Available Capacity Mounted on
        /dev/sda1          1048576  524288    524288      50% /
        tmpfs               100000       0    100000       0% /run
        /dev/sdb1          2097152 1048576   1048576      50% /data
        /dev/sda1          1048576  524288    524288      50% /var/lib/docker
        /dev/sdc1          1048576  262144    786432      25% /proc
        ###PROC
             123
        """;

    [Fact]
    public void Parses_a_complete_probe_output()
    {
        Assert.True(HostMetricsProbe.TryParse(Sample, out var reading));

        Assert.Equal(50d, reading.CpuPercent, 3);
        Assert.Equal(4, reading.CpuCores);
        Assert.Equal(8000, reading.MemoryTotalMb);
        Assert.Equal(4000, reading.MemoryUsedMb);
        Assert.Equal(2000, reading.SwapTotalMb);
        Assert.Equal(1000, reading.SwapUsedMb);
        Assert.Equal(3d, reading.DiskTotalGb, 3);
        Assert.Equal(1.5d, reading.DiskUsedGb, 3);
        Assert.Equal(0.5d, reading.Load1, 3);
        Assert.Equal(0.4d, reading.Load5, 3);
        Assert.Equal(0.3d, reading.Load15, 3);
        Assert.Equal(123456, reading.UptimeSeconds);
        Assert.Equal(123, reading.ProcessCount);
    }

    [Fact]
    public void Memory_used_falls_back_to_free_buffers_and_cached()
    {
        const string output = """
            ###CORES
            2
            ###CPU1
            cpu  0 0 0 100 0 0 0 0 0 0
            ###CPU2
            cpu  0 0 0 200 0 0 0 0 0 0
            ###MEM
            MemTotal:        4096000 kB
            MemFree:          512000 kB
            Buffers:          102400 kB
            Cached:          1433600 kB
            SwapTotal:             0 kB
            SwapFree:              0 kB
            ###LOAD
            0.10 0.20 0.30 1/10 100
            ###UPTIME
            10.00 20.00
            ###DISK
            Filesystem     1024-blocks    Used Available Capacity Mounted on
            ###PROC
            5
            """;

        Assert.True(HostMetricsProbe.TryParse(output, out var reading));

        Assert.Equal(4000, reading.MemoryTotalMb);
        Assert.Equal(2000, reading.MemoryUsedMb);
        Assert.Equal(0, reading.SwapTotalMb);
        Assert.Equal(0, reading.SwapUsedMb);
        Assert.Equal(0d, reading.DiskTotalGb);
        Assert.Equal(0d, reading.CpuPercent, 3);
    }

    [Fact]
    public void Rejects_output_without_markers()
    {
        Assert.False(HostMetricsProbe.TryParse("uptime 1 2", out _));
        Assert.False(HostMetricsProbe.TryParse("", out _));
    }

    [Fact]
    public void Evaluate_flags_critical_cpu()
    {
        var assessment = HostMetricsProbe.Evaluate(
            Reading(cpu: 95, cores: 4, memUsed: 1000, memTotal: 8000), new());

        Assert.Equal("Critical", assessment.Status);
        Assert.Equal(["cpu"], assessment.Issues);
    }

    [Fact]
    public void Evaluate_flags_warning_memory()
    {
        var assessment = HostMetricsProbe.Evaluate(
            Reading(cpu: 10, cores: 4, memUsed: 7200, memTotal: 8000), new());

        Assert.Equal("Warning", assessment.Status);
        Assert.Equal(["memory"], assessment.Issues);
    }

    [Fact]
    public void Evaluate_uses_load_per_core()
    {
        var warning = HostMetricsProbe.Evaluate(
            Reading(cpu: 10, cores: 4, memUsed: 1000, memTotal: 8000, load1: 6),
            new());
        Assert.Equal("Warning", warning.Status);
        Assert.Equal(["load"], warning.Issues);

        var critical = HostMetricsProbe.Evaluate(
            Reading(cpu: 10, cores: 4, memUsed: 1000, memTotal: 8000, load1: 9),
            new());
        Assert.Equal("Critical", critical.Status);
        Assert.Equal(["load"], critical.Issues);
    }

    [Fact]
    public void Evaluate_is_ok_when_every_metric_is_below_warning()
    {
        var assessment = HostMetricsProbe.Evaluate(
            Reading(cpu: 10, cores: 4, memUsed: 2000, memTotal: 8000,
                swapUsed: 0, swapTotal: 0, diskUsed: 10, diskTotal: 100, load1: 0.5),
            new());

        Assert.Equal("Ok", assessment.Status);
        Assert.Empty(assessment.Issues);
    }

    private static HostMetricReading Reading(
        double cpu,
        int cores,
        long memUsed,
        long memTotal,
        long swapUsed = 0,
        long swapTotal = 0,
        double diskUsed = 0,
        double diskTotal = 0,
        double load1 = 0) =>
        new(cpu, cores, memTotal, memUsed, swapTotal, swapUsed,
            diskTotal, diskUsed, load1, load1, load1, 100, 10);
}
