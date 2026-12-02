using System.Globalization;

namespace InfraOrgIt.Api.Features.Monitoring;

public sealed record HostMetricReading(
    double CpuPercent,
    int CpuCores,
    long MemoryTotalMb,
    long MemoryUsedMb,
    long SwapTotalMb,
    long SwapUsedMb,
    double DiskTotalGb,
    double DiskUsedGb,
    double Load1,
    double Load5,
    double Load15,
    long UptimeSeconds,
    int ProcessCount);

public sealed record HostMetricAssessment(
    string Status,
    IReadOnlyList<string> Issues);

/// <summary>
/// Read-only host probe. Everything comes from /proc and df; the script never
/// writes, never escalates and never touches application state.
/// </summary>
public static class HostMetricsProbe
{
    public const string Script =
        "echo '###CORES'; "
        + "(nproc 2>/dev/null || getconf _NPROCESSORS_ONLN 2>/dev/null || echo 1); "
        + "echo '###CPU1'; head -n 1 /proc/stat; "
        + "sleep 1; "
        + "echo '###CPU2'; head -n 1 /proc/stat; "
        + "echo '###MEM'; cat /proc/meminfo; "
        + "echo '###LOAD'; cat /proc/loadavg; "
        + "echo '###UPTIME'; cat /proc/uptime; "
        + "echo '###DISK'; "
        + "(df -P -k -x tmpfs -x devtmpfs -x overlay -x squashfs -x efivarfs 2>/dev/null "
        + "|| df -P -k); "
        + "echo '###PROC'; ps -e 2>/dev/null | tail -n +2 | wc -l";

