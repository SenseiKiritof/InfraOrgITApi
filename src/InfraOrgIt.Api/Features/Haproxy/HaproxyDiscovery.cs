using System.Globalization;

namespace InfraOrgIt.Api.Features.Haproxy;

public sealed record HaproxyDiscoveryInfo(
    bool HasHaproxy,
    bool Active,
    bool EnabledAtBoot,
    string? Binary,
    string? Version,
    string? ConfigPath,
    int DataPlaneProcesses,
    IReadOnlyList<int> ListeningPorts,
    string? StatsSocket = null,
    string? SslCrt = null,
    string? CrtList = null,
    int? ProbedPort = null,
    string? ApiScheme = null,
    string? ApiVersion = null,
    IReadOnlyList<int>? ExposedPorts = null)
{
    /// <summary>Loopback port exposed by dataplaneapi, if it can be inferred.</summary>
    public int? ApiPort
    {
        get
        {
            if (ProbedPort is not null) return ProbedPort;
            foreach (var port in new[] { 5555, 5556, 8404 })
                if (ListeningPorts.Contains(port))
                    return port;
            return DataPlaneProcesses > 0 ? 5555 : null;
        }
    }

    /// <summary>True when the API port is bound on a non-loopback interface.</summary>
    public bool ApiExposed =>
        ApiPort is int port && ExposedPorts is not null && ExposedPorts.Contains(port);
}

/// <summary>
/// Read-only SSH discovery for HAProxy and its Data Plane API. It never reads
/// passwords or writes to the server.
/// </summary>
public static class HaproxyDiscovery
{
    public const string Script = """
        echo "__INFRAORGIT_HAPROXY__"
        bin="$(command -v haproxy 2>/dev/null || true)"
        echo "bin=$bin"
        if [ -n "$bin" ]; then
          "$bin" -v 2>&1 | head -1 | sed 's/^/version=/' || true
        fi
        echo "active=$(systemctl is-active haproxy 2>/dev/null || true)"
        echo "enabled=$(systemctl is-enabled haproxy 2>/dev/null || true)"
        cfg=/etc/haproxy/haproxy.cfg
        if [ -r "$cfg" ]; then
          echo "config=$cfg"
          files="$cfg"
          for inc in $(grep -hE '^[[:space:]]*include[[:space:]]+' "$cfg" 2>/dev/null | awk '{print $2}'); do
            case "$inc" in
              /*) files="$files $inc" ;;
              *) files="$files /etc/haproxy/$inc" ;;
            esac
          done
          echo "statssocket=$(grep -hoE 'stats[[:space:]]+socket[^#]*' $files 2>/dev/null | head -3 | tr '\n' '|')"
          echo "sslcrt=$(grep -hoE 'ssl[[:space:]]+crt[^#]*' $files 2>/dev/null | head -3 | tr '\n' '|')"
          echo "crtlist=$(grep -hoE 'crt-list[[:space:]]+[^#]*' $files 2>/dev/null | head -3 | tr '\n' '|')"
        else
          echo "config="
        fi
        echo "dataplane=$(ps -eo args= 2>/dev/null | grep -c '[d]ataplaneapi' || true)"
        echo "__BINDS__"
        ss -ltnH 2>/dev/null | awk '{print $4}' | sort -u
        echo "__PORTS__"
        ss -ltnH 2>/dev/null | awk '{print $4}' | sed 's/.*://' | sort -un
        echo "__PROBE__"
        if command -v curl >/dev/null 2>&1; then
          probe() { curl -sk -o /dev/null -w '%{http_code}' --max-time 2 "$1" 2>/dev/null || true; }
          ports=" $(ss -ltnH 2>/dev/null | awk '{print $4}' | sed 's/.*://' | sort -un | tr '\n' ' ') "
          for p in 5555 5556 8404; do
            case "$ports" in
              *" $p "*) ;;
              *) continue ;;
            esac
            answered=0
            for scheme in https http; do
              code="$(probe "$scheme://127.0.0.1:$p/v3/info")"
              if [ -n "$code" ] && [ "$code" != "000" ]; then
                echo "probe=$p:$scheme:v3:$code"
                answered=1
              fi
              code="$(probe "$scheme://127.0.0.1:$p/v2/info")"
              if [ -n "$code" ] && [ "$code" != "000" ]; then
                echo "probe=$p:$scheme:v2:$code"
                answered=1
              fi
            done
            if [ "$answered" = "1" ]; then break; fi
          done
        fi
        """;