    private static readonly HashSet<string> PseudoFileSystems = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "tmpfs", "devtmpfs", "overlay", "squashfs", "efivarfs", "none", "shm", "udev"
    };

    private static readonly HashSet<string> PseudoMounts = new(StringComparer.Ordinal)
    {
        "/proc", "/sys", "/dev"
    };

    public static bool TryParse(string output, out HostMetricReading reading)
    {
        reading = null!;
        if (string.IsNullOrWhiteSpace(output)) return false;

        var sections = SplitSections(output);
        if (!sections.TryGetValue("CORES", out var coresText) ||
            !sections.TryGetValue("CPU1", out var cpu1) ||
            !sections.TryGetValue("CPU2", out var cpu2) ||
            !sections.TryGetValue("MEM", out var mem) ||
            !sections.TryGetValue("LOAD", out var load) ||
            !sections.TryGetValue("UPTIME", out var uptime))
            return false;

        var cores = ParseInt(FirstLine(coresText));
        if (cores is null or <= 0) return false;

        if (!TryParseCpu(cpu1, cpu2, out var cpuPercent)) return false;
        if (!TryParseMemory(mem, out var memoryTotal, out var memoryUsed,
                out var swapTotal, out var swapUsed)) return false;
        if (!TryParseLoad(load, out var load1, out var load5, out var load15))
            return false;
        if (!TryParseUptime(uptime, out var uptimeSeconds)) return false;

        var diskTotal = 0d;
        var diskUsed = 0d;
        if (sections.TryGetValue("DISK", out var disk))
            TryParseDisk(disk, out diskTotal, out diskUsed);

        var processCount = 0;
        if (sections.TryGetValue("PROC", out var proc))
            processCount = ParseInt(LastToken(proc)) ?? 0;

        reading = new HostMetricReading(
            Math.Clamp(cpuPercent, 0, 100),
            cores.Value,
            memoryTotal,
            memoryUsed,
            swapTotal,
            swapUsed,
            diskTotal,
            diskUsed,
            load1,
            load5,
            load15,
            uptimeSeconds,
            Math.Max(0, processCount));
        return true;
    }

    public static HostMetricAssessment Evaluate(
        HostMetricReading reading, HostMonitoringOptions options)
    {
        var issues = new List<string>();
        var critical = false;

        Check("cpu", reading.CpuPercent,
            options.CpuWarningPercent, options.CpuCriticalPercent);

        var memoryPercent = Percent(reading.MemoryUsedMb, reading.MemoryTotalMb);
        Check("memory", memoryPercent,
            options.MemoryWarningPercent, options.MemoryCriticalPercent);

        if (reading.SwapTotalMb > 0)
        {
            var swapPercent = Percent(reading.SwapUsedMb, reading.SwapTotalMb);
            Check("swap", swapPercent,
                options.SwapWarningPercent, options.SwapCriticalPercent);
        }

        if (reading.DiskTotalGb > 0)
        {
            var diskPercent = Percent(reading.DiskUsedGb, reading.DiskTotalGb);
            Check("disk", diskPercent,
                options.DiskWarningPercent, options.DiskCriticalPercent);
        }

        var perCore = reading.Load1 / Math.Max(reading.CpuCores, 1);
        Check("load", perCore, options.LoadWarningPerCore, options.LoadCriticalPerCore);

        var status = critical ? "Critical" : issues.Count > 0 ? "Warning" : "Ok";
        return new HostMetricAssessment(status, issues);

        void Check(string code, double value, double warning, double criticalValue)
        {
            if (value >= criticalValue)
            {
                critical = true;
                issues.Add(code);
            }
            else if (value >= warning)
            {
                issues.Add(code);
            }
        }
    }

    private static double Percent(long used, long total) =>
        total <= 0 ? 0 : 100d * used / total;

    private static double Percent(double used, double total) =>
        total <= 0 ? 0 : 100d * used / total;

    private static Dictionary<string, string> SplitSections(string output)
    {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        string? current = null;
        var buffer = new System.Text.StringBuilder();
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith("###", StringComparison.Ordinal))
            {
                if (current is not null) sections[current] = buffer.ToString();
                current = trimmed[3..].Trim();
                buffer.Clear();
                continue;
            }
            if (current is not null) buffer.AppendLine(trimmed);
        }
        if (current is not null) sections[current] = buffer.ToString();
        return sections;
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .FirstOrDefault(x => x.Length > 0) ?? "";

    private static string LastToken(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault() ?? "";

    private static int? ParseInt(string text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;

    private static bool TryParseCpu(
        string first, string second, out double percent)
    {
        percent = 0;
        if (!TryParseCpuLine(first, out var total1, out var idle1)) return false;
        if (!TryParseCpuLine(second, out var total2, out var idle2)) return false;
        var total = total2 - total1;
        var idle = idle2 - idle1;
        if (total <= 0) return true;
        var busy = total - idle;
        percent = 100d * busy / total;
        return true;
    }

    private static bool TryParseCpuLine(
        string text, out long total, out long idle)
    {
        total = 0;
        idle = 0;
        var line = text.Split('\n')
            .Select(x => x.Trim())
            .FirstOrDefault(x => x.StartsWith("cpu", StringComparison.Ordinal));
        if (line is null) return false;
        var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 5) return false;
        var values = new long[10];
        var count = Math.Min(fields.Length - 1, 10);
        for (var i = 0; i < count; i++)
            if (!long.TryParse(fields[i + 1], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out values[i]))
                return false;
        // user nice system idle iowait irq softirq steal; guest/guest_nice excluded
        for (var i = 0; i < 8; i++) total += values[i];
        idle = values[3] + values[4];
        return true;
    }

    private static bool TryParseMemory(
        string text,
        out long totalMb,
        out long usedMb,
        out long swapTotalMb,
        out long swapUsedMb)
    {
        totalMb = 0;
        usedMb = 0;
        swapTotalMb = 0;
        swapUsedMb = 0;
        long? memTotal = null;
        long? memAvailable = null;
        long? memFree = null;
        long? buffers = null;
        long? cached = null;
        long? swapTotal = null;
        long? swapFree = null;
        foreach (var raw in text.Split('\n'))
        {
            var parts = raw.Split(':', 2);
            if (parts.Length != 2) continue;
            var key = parts[0].Trim();
            var value = parts[1].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (value.Length == 0 || !long.TryParse(value[0], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var number))
                continue;
            switch (key)
            {
                case "MemTotal": memTotal = number; break;
                case "MemAvailable": memAvailable = number; break;
                case "MemFree": memFree = number; break;
                case "Buffers": buffers = number; break;
                case "Cached": cached = number; break;
                case "SwapTotal": swapTotal = number; break;
                case "SwapFree": swapFree = number; break;
            }
        }
        if (memTotal is null) return false;
        var available = memAvailable
                        ?? (memFree ?? 0) + (buffers ?? 0) + (cached ?? 0);
        totalMb = memTotal.Value / 1024;
        usedMb = Math.Max(0, (memTotal.Value - available) / 1024);
        swapTotalMb = Math.Max(0, (swapTotal ?? 0) / 1024);
        swapUsedMb = Math.Max(0, ((swapTotal ?? 0) - (swapFree ?? 0)) / 1024);
        return true;
    }

    private static bool TryParseLoad(
        string text, out double load1, out double load5, out double load15)
    {
        load1 = 0;
        load5 = 0;
        load15 = 0;
        var line = text.Split('\n')
            .Select(x => x.Trim())
            .FirstOrDefault(x => x.Length > 0);
        if (line is null) return false;
        var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 3) return false;
        return TryDouble(fields[0], out load1) &&
               TryDouble(fields[1], out load5) &&
               TryDouble(fields[2], out load15);
    }

    private static bool TryParseUptime(string text, out long seconds)
    {
        seconds = 0;
        var token = FirstLine(text)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? "";
        if (!TryDouble(token, out var value) || value < 0) return false;
        seconds = (long)value;
        return true;
    }

    private static bool TryParseDisk(string text, out double totalGb, out double usedGb)
    {
        totalGb = 0;
        usedGb = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long totalKb = 0;
        long usedKb = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 6) continue;
            if (!long.TryParse(fields[1], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var blocks))
                continue; // header line
            if (!long.TryParse(fields[2], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var used))
                continue;
            var device = fields[0];
            var mount = fields[^1];
            if (PseudoFileSystems.Contains(device)) continue;
            if (PseudoMounts.Contains(mount)) continue;
            if (!seen.Add(device)) continue;
            totalKb += blocks;
            usedKb += used;
        }
        totalGb = totalKb / 1024d / 1024d;
        usedGb = usedKb / 1024d / 1024d;
        return true;
    }

    private static bool TryDouble(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture,
            out value);
}