    public static HaproxyDiscoveryInfo Parse(string output)
    {
        var lines = output.Replace("\r\n", "\n").Split('\n');
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ports = new List<int>();
        var binds = new List<(string Host, int Port)>();
        var probes = new List<(int Port, string Scheme, string Version)>();
        var section = "";

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            switch (line)
            {
                case "__BINDS__":
                    section = "binds";
                    continue;
                case "__PORTS__":
                    section = "ports";
                    continue;
                case "__PROBE__":
                    section = "probe";
                    continue;
            }

            if (section == "binds")
            {
                if (TryBind(line, out var host, out var port))
                    binds.Add((host, port));
                continue;
            }
            if (section == "ports")
            {
                if (int.TryParse(line.Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var port)
                    && port is > 0 and <= 65535
                    && !ports.Contains(port))
                    ports.Add(port);
                continue;
            }
            if (section == "probe")
            {
                var parts = line.Split(':');
                if (parts.Length != 4) continue;
                if (!int.TryParse(parts[0], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var port)) continue;
                var code = parts[3].Trim();
                if (code.Length == 0 || code == "000") continue;
                probes.Add((port, parts[1].Trim().ToLowerInvariant(),
                    parts[2].Trim().ToLowerInvariant()));
                continue;
            }

            var split = line.IndexOf('=');
            if (split <= 0) continue;
            values[line[..split]] = line[(split + 1)..].Trim();
        }

        string Value(string key) => values.TryGetValue(key, out var value) ? value : "";
        var bin = Value("bin");
        var config = Value("config");
        var dataplane = int.TryParse(Value("dataplane"), out var processes)
            ? processes
            : 0;
        var ordered = probes
            .OrderBy(x => x.Scheme == "https" ? 0 : 1)
            .ThenBy(x => x.Version == "v3" ? 0 : 1)
            .ToList();
        var exposed = binds
            .Where(x => !HaproxyUrlRules.IsLoopback(x.Host))
            .Select(x => x.Port)
            .Distinct()
            .ToList();
        return new HaproxyDiscoveryInfo(
            HasHaproxy: bin.Length > 0 || config.Length > 0,
            Active: string.Equals(Value("active"), "active",
                StringComparison.OrdinalIgnoreCase),
            EnabledAtBoot: string.Equals(Value("enabled"), "enabled",
                StringComparison.OrdinalIgnoreCase),
            Binary: bin.Length > 0 ? bin : null,
            Version: Trim(Value("version"), 200),
            ConfigPath: Trim(config, 300),
            DataPlaneProcesses: dataplane,
            ListeningPorts: ports,
            StatsSocket: Trim(Value("statssocket"), 300),
            SslCrt: Trim(Value("sslcrt"), 300),
            CrtList: Trim(Value("crtlist"), 300),
            ProbedPort: ordered.Count > 0 ? ordered[0].Port : null,
            ApiScheme: ordered.Count > 0 ? ordered[0].Scheme : null,
            ApiVersion: ordered.Count > 0 ? ordered[0].Version : null,
            ExposedPorts: exposed);
    }

    private static bool TryBind(string line, out string host, out int port)
    {
        host = "";
        port = 0;
        var split = line.LastIndexOf(':');
        if (split <= 0) return false;
        if (!int.TryParse(line[(split + 1)..].Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out port)) return false;
        host = line[..split].Trim();
        return port is > 0 and <= 65535;
    }

    private static string? Trim(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim();
        return clean.Length > max ? clean[..max] : clean;
    }
}
