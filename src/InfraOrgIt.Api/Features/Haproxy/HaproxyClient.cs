using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.Infrastructure.Ssh;

namespace InfraOrgIt.Api.Features.Haproxy;

public sealed record HaproxyConnectionTest(
    string ApiVersion,
    string? HaproxyVersion,
    int StatsRows,
    DateTime At);

public sealed record HaproxyRouteResult(
    string Frontend,
    string Bind,
    string Mode,
    string Host,
    string Path,
    string Backend,
    bool IsDefault,
    string? RawCondition);

public sealed record HaproxyServerResult(
    string Backend,
    string Server,
    string Address,
    string Status,
    string? CheckStatus,
    int? Weight,
    bool Configured,
    bool Runtime,
    string? Check,
    bool Backup);

public sealed record HaproxyConfigurationResult(
    string Raw,
    JsonElement? Global,
    IReadOnlyList<JsonElement> Defaults,
    IReadOnlyList<JsonElement> Frontends,
    IReadOnlyList<JsonElement> Backends,
    IReadOnlyList<HaproxyReloadResult> Reloads,
    int? ConfigurationVersion = null);

public sealed record HaproxyReloadResult(
    string Id, long ReloadTimestamp, string Status, string? Response);

public sealed record HaproxyRefreshResult(
    IReadOnlyList<HaproxyRouteResult> Routes,
    IReadOnlyList<HaproxyServerResult> Servers,
    IReadOnlyList<HaproxyCertificateResult> Certificates,
    int? ConfigurationVersion);

public sealed record HaproxyCertificateResult(
    string StorageName,
    string Path,
    string Domains,
    string Issuer,
    DateTime? NotBefore,
    DateTime? NotAfter,
    long Size);

public sealed record HaproxyStatsRow(
    string Kind,
    string Proxy,
    string Server,
    string Status,
    string CheckStatus,
    string Address,
    long Stot,
    long ReqTot,
    long H1xx,
    long H2xx,
    long H3xx,
    long H4xx,
    long H5xx,
    long HOther,
    long Bin,
    long Bout,
    long Econ,
    long Eresp,
    long Dreq,
    long Dresp,
    long CliAbrt,
    long SrvAbrt,
    long ConnTot,
    long Dcon,
    long Dses,
    long Lbtot,
    long Wretr,
    long Wredis,
    long Scur,
    long Smax,
    long Slim,
    long Qcur,
    long Qmax,
    long Rate,
    long RateMax,
    long ReqRate,
    long ReqRateMax,
    long ConnRate,
    long ConnRateMax,
    long Rtime,
    long Ctime,
    long Ttime,
    long Qtime,
    long Downtime,
    long Lastsess,
    long Weight,
    long CheckHealth,
    long Chkfail,
    long Chkdown);

public sealed record HaproxyProcessInfo(
    string Version,
    long Uptime,
    long CurrConns,
    long CumConns,
    long CurrSslConns,
    long CumSslConns,
    long MaxConn,
    long SessRate,
    long ConnRate,
    long Tasks,
    long RunQueue,
    long IdlePct,
    long MaxMemoryMb,
    long Threads,
    long ActivePeers,
    long ConnectedPeers,
    long FailedResolutions,
    long DroppedLogs,
    long BytesOutRate);

public sealed record HaproxyConfigInput(
    string? FrontendName,
    bool NewFrontend,
    string? FrontendMode,
    string? Bind,
    string? BackendName,
    bool NewBackend,
    string? BackendMode,
    string? ServerName,
    string? ServerAddress,
    int? ServerPort,
    string? Host,
    string? Path,
    bool BindSsl = false,
    string? SslCertificate = null,
    string? Alpn = null);

public sealed record HaproxyRouteUpdateInput(
    string? Host, string? Path, string? BackendName);

public sealed record HaproxyRouteKey(
    string Frontend,
    string Bind,
    string Mode,
    string Host,
    string Path,
    string Backend,
    bool IsDefault,
    string? RawCondition);

public sealed record HaproxyRouteUpdateRequest(
    HaproxyRouteKey Key, HaproxyRouteUpdateInput Input);

public sealed record HaproxyConfigResult(
    string? ReloadId, string Status, string? Raw = null);

public sealed record HaproxyConfigPreview(
    string BeforeRaw, string AfterRaw, int? ConfigurationVersion);

public sealed record HaproxyRawConfigResult(string Raw, int? ConfigurationVersion);

public sealed record HaproxyRawConfigInput(string? Raw);

public sealed record HaproxyBindInput(
    string? Address, int Port, bool Ssl, string? SslCertificate, string? Alpn);

public sealed record HaproxyServerDeleteTarget(string Backend, string Server);

public sealed record HaproxyFrontendUpdateInput(
    string Mode, string? DefaultBackend);

public sealed record HaproxyBackendCreateInput(
    string? Name, string? Mode, string? Balance,
    int? ConnectTimeoutMs = null, int? ServerTimeoutMs = null,
    int? TunnelTimeoutMs = null, bool? ForwardFor = null);

public sealed record HaproxyBackendUpdateInput(
    string Mode, string? Balance = null,
    int? ConnectTimeoutMs = null, int? ServerTimeoutMs = null,
    int? TunnelTimeoutMs = null, bool? ForwardFor = null);

public sealed record HaproxyBackendRenameInput(string? Name);

public sealed record HaproxyServerInput(
    string Name, string Address, int Port,
    bool CheckEnabled, int? Weight, bool Backup,
    bool? Ssl = null, string? Verify = null, string? Sni = null);

public sealed record HaproxyHealthCheckInput(
    string Type, string? Method, string? Uri, string? Host,
    string? ExpectedStatus);

/// <summary>
/// Per-instance HTTP client for the Data Plane API. Direct uses normal HTTPS;
/// SshForward tunnels the HTTP connection through the server SSH session.
/// </summary>
public sealed class HaproxyClient : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    /// <summary>
    /// Copies the backend child sections from the full_section read: maps are
    /// posted item by item, arrays replace the collection in one PUT.
    /// </summary>
    private static readonly (string Field, string Endpoint, bool IsMap)[]
        BackendSections =
        [
            ("servers", "servers", true),
            ("server_templates", "server_templates", true),
            ("acl_list", "acls", false),
            ("filter_list", "filters", false),
            ("http_after_response_rule_list", "http_after_response_rules", false),
            ("http_check_list", "http_checks", false),
            ("http_error_rule_list", "http_error_rules", false),
            ("http_request_rule_list", "http_request_rules", false),
            ("http_response_rule_list", "http_response_rules", false),
            ("log_target_list", "log_targets", false),
            ("server_switching_rule_list", "server_switching_rules", false),
            ("stick_rule_list", "stick_rules", false),
            ("tcp_check_rule_list", "tcp_checks", false),
            ("tcp_request_rule_list", "tcp_request_rules", false),
            ("tcp_response_rule_list", "tcp_response_rules", false)
        ];

    private static readonly Regex NamePattern = new(
        @"^[A-Za-z0-9_.-]{1,60}$", RegexOptions.CultureInvariant);
    private static readonly Regex HostPattern = new(
        @"^(\*\.)?([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$",
        RegexOptions.CultureInvariant);
    private static readonly Regex ServerAddressPattern = new(
        @"^[A-Za-z0-9_.:\[\]-]{1,200}$", RegexOptions.CultureInvariant);
    private static readonly Regex BindAddressPattern = new(
        @"^[A-Za-z0-9_.:\[\]*-]{1,200}$", RegexOptions.CultureInvariant);
    private readonly HttpClient http;
    private readonly ISshSession? ssh;
    private readonly HaproxyInstance instance;

    internal HaproxyClient(
        HttpClient http,
        HaproxyInstance instance,
        ISshSession? ssh = null)
    {
        this.http = http;
        this.instance = instance;
        this.ssh = ssh;
    }

    public async Task<HaproxyConnectionTest> TestAsync(CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        var haproxyVersion = await RuntimeVersionAsync(version, ct);
        var stats = await GetArrayAsync(version,
            "services/haproxy/stats/native?type=server", ct);
        var at = DateTime.UtcNow;
        instance.EffectiveApiVersion = version;
        instance.LastTestAt = at;
        instance.LastTestStatus = "Ok";
        instance.LastTestDetail = null;
        return new HaproxyConnectionTest(version, haproxyVersion, stats.Count, at);
    }

    public async Task<HaproxyRefreshResult> RefreshAsync(CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        instance.EffectiveApiVersion = version;
        var configVersion = await ConfigurationVersionAsync(version, ct);
        var routes = await RoutesAsync(version, configVersion, ct);
        var servers = await ServersAsync(version, ct);
        var certificates = await CertificatesAsync(version, ct);
        return new HaproxyRefreshResult(
            routes, servers, certificates, configVersion);
    }

    public async Task<int?> GetVersionAsync(CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        return await ConfigurationVersionAsync(version, ct);
    }

    public Task<HaproxyConfigurationResult> ReadConfigurationAsync(
        CancellationToken ct) =>
        ReadConfigurationAsync(includeRaw: true, ct);

    public async Task<HaproxyConfigurationResult> ReadConfigurationAsync(
        bool includeRaw, CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        instance.EffectiveApiVersion = version;
        var global = await GetJsonAsync(version,
            "services/haproxy/configuration/global", ct);
        var defaults = await GetArrayAsync(version,
            "services/haproxy/configuration/defaults?full_section=true", ct);
        var frontends = await GetArrayAsync(version,
            "services/haproxy/configuration/frontends?full_section=true", ct);
        var backends = await GetArrayAsync(version,
            "services/haproxy/configuration/backends?full_section=true", ct);
        var raw = includeRaw
            ? await GetTextAsync(version,
                "services/haproxy/configuration/raw", ct)
            : "";
        var reloads = await ReloadsAsync(version, ct);
        var configVersion = await ConfigurationVersionAsync(version, ct);
        return new HaproxyConfigurationResult(
            raw, global, defaults, frontends, backends, reloads, configVersion);
    }

    public async Task<HaproxyRawConfigResult> GetRawConfigurationAsync(
        CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        instance.EffectiveApiVersion = version;
        var raw = await GetTextAsync(version,
            "services/haproxy/configuration/raw", ct);
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException(
                "La configurazione raw non è disponibile.");
        var configVersion = await ConfigurationVersionAsync(version, ct);
        return new HaproxyRawConfigResult(raw, configVersion);
    }

    public async Task ValidateRawConfigurationAsync(
        string raw,
        CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        using var response = await SendRawAsync(version, HttpMethod.Post,
            "services/haproxy/configuration/raw?only_validate=true", raw, ct);
        if (!response.IsSuccessStatusCode)
            throw new ArgumentException(
                "Configurazione HAProxy non valida: " +
                await RawErrorMessageAsync(response, ct));
    }

    public async Task<HaproxyConfigResult> ApplyRawConfigurationAsync(
        string raw,
        CancellationToken ct,
        int expectedVersion)
    {
        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        using var response = await SendRawAsync(version, HttpMethod.Post,
            $"services/haproxy/configuration/raw?version={configVersion}&force_reload=true",
            raw, ct);
        if (!response.IsSuccessStatusCode)
            throw new ArgumentException(
                "Configurazione HAProxy non valida: " +
                await RawErrorMessageAsync(response, ct));
        var reloadId = response.Headers.TryGetValues("Reload-ID", out var values)
            ? values.FirstOrDefault()
            : null;
        if (string.IsNullOrEmpty(reloadId))
            return new HaproxyConfigResult(null, "applied");
        var status = await WaitReloadAsync(version, reloadId, ct);
        return new HaproxyConfigResult(reloadId, status);
    }

    /// <summary>
    /// Creates backend/frontend/route in a single Data Plane API transaction,
    /// commits it and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> ApplyConfigAsync(
        HaproxyConfigInput input,
        CancellationToken ct,
        int expectedVersion,
        bool preview = false)
    {
        var plan = ConfigPlan.Validate(input);
        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var frontends = await GetArrayAsync(version,
            "services/haproxy/configuration/frontends?full_section=true", ct);
        var backends = await GetArrayAsync(version,
            "services/haproxy/configuration/backends", ct);
        var defaults = await GetArrayAsync(version,
            "services/haproxy/configuration/defaults", ct);

        JsonElement? existingFrontend = null;
        foreach (var item in frontends)
        {
            if (!string.Equals(Text(item, "name"), plan.FrontendName,
                    StringComparison.Ordinal))
                continue;
            existingFrontend = item;
            break;
        }
        JsonElement? existingBackend = null;
        foreach (var item in backends)
        {
            if (!string.Equals(Text(item, "name"), plan.BackendName,
                    StringComparison.Ordinal))
                continue;
            existingBackend = item;
            break;
        }
        if (plan.NewBackend && existingBackend is not null)
            throw Guard.Conflict($"Il backend {plan.BackendName} esiste già.");
        if (!plan.NewBackend && existingBackend is null)
            throw Guard.Unprocessable(
                $"Il backend {plan.BackendName} non esiste.");
        if (plan.NewFrontend && existingFrontend is not null)
            throw Guard.Conflict($"Il frontend {plan.FrontendName} esiste già.");
        if (!plan.NewFrontend && existingFrontend is null)
            throw Guard.Unprocessable(
                $"Il frontend {plan.FrontendName} non esiste.");
        if (plan.NewFrontend)
        {
            foreach (var item in frontends)
            {
                if (!item.TryGetProperty("binds", out var binds) ||
                    binds.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var bind in binds.EnumerateObject())
                {
                    if (plan.BindPort is not int planPort) continue;
                    if (!BindConflicts(plan.BindAddress, planPort, bind.Value))
                        continue;
                    var name = Text(item, "name");
                    throw Guard.Conflict(
                        $"Il bind {plan.BindAddress}:{plan.BindPort} è già usato dal frontend {name}.");
                }
            }
        }

        var frontendMode = plan.FrontendMode;
        if (existingFrontend is JsonElement existing)
        {
            var existingMode = Text(existing, "mode").ToLowerInvariant();
            if (existingMode is not ("http" or "tcp")) existingMode = "http";
            if (plan.FrontendMode is not null && plan.FrontendMode != existingMode)
                throw Guard.Unprocessable(
                    $"Il frontend {plan.FrontendName} usa mode {existingMode}.");
            frontendMode = existingMode;
        }
        var backendMode = plan.BackendMode;
        if (existingBackend is JsonElement backendItem)
        {
            var existingMode = Text(backendItem, "mode").ToLowerInvariant();
            if (existingMode is not ("http" or "tcp")) existingMode = "http";
            if (plan.BackendMode is not null &&
                plan.BackendMode != existingMode)
                throw Guard.Unprocessable(
                    $"Il backend {plan.BackendName} usa mode {existingMode}.");
            backendMode = existingMode;
        }
        if (frontendMode is not null && backendMode is not null &&
            frontendMode != backendMode)
            throw Guard.Unprocessable(
                "Frontend e backend devono avere lo stesso mode.");
        if (frontendMode == "tcp" && plan.Host is not null)
            throw Guard.Unprocessable(
                "Un frontend tcp non supporta host/path.");
        if (existingFrontend is not null && plan.Host is null)
            throw Guard.Unprocessable(
                "Per un frontend esistente serve Host (rotta).");

        var defaultsFrom = DefaultsFrom(defaults, plan.BackendMode);

        string? aclName = null;
        var coveredHost = false;
        var ruleTest = "";
        var aclCount = 0;
        var ruleCount = 0;
        if (plan.Host is not null)
        {
            var knownNames = new HashSet<string>(StringComparer.Ordinal);
            if (existingFrontend is not null)
            {
                var encoded = Uri.EscapeDataString(plan.FrontendName);
                var acls = await GetArrayAsync(version,
                    $"services/haproxy/configuration/frontends/{encoded}/acls", ct);
                aclCount = acls.Count;
                foreach (var acl in acls)
                {
                    var name = Text(acl, "acl_name");
                    if (name.Length == 0) continue;
                    knownNames.Add(name);
                    if (!string.Equals(Text(acl, "criterion"), "var(txn.host)",
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    var match = Regex.Match(Text(acl, "value"),
                        @"^-m\s+str\s+(.+)$", RegexOptions.IgnoreCase);
                    if (!match.Success) continue;
                    var values = match.Groups[1].Value.Split(' ',
                        StringSplitOptions.RemoveEmptyEntries);
                    if (!values.Contains(plan.Host, StringComparer.OrdinalIgnoreCase))
                        continue;
                    aclName = name;
                    coveredHost = true;
                    break;
                }
                aclName ??= UniqueAclName(plan.Host, knownNames);
                ruleTest = $"{aclName} {{ path_beg {plan.Path} }}";
                var rules = await GetArrayAsync(version,
                    $"services/haproxy/configuration/frontends/{encoded}/backend_switching_rules",
                    ct);
                ruleCount = rules.Count;
                if (rules.Any(rule => string.Equals(Text(rule, "cond_test"),
                        ruleTest, StringComparison.Ordinal)))
                    throw Guard.Conflict(
                        $"La rotta {plan.Host} {plan.Path} è già presente sul frontend.");
            }
            else
            {
                aclName = UniqueAclName(plan.Host, knownNames);
                ruleTest = $"{aclName} {{ path_beg {plan.Path} }}";
            }
        }

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            if (plan.NewBackend)
            {
                var backend = new Dictionary<string, object?>
                {
                    ["name"] = plan.BackendName,
                    ["mode"] = plan.BackendMode
                };
                if (defaultsFrom is not null) backend["from"] = defaultsFrom;
                await PostOperationAsync(version,
                    "services/haproxy/configuration/backends",
                    configVersion, transaction, backend, ct);
                await PostOperationAsync(version,
                    $"services/haproxy/configuration/backends/{Uri.EscapeDataString(plan.BackendName)}/servers",
                    configVersion, transaction,
                    new Dictionary<string, object?>
                    {
                        ["name"] = plan.ServerName,
                        ["address"] = plan.ServerAddress,
                        ["port"] = plan.ServerPort,
                        ["check"] = "enabled"
                    }, ct);
            }

            if (plan.NewFrontend)
            {
                await PostOperationAsync(version,
                    "services/haproxy/configuration/frontends",
                    configVersion, transaction,
                    new Dictionary<string, object?>
                    {
                        ["name"] = plan.FrontendName,
                        ["mode"] = frontendMode,
                        ["default_backend"] = plan.BackendName
                    }, ct);
                var bind = new Dictionary<string, object?>
                {
                    ["name"] = "bind_1",
                    ["port"] = plan.BindPort
                };
                if (!string.IsNullOrEmpty(plan.BindAddress))
                    bind["address"] = plan.BindAddress;
                if (plan.BindSsl)
                {
                    bind["ssl"] = true;
                    bind["ssl_certificate"] = plan.SslCertificate;
                    if (plan.Alpn is not null) bind["alpn"] = plan.Alpn;
                }
                await PostOperationAsync(version,
                    $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(plan.FrontendName)}/binds",
                    configVersion, transaction, bind, ct);
            }

            if (plan.Host is not null && aclName is not null)
            {
                if (!coveredHost)
                    await PostOperationAsync(version,
                        $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(plan.FrontendName)}/acls/{aclCount}",
                        configVersion, transaction,
                        new Dictionary<string, object?>
                        {
                            ["acl_name"] = aclName,
                            ["criterion"] = "var(txn.host)",
                            ["value"] = $"-m str {plan.Host}"
                        }, ct);
                await PostOperationAsync(version,
                    $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(plan.FrontendName)}/backend_switching_rules/{ruleCount}",
                    configVersion, transaction,
                    new Dictionary<string, object?>
                    {
                        ["name"] = plan.BackendName,
                        ["cond"] = "if",
                        ["cond_test"] = ruleTest
                    }, ct);
            }

            if (preview)
            {
                var raw = await GetRawConfigurationAsync(
                    version, transaction, ct);
                await TryDeleteTransactionAsync(version, transaction);
                return new HaproxyConfigResult(
                    null, "preview", raw);
            }
            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    public async Task<HaproxyConfigPreview> PreviewConfigAsync(
        HaproxyConfigInput input,
        CancellationToken ct,
        int expectedVersion)
    {
        var before = await GetRawConfigurationAsync(ct);
        var preview = await ApplyConfigAsync(
            input, ct, expectedVersion, preview: true);
        return new HaproxyConfigPreview(
            before.Raw, preview.Raw ?? before.Raw,
            before.ConfigurationVersion);
    }

    private async Task<string> GetRawConfigurationAsync(
        string version, string transactionId, CancellationToken ct)
    {
        var raw = await GetTextAsync(version,
            $"services/haproxy/configuration/raw?transaction_id={Uri.EscapeDataString(transactionId)}",
            ct);
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException(
                "La configurazione raw non è disponibile.");
        return raw;
    }

    /// <summary>
    /// Updates an existing host/path route on a frontend in a single Data Plane
    /// API transaction, commits it and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> UpdateRouteAsync(
        string frontendName, string oldHost, string oldPath, string oldBackend,
        HaproxyRouteUpdateInput input, CancellationToken ct,
        int expectedVersion)
    {
        var frontend = Name(frontendName, "FrontendName");
        var backend = Name(input.BackendName, "BackendName");
        var newHost = (input.Host ?? "").Trim().ToLowerInvariant();
        if (newHost.Length == 0 || !HostPattern.IsMatch(newHost))
            throw Guard.Unprocessable("Host non valido.");
        var newPath = string.IsNullOrWhiteSpace(input.Path)
            ? "/"
            : input.Path.Trim();
        if (!newPath.StartsWith('/') || newPath.Length > 255 ||
            newPath.Any(char.IsWhiteSpace) || newPath.Contains('}'))
            throw Guard.Unprocessable(
                "Path non valido: deve iniziare con /.");
        var oldHostValue = (oldHost ?? "").Trim().ToLowerInvariant();
        var oldPathValue = string.IsNullOrWhiteSpace(oldPath) ? "/" : oldPath;

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var location = await FindRouteAsync(
            version, frontend, oldHostValue, oldPathValue, oldBackend, ct);

        var acls = location.Acls;
        var rules = location.Rules;
        var oldAclValues = location.AclValues;

        var knownNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var acl in acls)
        {
            var name = Text(acl, "acl_name");
            if (name.Length > 0) knownNames.Add(name);
        }

        var oldAclIndex = location.AclIndex;
        var oldRuleIndex = location.RuleIndex;
        var oldAclName = location.AclName;

        var aclIndex = oldAclIndex;
        var ruleIndex = oldRuleIndex;
        var encoded = Uri.EscapeDataString(frontend);

        if (string.Equals(newHost, oldHostValue, StringComparison.Ordinal) &&
            string.Equals(newPath, oldPathValue, StringComparison.Ordinal) &&
            string.Equals(backend, oldBackend, StringComparison.Ordinal))
            return new HaproxyConfigResult(null, "unchanged");

        var remaining = oldAclValues
            .Where(x => !string.Equals(x, oldHostValue,
                StringComparison.OrdinalIgnoreCase))
            .ToList();
        var oldAclOnlyOldHost = remaining.Count == 0;
        var sameHost = string.Equals(newHost, oldHostValue,
            StringComparison.Ordinal);

        var targetAclName = oldAclName;
        var putOldAcl = false;
        var postAcl = false;
        var updateRuleInPlace = false;

        if (oldAclOnlyOldHost)
        {
            updateRuleInPlace = true;
            if (!sameHost) putOldAcl = true;
        }
        else
        {
            putOldAcl = true;
            string? reuse = null;
            for (var position = 0; position < acls.Count; position++)
            {
                var acl = acls[position];
                if (!string.Equals(Text(acl, "criterion"), "var(txn.host)",
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                if (IndexOf(acl, position) == oldAclIndex) continue;
                var name = Text(acl, "acl_name");
                if (name.Length == 0) continue;
                if (!ParseHostValues(Text(acl, "value"))
                        .Contains(newHost, StringComparer.OrdinalIgnoreCase))
                    continue;
                reuse = name;
                break;
            }
            if (reuse is not null)
            {
                targetAclName = reuse;
            }
            else
            {
                targetAclName = UniqueAclName(newHost, knownNames);
                postAcl = true;
            }
        }

        var putValues = oldAclOnlyOldHost
            ? new List<string> { newHost }
            : remaining;
        var newCondTest = $"{targetAclName} {{ path_beg {newPath} }}";
        for (var position = 0; position < rules.Count; position++)
        {
            var rule = rules[position];
            if (updateRuleInPlace && IndexOf(rule, position) == oldRuleIndex)
                continue;
            if (!string.Equals(Text(rule, "name"), backend,
                    StringComparison.Ordinal))
                continue;
            if (!string.Equals(Text(rule, "cond_test"), newCondTest,
                    StringComparison.Ordinal))
                continue;
            throw Guard.Conflict(
                $"La rotta {newHost} {newPath} è già presente sul frontend.");
        }

        var aclPath = $"services/haproxy/configuration/frontends/{encoded}/acls";
        var rulePath =
            $"services/haproxy/configuration/frontends/{encoded}/backend_switching_rules";

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            if (putOldAcl)
                await SendJsonAsync(version, HttpMethod.Put,
                    OperationTarget(version, $"{aclPath}/{aclIndex}",
                        configVersion, transaction),
                    new Dictionary<string, object?>
                    {
                        ["acl_name"] = oldAclName,
                        ["criterion"] = "var(txn.host)",
                        ["value"] = "-m str " + string.Join(' ', putValues)
                    }, ct);
            if (postAcl)
                await PostOperationAsync(version,
                    $"{aclPath}/{acls.Count}", configVersion,
                    transaction,
                    new Dictionary<string, object?>
                    {
                        ["acl_name"] = targetAclName,
                        ["criterion"] = "var(txn.host)",
                        ["value"] = "-m str " + newHost
                    }, ct);
            var ruleBody = new Dictionary<string, object?>
            {
                ["name"] = backend,
                ["cond"] = "if",
                ["cond_test"] = newCondTest
            };
            if (updateRuleInPlace)
                await SendJsonAsync(version, HttpMethod.Put,
                    OperationTarget(version, $"{rulePath}/{ruleIndex}",
                        configVersion, transaction),
                    ruleBody, ct);
            else
                await PostOperationAsync(version,
                    $"{rulePath}/{rules.Count}", configVersion,
                    transaction, ruleBody, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Replaces the default backend of a frontend in a single Data Plane API
    /// transaction, commits it and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> UpdateDefaultBackendAsync(
        string frontendName, string backendName, CancellationToken ct,
        int expectedVersion)
    {
        var frontend = Name(frontendName, "FrontendName");
        var backend = Name(backendName, "BackendName");

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var frontends = await GetArrayAsync(version,
            "services/haproxy/configuration/frontends", ct);
        var backends = await GetArrayAsync(version,
            "services/haproxy/configuration/backends", ct);

        JsonElement? existingFrontend = null;
        foreach (var item in frontends)
        {
            if (!string.Equals(Text(item, "name"), frontend,
                    StringComparison.Ordinal))
                continue;
            existingFrontend = item;
            break;
        }
        if (existingFrontend is null)
            throw Guard.Unprocessable($"Il frontend {frontend} non esiste.");
        var frontendMode = Text(existingFrontend.Value, "mode").ToLowerInvariant();
        if (frontendMode is not ("http" or "tcp")) frontendMode = "http";

        JsonElement? existingBackend = null;
        foreach (var item in backends)
        {
            if (!string.Equals(Text(item, "name"), backend,
                    StringComparison.Ordinal))
                continue;
            existingBackend = item;
            break;
        }
        if (existingBackend is null)
            throw Guard.Unprocessable($"Il backend {backend} non esiste.");
        var backendMode = Text(existingBackend.Value, "mode").ToLowerInvariant();
        if (backendMode is not ("http" or "tcp")) backendMode = "http";
        if (backendMode != frontendMode)
            throw Guard.Unprocessable(
                "Frontend e backend devono avere lo stesso mode.");

        var payload = new Dictionary<string, object?>();
        foreach (var property in existingFrontend.Value.EnumerateObject())
            payload[property.Name] = property.Value.Clone();
        payload["default_backend"] = backend;

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            await SendJsonAsync(version, HttpMethod.Put,
                OperationTarget(version,
                    $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(frontend)}",
                    configVersion, transaction),
                payload, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Deletes an existing host/path route from a frontend in a single Data
    /// Plane API transaction, commits it and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> DeleteRouteAsync(
        string frontendName, string oldHost, string oldPath, string oldBackend,
        CancellationToken ct, int expectedVersion)
    {
        var frontend = Name(frontendName, "FrontendName");
        var oldHostValue = (oldHost ?? "").Trim().ToLowerInvariant();
        if (oldHostValue.Length == 0 || !HostPattern.IsMatch(oldHostValue))
            throw Guard.Unprocessable("Host non valido.");
        var oldPathValue = string.IsNullOrWhiteSpace(oldPath) ? "/" : oldPath;
        if (!oldPathValue.StartsWith('/') || oldPathValue.Length > 255 ||
            oldPathValue.Any(char.IsWhiteSpace) || oldPathValue.Contains('}'))
            throw Guard.Unprocessable(
                "Path non valido: deve iniziare con /.");

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);

        var location = await FindRouteAsync(
            version, frontend, oldHostValue, oldPathValue, oldBackend, ct);

        var encoded = Uri.EscapeDataString(frontend);
        var aclPath = $"services/haproxy/configuration/frontends/{encoded}/acls";
        var rulePath =
            $"services/haproxy/configuration/frontends/{encoded}/backend_switching_rules";

        var remaining = location.AclValues
            .Where(x => !string.Equals(x, oldHostValue,
                StringComparison.OrdinalIgnoreCase))
            .ToList();

        var aclWord = new Regex(
            "^" + Regex.Escape(location.AclName) + @"(?:\s|$|\{)");
        var aclReferencedElsewhere = false;
        for (var position = 0; position < location.Rules.Count; position++)
        {
            var rule = location.Rules[position];
            if (IndexOf(rule, position) == location.RuleIndex) continue;
            if (aclWord.IsMatch(Text(rule, "cond_test")))
            {
                aclReferencedElsewhere = true;
                break;
            }
        }

        var deleteRule = aclReferencedElsewhere || remaining.Count == 0;
        var putRemainingAcl = !aclReferencedElsewhere && remaining.Count > 0;
        var deleteAcl = !aclReferencedElsewhere && remaining.Count == 0;

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            if (deleteRule)
                await SendJsonAsync(version, HttpMethod.Delete,
                    OperationTarget(version, $"{rulePath}/{location.RuleIndex}",
                        configVersion, transaction),
                    null, ct);
            if (putRemainingAcl)
                await SendJsonAsync(version, HttpMethod.Put,
                    OperationTarget(version, $"{aclPath}/{location.AclIndex}",
                        configVersion, transaction),
                    new Dictionary<string, object?>
                    {
                        ["acl_name"] = location.AclName,
                        ["criterion"] = "var(txn.host)",
                        ["value"] = "-m str " + string.Join(' ', remaining)
                    }, ct);
            if (deleteAcl)
                await SendJsonAsync(version, HttpMethod.Delete,
                    OperationTarget(version, $"{aclPath}/{location.AclIndex}",
                        configVersion, transaction),
                    null, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Creates a bind on a frontend in a single Data Plane API transaction,
    /// commits it and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> CreateBindAsync(
        string frontendName, HaproxyBindInput input, CancellationToken ct,
        int expectedVersion)
    {
        var frontend = Name(frontendName, "FrontendName");
        var (address, port, sslCertificate, alpn) = ValidateBind(input);

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var binds = await BindsAsync(version, frontend, ct);
        await EnsureBindAvailableAsync(
            version, frontend, address, port, null, ct);
        var name = UniqueBindName(port, binds);

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            var body = new Dictionary<string, object?>
            {
                ["name"] = name,
                ["port"] = port
            };
            if (address is not null) body["address"] = address;
            if (input.Ssl)
            {
                body["ssl"] = true;
                body["ssl_certificate"] = sslCertificate;
                if (alpn is not null) body["alpn"] = alpn;
            }
            await PostOperationAsync(version,
                $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(frontend)}/binds",
                configVersion, transaction, body, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Updates an existing bind on a frontend in a single Data Plane API
    /// transaction, commits it and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> UpdateBindAsync(
        string frontendName, string bindName, HaproxyBindInput input,
        CancellationToken ct, int expectedVersion)
    {
        var frontend = Name(frontendName, "FrontendName");
        var name = BindName(bindName);
        var (address, port, sslCertificate, alpn) = ValidateBind(input);

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var binds = await BindsAsync(version, frontend, ct);
        var found = binds.Any(bind =>
            string.Equals(Text(bind, "name"), name, StringComparison.Ordinal));
        await EnsureBindAvailableAsync(
            version, frontend, address, port, name, ct);
        if (!found)
            throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Il bind {name} non esiste sul frontend {frontend}.");

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            var body = new Dictionary<string, object?>
            {
                ["name"] = name,
                ["port"] = port
            };
            if (address is not null) body["address"] = address;
            if (input.Ssl)
            {
                body["ssl"] = true;
                body["ssl_certificate"] = sslCertificate;
                if (alpn is not null) body["alpn"] = alpn;
            }
            await SendJsonAsync(version, HttpMethod.Put,
                OperationTarget(version,
                    $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(frontend)}/binds/{Uri.EscapeDataString(name)}",
                    configVersion, transaction), body, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Deletes a bind from a frontend in a single Data Plane API transaction,
    /// commits it and waits for the reload. The last bind is kept.
    /// </summary>
    public async Task<HaproxyConfigResult> DeleteBindAsync(
        string frontendName, string bindName, CancellationToken ct,
        int expectedVersion)
    {
        var frontend = Name(frontendName, "FrontendName");
        var name = BindName(bindName);

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var binds = await BindsAsync(version, frontend, ct);
        if (!binds.Any(bind => string.Equals(Text(bind, "name"), name,
                StringComparison.Ordinal)))
            throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Il bind {name} non esiste sul frontend {frontend}.");
        if (binds.Count <= 1)
            throw Guard.Unprocessable(
                "Il frontend deve avere almeno un bind.");

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            await SendJsonAsync(version, HttpMethod.Delete,
                OperationTarget(version,
                    $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(frontend)}/binds/{Uri.EscapeDataString(name)}",
                    configVersion, transaction), null, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Updates mode and default backend of a frontend in a single Data Plane
    /// API transaction, preserving unmodeled fields, then commits and waits for
    /// the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> UpdateFrontendAsync(
        string frontendName, HaproxyFrontendUpdateInput input,
        CancellationToken ct, int expectedVersion)
    {
        var frontend = Name(frontendName, "FrontendName");
        var mode = Mode(input.Mode);

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var existing = await GetJsonAsync(version,
            $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(frontend)}",
            ct)
            ?? throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Il frontend {frontend} non esiste.");

        var defaultBackend = string.IsNullOrWhiteSpace(input.DefaultBackend)
            ? null
            : input.DefaultBackend.Trim();
        if (defaultBackend is not null)
        {
            var backends = await GetArrayAsync(version,
                "services/haproxy/configuration/backends", ct);
            JsonElement? existingBackend = null;
            foreach (var item in backends)
            {
                if (!string.Equals(Text(item, "name"), defaultBackend,
                        StringComparison.Ordinal))
                    continue;
                existingBackend = item;
                break;
            }
            if (existingBackend is null)
                throw Guard.Unprocessable(
                    $"Il backend {defaultBackend} non esiste.");
            var backendMode = Text(existingBackend.Value, "mode")
                .ToLowerInvariant();
            if (backendMode is not ("http" or "tcp")) backendMode = "http";
            if (backendMode != mode)
                throw Guard.Unprocessable(
                    "Frontend e backend devono avere lo stesso mode.");
        }

        var payload = new Dictionary<string, object?>();
        foreach (var property in existing.EnumerateObject())
            payload[property.Name] = property.Value.Clone();
        payload["mode"] = mode;
        payload["default_backend"] = defaultBackend;

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            await SendJsonAsync(version, HttpMethod.Put,
                OperationTarget(version,
                    $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(frontend)}",
                    configVersion, transaction), payload, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Creates a backend in a single Data Plane API transaction, then commits
    /// and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> CreateBackendAsync(
        HaproxyBackendCreateInput input, CancellationToken ct,
        int expectedVersion)
    {
        var name = Name(input.Name, "BackendName");
        var mode = Mode(input.Mode ?? "");
        var balance = OptionalBalance(input.Balance);

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var backends = await GetArrayAsync(version,
            "services/haproxy/configuration/backends", ct);
        if (backends.Any(x => string.Equals(Text(x, "name"), name,
                StringComparison.Ordinal)))
            throw Guard.Conflict($"Il backend {name} esiste già.");

        var defaults = await GetArrayAsync(version,
            "services/haproxy/configuration/defaults", ct);
        var defaultsFrom = DefaultsFrom(defaults, mode);

        var body = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["mode"] = mode
        };
        if (defaultsFrom is not null) body["from"] = defaultsFrom;
        if (balance is not null)
            body["balance"] = new Dictionary<string, object?>
            {
                ["algorithm"] = balance
            };
        ApplyBackendAdvanced(body, input.ConnectTimeoutMs,
            input.ServerTimeoutMs, input.TunnelTimeoutMs, input.ForwardFor,
            mode);

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            await PostOperationAsync(version,
                "services/haproxy/configuration/backends",
                configVersion, transaction, body, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Updates the mode of a backend in a single Data Plane API transaction,
    /// preserving unmodeled fields, then commits and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> UpdateBackendAsync(
        string backendName, HaproxyBackendUpdateInput input,
        CancellationToken ct, int expectedVersion)
    {
        var backend = Name(backendName, "BackendName");
        var mode = Mode(input.Mode);
        var balance = OptionalBalance(input.Balance);

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var existing = await GetJsonAsync(version,
            $"services/haproxy/configuration/backends/{Uri.EscapeDataString(backend)}",
            ct)
            ?? throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Il backend {backend} non esiste.");

        var payload = CloneObject(existing);
        payload["mode"] = mode;
        if (balance is not null)
            payload["balance"] = new Dictionary<string, object?>
            {
                ["algorithm"] = balance
            };
        ApplyBackendAdvanced(payload, input.ConnectTimeoutMs,
            input.ServerTimeoutMs, input.TunnelTimeoutMs, input.ForwardFor,
            mode);

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            await SendJsonAsync(version, HttpMethod.Put,
                OperationTarget(version,
                    $"services/haproxy/configuration/backends/{Uri.EscapeDataString(backend)}",
                    configVersion, transaction), payload, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Renames a backend without a PUT: clones it with its child sections, points
    /// every frontend reference (default_backend and backend switching rules) to
    /// the new name, deletes the old backend, all in one Data Plane transaction.
    /// A name already taken answers 409; a missing backend 404. The optional
    /// callback runs once after the guards, before the transaction opens.
    /// </summary>
    public async Task<HaproxyConfigResult> RenameBackendAsync(
        string backendName, HaproxyBackendRenameInput input,
        CancellationToken ct, int expectedVersion,
        Func<CancellationToken, Task>? beforeRename = null)
    {
        var backend = Name(backendName, "BackendName");
        var newBackend = Name(input.Name, "BackendName");
        if (string.Equals(backend, newBackend, StringComparison.Ordinal))
            throw Guard.Unprocessable(
                "Il nome nuovo coincide con quello attuale.");

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);

        var configurationRoot = "services/haproxy/configuration";
        var existing = await GetJsonAsync(version,
            $"{configurationRoot}/backends/{Uri.EscapeDataString(backend)}?full_section=true",
            ct)
            ?? throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Il backend {backend} non esiste.");
        var backends = await GetArrayAsync(version,
            $"{configurationRoot}/backends", ct);
        if (backends.Any(x => string.Equals(Text(x, "name"), newBackend,
                StringComparison.Ordinal)))
            throw Guard.Conflict($"Il backend {newBackend} esiste già.");

        var operations = new List<(HttpMethod Method, string Path, object? Body)>();
        var sectionFields = BackendSections
            .Select(x => x.Field)
            .ToHashSet(StringComparer.Ordinal);
        var clone = new Dictionary<string, object?>();
        foreach (var property in existing.EnumerateObject())
        {
            if (sectionFields.Contains(property.Name)) continue;
            clone[property.Name] = property.Value.Clone();
        }
        clone["name"] = newBackend;
        operations.Add((HttpMethod.Post,
            $"{configurationRoot}/backends", clone));

        var newPath =
            $"{configurationRoot}/backends/{Uri.EscapeDataString(newBackend)}";
        foreach (var (field, endpoint, isMap) in BackendSections)
        {
            if (!existing.TryGetProperty(field, out var section)) continue;
            if (isMap)
            {
                if (section.ValueKind != JsonValueKind.Object) continue;
                foreach (var item in section.EnumerateObject())
                    operations.Add((HttpMethod.Post, $"{newPath}/{endpoint}",
                        item.Value.Clone()));
                continue;
            }
            if (section.ValueKind != JsonValueKind.Array) continue;
            var list = section.EnumerateArray().Select(x => x.Clone()).ToList();
            if (list.Count == 0) continue;
            operations.Add((HttpMethod.Put, $"{newPath}/{endpoint}", list));
        }

        var frontends = await GetArrayAsync(version,
            $"{configurationRoot}/frontends", ct);
        foreach (var frontend in frontends)
        {
            var frontendName = Text(frontend, "name");
            if (frontendName.Length == 0) continue;
            var encodedFrontend = Uri.EscapeDataString(frontendName);
            if (string.Equals(Text(frontend, "default_backend"), backend,
                    StringComparison.Ordinal))
            {
                var current = await GetJsonAsync(version,
                    $"{configurationRoot}/frontends/{encodedFrontend}", ct);
                if (current is not null)
                {
                    var frontendPayload = CloneObject(current.Value);
                    frontendPayload["default_backend"] = newBackend;
                    operations.Add((HttpMethod.Put,
                        $"{configurationRoot}/frontends/{encodedFrontend}",
                        frontendPayload));
                }
            }
            var rulesPath =
                $"{configurationRoot}/frontends/{encodedFrontend}/backend_switching_rules";
            var rules = await GetArrayAsync(version, rulesPath, ct);
            for (var index = 0; index < rules.Count; index++)
            {
                if (!string.Equals(Text(rules[index], "name"), backend,
                        StringComparison.Ordinal))
                    continue;
                var rewritten = CloneObject(rules[index]);
                rewritten["name"] = newBackend;
                operations.Add((HttpMethod.Put, $"{rulesPath}/{index}",
                    rewritten));
            }
        }

        operations.Add((HttpMethod.Delete,
            $"{configurationRoot}/backends/{Uri.EscapeDataString(backend)}",
            null));

        if (beforeRename is not null) await beforeRename(ct);
        return await RunTransactionAsync(version, configVersion, operations, ct);
    }

    /// <summary>
    /// Creates a server in a backend in a single Data Plane API transaction,
    /// then commits and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> CreateServerAsync(
        string backendName, HaproxyServerInput input, CancellationToken ct,
        int expectedVersion)
    {
        var backend = Name(backendName, "BackendName");
        var (name, address, port) = ValidateServer(input);

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var path =
            $"services/haproxy/configuration/backends/{Uri.EscapeDataString(backend)}/servers";
        var servers = await GetArrayAsync(version, path, ct);
        if (servers.Any(server => string.Equals(Text(server, "name"), name,
                StringComparison.Ordinal)))
            throw Guard.Conflict(
                $"Il server {name} esiste già nel backend {backend}.");

        var body = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["address"] = address,
            ["port"] = port,
            ["check"] = Enabled(input.CheckEnabled),
            ["backup"] = Enabled(input.Backup)
        };
        if (input.Weight is int weight) body["weight"] = weight;
        ApplyServerAdvanced(body, input);

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            await PostOperationAsync(version, path, configVersion, transaction,
                body, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Updates a server of a backend in a single Data Plane API transaction,
    /// preserving unmodeled fields, then commits and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> UpdateServerAsync(
        string backendName, string serverName, HaproxyServerInput input,
        CancellationToken ct, int expectedVersion)
    {
        var backend = Name(backendName, "BackendName");
        var server = Name(serverName, "ServerName");
        var (name, address, port) = ValidateServer(input);

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var path =
            $"services/haproxy/configuration/backends/{Uri.EscapeDataString(backend)}/servers";
        var servers = await GetArrayAsync(version, path, ct);
        JsonElement? existing = null;
        foreach (var item in servers)
        {
            if (!string.Equals(Text(item, "name"), server, StringComparison.Ordinal))
                continue;
            existing = item;
            break;
        }
        if (existing is null)
            throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Il server {server} non esiste nel backend {backend}.");
        if (!string.Equals(name, server, StringComparison.Ordinal) &&
            servers.Any(item => string.Equals(Text(item, "name"), name,
                StringComparison.Ordinal)))
            throw Guard.Conflict(
                $"Il server {name} esiste già nel backend {backend}.");

        var body = CloneObject(existing.Value);
        body["name"] = name;
        body["address"] = address;
        body["port"] = port;
        body["check"] = Enabled(input.CheckEnabled);
        body["backup"] = Enabled(input.Backup);
        if (input.Weight is int weight) body["weight"] = weight;
        else body.Remove("weight");
        ApplyServerAdvanced(body, input);

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            await SendJsonAsync(version, HttpMethod.Put,
                OperationTarget(version,
                    $"{path}/{Uri.EscapeDataString(server)}",
                    configVersion, transaction), body, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    /// <summary>
    /// Deletes a server from a backend in a single Data Plane API transaction,
    /// then commits and waits for the reload. <paramref name="beforeDelete"/>
    /// runs only after the guards passed, so a refused delete leaves no
    /// snapshot.
    /// </summary>
    public async Task<HaproxyConfigResult> DeleteServerAsync(
        string backendName, string serverName, CancellationToken ct,
        int expectedVersion, Func<CancellationToken, Task>? beforeDelete = null)
    {
        var backend = Name(backendName, "BackendName");
        var server = Name(serverName, "ServerName");

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var path =
            $"services/haproxy/configuration/backends/{Uri.EscapeDataString(backend)}/servers";
        var servers = await GetArrayAsync(version, path, ct);
        if (!servers.Any(item => string.Equals(Text(item, "name"), server,
                StringComparison.Ordinal)))
            throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Il server {server} non esiste nel backend {backend}.");

        if (beforeDelete is not null) await beforeDelete(ct);

        return await RunTransactionAsync(version, configVersion,
            [(HttpMethod.Delete,
                $"{path}/{Uri.EscapeDataString(server)}", (object?)null)], ct);
    }

    /// <summary>
    /// Deletes several servers in one Data Plane API transaction: a single
    /// If-Match, one commit and one reload. Every target is checked against the
    /// running configuration first; a missing server refuses the whole list
    /// with 404 and nothing is written. <paramref name="beforeDelete"/> runs
    /// once, after all guards passed, right before the transaction opens.
    /// </summary>
    public async Task<HaproxyConfigResult> DeleteServersAsync(
        IReadOnlyList<HaproxyServerDeleteTarget> targets, CancellationToken ct,
        int expectedVersion, Func<CancellationToken, Task>? beforeDelete = null)
    {
        if (targets.Count == 0)
            throw Guard.Unprocessable("Elenco server vuoto.");
        if (targets.Count > 200)
            throw Guard.Unprocessable(
                "Troppi server in un solo elenco (max 200).");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<(string Backend, string Server)>(targets.Count);
        foreach (var target in targets)
        {
            var backend = Name(target.Backend, "BackendName");
            var server = Name(target.Server, "ServerName");
            if (!seen.Add(backend + "\n" + server))
                throw Guard.Unprocessable(
                    $"Il server {server} del backend {backend} è ripetuto nell'elenco.");
            normalized.Add((backend, server));
        }

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);

        var operations =
            new List<(HttpMethod Method, string Path, object? Body)>(normalized.Count);
        foreach (var group in normalized.GroupBy(x => x.Backend,
                     StringComparer.Ordinal))
        {
            var path =
                $"services/haproxy/configuration/backends/{Uri.EscapeDataString(group.Key)}/servers";
            var servers = await GetArrayAsync(version, path, ct);
            var existing = servers.Select(item => Text(item, "name"))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var entry in group)
            {
                if (!existing.Contains(entry.Server))
                    throw new ApiException(
                        StatusCodes.Status404NotFound, "not_found",
                        $"Il server {entry.Server} non esiste nel backend {entry.Backend}.");
                operations.Add((HttpMethod.Delete,
                    $"{path}/{Uri.EscapeDataString(entry.Server)}", null));
            }
        }

        if (beforeDelete is not null) await beforeDelete(ct);
        return await RunTransactionAsync(version, configVersion, operations, ct);
    }

    /// <summary>
    /// Deletes a backend in a single Data Plane API transaction, then commits and
    /// waits for the reload. The delete is refused with <c>backend_in_use</c>
    /// when a frontend still references the backend; each reference is read
    /// straight from the frontend rules, so two raw rules on the same frontend
    /// stay two entries and <c>if</c>/<c>unless</c> survive. Rendered as
    /// <c>frontend FE (default_backend)</c>, <c>frontend FE (use_backend COND
    /// TEST)</c> or <c>frontend FE (use_backend)</c> for an unconditional rule,
    /// joined with "; ". The message is only the reference list: the error code
    /// carries the meaning and the caller composes the sentence.
    /// <c>track</c>/<c>table</c> references are left to the Data Plane API commit.
    /// <paramref name="beforeDelete"/> runs only after every guard passed, right
    /// before the transaction opens, so a refused delete leaves no snapshot.
    /// </summary>
    public async Task<HaproxyConfigResult> DeleteBackendAsync(
        string backendName, CancellationToken ct, int expectedVersion,
        Func<CancellationToken, Task>? beforeDelete = null)
    {
        var backend = Name(backendName, "BackendName");

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var backends = await GetArrayAsync(version,
            "services/haproxy/configuration/backends", ct);
        if (!backends.Any(x => string.Equals(Text(x, "name"), backend,
                StringComparison.Ordinal)))
            throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Il backend {backend} non esiste.");

        var references = await BackendReferencesAsync(version, backend, ct);
        if (references.Count > 0)
            throw new ApiException(
                StatusCodes.Status409Conflict, "backend_in_use",
                string.Join("; ", references));

        if (beforeDelete is not null) await beforeDelete(ct);

        return await RunTransactionAsync(version, configVersion,
            [(HttpMethod.Delete,
                $"services/haproxy/configuration/backends/{Uri.EscapeDataString(backend)}",
                (object?)null)], ct);
    }

    /// <summary>
    /// Sets the HTTP, TCP or disabled health check of a backend in a single
    /// Data Plane API transaction, then commits and waits for the reload.
    /// </summary>
    public async Task<HaproxyConfigResult> UpdateHealthCheckAsync(
        string backendName, HaproxyHealthCheckInput input,
        CancellationToken ct, int expectedVersion)
    {
        var backend = Name(backendName, "BackendName");
        var (advCheck, httpChecks, tcpChecks) = HealthCheckPlan(input);

        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        EnsureExpectedVersion(configVersion, expectedVersion);
        var path =
            $"services/haproxy/configuration/backends/{Uri.EscapeDataString(backend)}";
        var existing = await GetJsonAsync(version, path, ct)
            ?? throw new ApiException(
                StatusCodes.Status404NotFound, "not_found",
                $"Il backend {backend} non esiste.");
        await GetArrayAsync(version, $"{path}/http_checks", ct);
        await GetArrayAsync(version, $"{path}/tcp_checks", ct);

        var payload = CloneObject(existing);
        payload["adv_check"] = advCheck;

        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;

            await SendJsonAsync(version, HttpMethod.Put,
                OperationTarget(version, path, configVersion, transaction),
                payload, ct);
            await SendJsonAsync(version, HttpMethod.Put,
                OperationTarget(version, $"{path}/http_checks",
                    configVersion, transaction), httpChecks, ct);
            await SendJsonAsync(version, HttpMethod.Put,
                OperationTarget(version, $"{path}/tcp_checks",
                    configVersion, transaction), tcpChecks, ct);

            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    private async Task<List<JsonElement>> BindsAsync(
        string version, string frontend, CancellationToken ct) =>
        await GetArrayAsync(version,
            $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(frontend)}/binds",
            ct);

    private async Task EnsureBindAvailableAsync(
        string version, string frontend, string? address, int port,
        string? excludeBindName, CancellationToken ct)
    {
        var frontends = await GetArrayAsync(version,
            "services/haproxy/configuration/frontends?full_section=true", ct);
        foreach (var item in frontends)
        {
            if (!item.TryGetProperty("binds", out var binds) ||
                binds.ValueKind != JsonValueKind.Object)
                continue;
            var existingFrontend = Text(item, "name");
            foreach (var bind in binds.EnumerateObject())
            {
                if (string.Equals(existingFrontend, frontend,
                        StringComparison.Ordinal) &&
                    excludeBindName is not null &&
                    string.Equals(Text(bind.Value, "name"), excludeBindName,
                        StringComparison.Ordinal))
                    continue;
                if (!BindConflicts(address, port, bind.Value)) continue;
                throw Guard.Conflict(
                    $"Il bind {address ?? "*"}:{port} è già usato dal frontend {existingFrontend}.");
            }
        }
    }

    private static string BindName(string? value)
    {
        var text = Guard.Text(value, "Bind", 200);
        if (text.Any(char.IsWhiteSpace))
            throw Guard.Unprocessable("Bind non valido.");
        return text;
    }


    private static string UniqueBindName(int port, List<JsonElement> binds)
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bind in binds)
        {
            var name = Text(bind, "name");
            if (name.Length > 0) existing.Add(name);
        }
        var baseName = "bind_" + port;
        if (!existing.Contains(baseName)) return baseName;
        for (var suffix = 2; suffix < 100; suffix++)
        {
            var candidate = baseName + "_" + suffix;
            if (!existing.Contains(candidate)) return candidate;
        }
        throw Guard.Unprocessable(
            "Impossibile generare un nome bind univoco.");
    }

    private static (string? Address, int Port, string? SslCertificate, string? Alpn)
        ValidateBind(HaproxyBindInput input)
    {
        var port = Guard.Port(input.Port, "Port");
        var address = string.IsNullOrWhiteSpace(input.Address)
            ? null
            : input.Address.Trim();
        if (address is not null && !BindAddressPattern.IsMatch(address))
            throw Guard.Unprocessable("Indirizzo del Bind non valido.");
        var sslCertificate = string.IsNullOrWhiteSpace(input.SslCertificate)
            ? null
            : input.SslCertificate.Trim();
        var alpn = string.IsNullOrWhiteSpace(input.Alpn)
            ? null
            : input.Alpn.Trim();
        if (input.Ssl && sslCertificate is null)
            throw Guard.Unprocessable(
                "SslCertificate è obbligatorio per un bind SSL.");
        if (!input.Ssl && (sslCertificate is not null || alpn is not null))
            throw Guard.Unprocessable(
                "SslCertificate/Alpn richiedono SSL.");
        return (address, port, sslCertificate, alpn);
    }

    private static (string? AdvCheck, List<Dictionary<string, object?>> HttpChecks,
        List<Dictionary<string, object?>> TcpChecks) HealthCheckPlan(
        HaproxyHealthCheckInput input)
    {
        var type = (input.Type ?? "").Trim().ToLowerInvariant();
        var httpChecks = new List<Dictionary<string, object?>>();
        var tcpChecks = new List<Dictionary<string, object?>>();
        switch (type)
        {
            case "http":
                var method = string.IsNullOrWhiteSpace(input.Method)
                    ? "GET"
                    : input.Method.Trim().ToUpperInvariant();
                if (method is not ("GET" or "HEAD"))
                    throw Guard.Unprocessable(
                        "Metodo del health check ammesso: GET, HEAD.");
                var uri = (input.Uri ?? "").Trim();
                if (!uri.StartsWith('/') || uri.Length > 255 ||
                    uri.Any(char.IsWhiteSpace))
                    throw Guard.Unprocessable(
                        "Uri del health check non valido: deve iniziare con /.");
                var status = (input.ExpectedStatus ?? "").Trim();
                if (status.Length != 3 || !status.All(char.IsAsciiDigit))
                    throw Guard.Unprocessable(
                        "ExpectedStatus del health check deve avere 3 cifre.");
                var host = string.IsNullOrWhiteSpace(input.Host)
                    ? null
                    : input.Host.Trim();
                if (host is not null && host.Any(char.IsWhiteSpace))
                    throw Guard.Unprocessable(
                        "Host del health check non valido.");
                var send = new Dictionary<string, object?>
                {
                    ["type"] = "send",
                    ["method"] = method,
                    ["uri"] = uri
                };
                if (host is not null)
                    send["headers"] = new[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["name"] = "Host",
                            ["fmt"] = host
                        }
                    };
                httpChecks.Add(send);
                httpChecks.Add(new Dictionary<string, object?>
                {
                    ["type"] = "expect",
                    ["match"] = "status",
                    ["pattern"] = status
                });
                return ("httpchk", httpChecks, tcpChecks);
            case "tcp":
                tcpChecks.Add(new Dictionary<string, object?> { ["type"] = "connect" });
                return ("tcp-check", httpChecks, tcpChecks);
            case "none":
                return (null, httpChecks, tcpChecks);
            default:
                throw Guard.Unprocessable(
                    "Tipo health check ammesso: http, tcp, none.");
        }
    }

    private static (string Name, string Address, int Port) ValidateServer(
        HaproxyServerInput input)
    {
        var name = Name(input.Name, "ServerName");
        var address = (input.Address ?? "").Trim();
        if (!ServerAddressPattern.IsMatch(address))
            throw Guard.Unprocessable(
                "ServerAddress obbligatorio e valido (indirizzo IP o host).");
        var port = Guard.Port(input.Port, "ServerPort");
        return (name, address, port);
    }

    private static string Enabled(bool value) => value ? "enabled" : "disabled";

    private static bool IsEnabled(JsonElement value) =>
        value.ValueKind == JsonValueKind.True ||
        (value.ValueKind == JsonValueKind.String &&
         string.Equals(value.GetString(), "enabled",
             StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, object?> CloneObject(JsonElement element)
    {
        var payload = new Dictionary<string, object?>();
        foreach (var property in element.EnumerateObject())
            payload[property.Name] = property.Value.Clone();
        return payload;
    }

    private static readonly Regex SniPattern =
        new(@"^[^\s]+$", RegexOptions.CultureInvariant);

    private const int MaxTimeoutMs = 86_400_000;

    private static bool SslEnabled(Dictionary<string, object?> body) =>
        body.TryGetValue("ssl", out var value) &&
        (value is string text
            ? string.Equals(text, "enabled", StringComparison.Ordinal)
            : value is JsonElement element &&
              element.ValueKind == JsonValueKind.String &&
              string.Equals(element.GetString(), "enabled",
                  StringComparison.Ordinal));

    /// <summary>
    /// Adds the server TLS fields the operator sees in the "Avanzate" section:
    /// null leaves the existing field alone, false (ssl) clears ssl/verify/sni,
    /// an empty verify/sni clears the single field. verify and sni need ssl
    /// enabled on the resulting server.
    /// </summary>
    private static void ApplyServerAdvanced(
        Dictionary<string, object?> body, HaproxyServerInput input)
    {
        if (input.Ssl is false)
        {
            if (!string.IsNullOrWhiteSpace(input.Verify) ||
                !string.IsNullOrWhiteSpace(input.Sni))
                throw Guard.Unprocessable(
                    "Verify e SNI richiedono SSL abilitato.");
            body.Remove("ssl");
            body.Remove("verify");
            body.Remove("sni");
            return;
        }
        if (input.Ssl is true) body["ssl"] = "enabled";
        var verify = (input.Verify ?? "").Trim().ToLowerInvariant();
        if (verify.Length > 0 && verify is not ("none" or "required"))
            throw Guard.Unprocessable("Verify non valido (none o required).");
        var sni = (input.Sni ?? "").Trim();
        if (sni.Length > 0 && (sni.Length > 255 || !SniPattern.IsMatch(sni)))
            throw Guard.Unprocessable("SNI non valido.");
        if (verify.Length > 0 || input.Verify is "")
        {
            if (verify.Length > 0 && !SslEnabled(body))
                throw Guard.Unprocessable("Verify richiede SSL abilitato.");
            if (verify.Length == 0) body.Remove("verify");
            else body["verify"] = verify;
        }
        if (sni.Length > 0 || input.Sni is "")
        {
            if (sni.Length > 0 && !SslEnabled(body))
                throw Guard.Unprocessable("SNI richiede SSL abilitato.");
            if (sni.Length == 0) body.Remove("sni");
            else body["sni"] = sni;
        }
    }

    /// <summary>
    /// Adds the backend advanced fields chosen from the real configuration
    /// census: timeouts in ms (null untouched, 0 clears) and forwardfor
    /// (true enables, false clears, null untouched; http only).
    /// </summary>
    private static void ApplyBackendAdvanced(
        Dictionary<string, object?> body, int? connectTimeoutMs,
        int? serverTimeoutMs, int? tunnelTimeoutMs, bool? forwardFor,
        string mode)
    {
        void Apply(string key, int? value)
        {
            if (value is null) return;
            if (value < 0 || value > MaxTimeoutMs)
                throw Guard.Unprocessable(
                    $"{key} non valido (ms, 1-{MaxTimeoutMs}; 0 rimuove).");
            if (value == 0) body.Remove(key);
            else body[key] = value.Value;
        }
        Apply("connect_timeout", connectTimeoutMs);
        Apply("server_timeout", serverTimeoutMs);
        Apply("tunnel_timeout", tunnelTimeoutMs);
        if (forwardFor is bool enabled)
        {
            if (enabled && !string.Equals(mode, "http", StringComparison.Ordinal))
                throw Guard.Unprocessable("forwardfor richiede mode http.");
            if (!enabled) body.Remove("forwardfor");
            else if (!body.ContainsKey("forwardfor") ||
                     body["forwardfor"] is not Dictionary<string, object?>
                         { Count: > 0 } &&
                     body["forwardfor"] is not JsonElement
                         { ValueKind: JsonValueKind.Object })
                body["forwardfor"] = new Dictionary<string, object?>
                {
                    ["enabled"] = "enabled"
                };
        }
    }

    private sealed record RouteLocation(
        int AclIndex,
        string AclName,
        IReadOnlyList<string> AclValues,
        int RuleIndex,
        IReadOnlyList<JsonElement> Acls,
        IReadOnlyList<JsonElement> Rules);

    private async Task<RouteLocation> FindRouteAsync(
        string version, string frontend, string oldHost, string oldPath,
        string oldBackend, CancellationToken ct)
    {
        var frontends = await GetArrayAsync(version,
            "services/haproxy/configuration/frontends", ct);
        var backends = await GetArrayAsync(version,
            "services/haproxy/configuration/backends", ct);

        JsonElement? existingFrontend = null;
        foreach (var item in frontends)
        {
            if (!string.Equals(Text(item, "name"), frontend,
                    StringComparison.Ordinal))
                continue;
            existingFrontend = item;
            break;
        }
        if (existingFrontend is null)
            throw Guard.Unprocessable("La rotta non è modificabile.");
        var frontendMode = Text(existingFrontend.Value, "mode").ToLowerInvariant();
        if (frontendMode is not ("http" or "tcp")) frontendMode = "http";
        if (frontendMode != "http")
            throw Guard.Unprocessable(
                "Un frontend tcp non supporta host/path.");

        JsonElement? existingBackend = null;
        foreach (var item in backends)
        {
            if (!string.Equals(Text(item, "name"), oldBackend,
                    StringComparison.Ordinal))
                continue;
            existingBackend = item;
            break;
        }
        if (existingBackend is null)
            throw Guard.Unprocessable($"Il backend {oldBackend} non esiste.");
        var backendMode = Text(existingBackend.Value, "mode").ToLowerInvariant();
        if (backendMode is not ("http" or "tcp")) backendMode = "http";
        if (backendMode != frontendMode)
            throw Guard.Unprocessable(
                "Frontend e backend devono avere lo stesso mode.");

        var encoded = Uri.EscapeDataString(frontend);
        var acls = await GetArrayAsync(version,
            $"services/haproxy/configuration/frontends/{encoded}/acls", ct);
        var rules = await GetArrayAsync(version,
            $"services/haproxy/configuration/frontends/{encoded}/backend_switching_rules",
            ct);

        int? aclIndex = null;
        var aclName = "";
        var aclValues = new List<string>();
        for (var position = 0; position < acls.Count; position++)
        {
            var acl = acls[position];
            if (!string.Equals(Text(acl, "criterion"), "var(txn.host)",
                    StringComparison.OrdinalIgnoreCase))
                continue;
            var values = ParseHostValues(Text(acl, "value"));
            if (!values.Contains(oldHost, StringComparer.OrdinalIgnoreCase))
                continue;
            var name = Text(acl, "acl_name");
            if (name.Length == 0) continue;
            aclIndex = IndexOf(acl, position);
            aclName = name;
            aclValues = values;
            break;
        }
        if (aclIndex is null)
            throw Guard.Conflict(
                $"La rotta {oldHost} non esiste più; aggiorna la pagina.");

        var rulePattern = new Regex(
            "^" + Regex.Escape(aclName) +
            @"(?:\s*\{\s*path_beg\s+(?<path>\S+)\s*\})?$");
        int? ruleIndex = null;
        for (var position = 0; position < rules.Count; position++)
        {
            var rule = rules[position];
            if (!string.Equals(Text(rule, "cond"), "if",
                    StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.Equals(Text(rule, "name"), oldBackend,
                    StringComparison.Ordinal))
                continue;
            var match = rulePattern.Match(Text(rule, "cond_test"));
            if (!match.Success) continue;
            var matchedPath = match.Groups["path"].Success
                ? match.Groups["path"].Value
                : "/";
            if (!string.Equals(matchedPath, oldPath,
                    StringComparison.Ordinal))
                continue;
            ruleIndex = IndexOf(rule, position);
            break;
        }
        if (ruleIndex is null)
            throw Guard.Conflict(
                $"La rotta {oldHost} {oldPath} non esiste più; aggiorna la pagina.");

        return new RouteLocation(
            aclIndex.Value, aclName, aclValues, ruleIndex.Value, acls, rules);
    }

    public async Task UploadCertificateAsync(
        string name,
        string pem,
        bool replace,
        CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        var encoded = Uri.EscapeDataString(name);
        HttpResponseMessage response;
        if (replace)
        {
            using var content = new StringContent(pem, Encoding.UTF8, "text/plain");
            response = await http.PutAsync(
                $"{version}/services/haproxy/storage/ssl_certificates/{encoded}?version={configVersion}",
                content, ct);
        }
        else
        {
            // A brand-new file is created with a multipart POST addressed to the
            // collection, and the part must be named "file_upload": the Data
            // Plane API answers 404 to a PUT on a storage item that does not
            // exist yet, because PUT only replaces.
            using var form = new MultipartFormDataContent();
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(pem));
            content.Headers.ContentType =
                new MediaTypeHeaderValue("application/x-pem-file");
            form.Add(content, "file_upload", name);
            response = await http.PostAsync(
                $"{version}/services/haproxy/storage/ssl_certificates?version={configVersion}",
                form, ct);
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException(
                    $"Data Plane API HTTP {(int)response.StatusCode} sul certificato {name}.");
            var reloadId = response.Headers.TryGetValues("Reload-ID", out var values)
                ? values.FirstOrDefault()
                : null;
            if (!string.IsNullOrEmpty(reloadId))
                await WaitReloadAsync(version, reloadId, ct);
        }
    }

    /// <summary>
    /// Creates the storage file when it does not exist, replaces it otherwise.
    /// </summary>
    public async Task UploadOrReplaceCertificateAsync(
        string name, string pem, CancellationToken ct)
    {
        try
        {
            await UploadCertificateAsync(name, pem, true, ct);
        }
        catch (HttpRequestException exception)
            when (exception.Message.Contains("HTTP 404", StringComparison.OrdinalIgnoreCase))
        {
            await UploadCertificateAsync(name, pem, false, ct);
        }
    }

    /// <summary>
    /// Names the Data Plane API manages in its certificate storage, with the
    /// absolute path each one maps to. A certificate referenced by a bind can
    /// live outside this set (a hand-placed file under /etc/haproxy/certs, for
    /// example): the storage endpoints cannot read, replace or delete it, so the
    /// caller has to tell the two apart before trying.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ListManagedCertificatesAsync(
        CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        var root = await GetJsonAsync(
            version, "services/haproxy/storage/ssl_certificates", ct);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root is null || root.Value.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in root.Value.EnumerateArray())
        {
            var name = Text(item, "storage_name");
            if (name.Length == 0) continue;
            result[name] = Text(item, "file");
        }
        return result;
    }

    public async Task<string?> DownloadCertificateAsync(
        string name, CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        using var response = await http.GetAsync(
            $"{version}/services/haproxy/storage/ssl_certificates/{Uri.EscapeDataString(name)}",
            ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Data Plane API HTTP {(int)response.StatusCode} sul certificato {name}.");
        return await response.Content.ReadAsStringAsync(ct);
    }

    public async Task DeleteCertificateAsync(string name, CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        var configVersion = await ConfigurationVersionAsync(version, ct)
                            ?? throw new InvalidOperationException(
                                "Configuration-Version non disponibile.");
        using var response = await http.DeleteAsync(
            $"{version}/services/haproxy/storage/ssl_certificates/{Uri.EscapeDataString(name)}?version={configVersion}",
            ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Data Plane API HTTP {(int)response.StatusCode} sul certificato {name}.");
        var reloadId = response.Headers.TryGetValues("Reload-ID", out var values)
            ? values.FirstOrDefault()
            : null;
        if (!string.IsNullOrEmpty(reloadId))
            await WaitReloadAsync(version, reloadId, ct);
    }

    public async Task SetServerStateAsync(
        string backend,
        string server,
        string state,
        CancellationToken ct)
    {
        if (state is not ("ready" or "drain" or "maint"))
            throw new ArgumentException("Azione Data Plane non supportata.");
        var version = await DetectVersionAsync(ct);
        var path = version == "v2"
            ? $"services/haproxy/runtime/servers/{Uri.EscapeDataString(server)}?backend={Uri.EscapeDataString(backend)}"
            : $"services/haproxy/runtime/backends/{Uri.EscapeDataString(backend)}/servers/{Uri.EscapeDataString(server)}";
        var body = JsonSerializer.SerializeToUtf8Bytes(new { admin_state = state });
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await http.PutAsync(
            $"{version}/{path}", content, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Data Plane API HTTP {(int)response.StatusCode} su {backend}/{server}: " +
                await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<List<HaproxyCertificateResult>> CertificatesAsync(
        string version,
        CancellationToken ct)
    {
        var items = await GetArrayAsync(version,
            "services/haproxy/storage/ssl_certificates", ct);
        var result = new List<HaproxyCertificateResult>();
        foreach (var item in items)
        {
            var name = Text(item, "storage_name");
            if (name.Length == 0) continue;
            var path = Text(item, "file");
            var domains = "";
            var issuer = "";
            DateTime? notBefore = null;
            DateTime? notAfter = null;
            long size = 0;
            try
            {
                var meta = await GetJsonAsync(version,
                    $"services/haproxy/storage/ssl_certificates/{Uri.EscapeDataString(name)}",
                    ct);
                if (meta is not null)
                {
                    domains = Text(meta.Value, "domains");
                    issuer = Text(meta.Value, "issuers");
                    notBefore = Date(meta.Value, "not_before");
                    notAfter = Date(meta.Value, "not_after");
                    if (meta.Value.TryGetProperty("size", out var sizeValue) &&
                        sizeValue.TryGetInt64(out var parsedSize))
                        size = parsedSize;
                    path = Text(meta.Value, "file");
                }
            }
            catch (Exception exception) when (exception is HttpRequestException
                                                  or JsonException)
            {
                // metadata is optional; keep the list entry
            }
            result.Add(new HaproxyCertificateResult(
                Trim(name, 200),
                Trim(path, 500),
                Trim(domains, 1000),
                Trim(issuer, 500),
                notBefore,
                notAfter,
                size));
        }
        return result;
    }

    private static DateTime? Date(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        DateTime.TryParse(value.GetString(), out var parsed)
            ? parsed.ToUniversalTime()
            : null;

    public async Task<IReadOnlyList<HaproxyStatsRow>> StatsAsync(
        CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        instance.EffectiveApiVersion = version;
        var stats = await GetArrayAsync(version,
            "services/haproxy/stats/native", ct);
        var rows = new List<HaproxyStatsRow>();
        foreach (var row in stats)
        {
            var kind = Text(row, "type").ToLowerInvariant();
            if (kind is not ("frontend" or "backend" or "server")) continue;
            if (!row.TryGetProperty("stats", out var values)) continue;
            var proxy = kind == "server"
                ? Text(row, "backend_name")
                : Text(row, "name");
            var server = kind == "server" ? Text(row, "name") : "";
            if (proxy.Length == 0 && server.Length == 0) continue;
            long L(string name) =>
                values.TryGetProperty(name, out var value) &&
                value.TryGetInt64(out var number)
                    ? number
                    : 0;
            rows.Add(new HaproxyStatsRow(
                kind,
                Trim(proxy, 100),
                Trim(server, 200),
                Trim(Text(values, "status"), 50),
                Trim(Text(values, "check_status"), 50),
                Trim(Text(values, "addr"), 300),
                L("stot"),
                L("req_tot"),
                L("hrsp_1xx"),
                L("hrsp_2xx"),
                L("hrsp_3xx"),
                L("hrsp_4xx"),
                L("hrsp_5xx"),
                L("hrsp_other"),
                L("bin"),
                L("bout"),
                L("econ"),
                L("eresp"),
                L("dreq"),
                L("dresp"),
                L("cli_abrt"),
                L("srv_abrt"),
                L("conn_tot"),
                L("dcon"),
                L("dses"),
                L("lbtot"),
                L("wretr"),
                L("wredis"),
                L("scur"),
                L("smax"),
                L("slim"),
                L("qcur"),
                L("qmax"),
                L("rate"),
                L("rate_max"),
                L("req_rate"),
                L("req_rate_max"),
                L("conn_rate"),
                L("conn_rate_max"),
                L("rtime"),
                L("ctime"),
                L("ttime"),
                L("qtime"),
                L("downtime"),
                L("lastsess"),
                L("weight"),
                L("check_health"),
                L("chkfail"),
                L("chkdown")));
        }
        return rows;
    }

    public async Task<HaproxyProcessInfo> ProcessAsync(CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        var root = await GetJsonAsync(version,
            "services/haproxy/runtime/info", ct);
        if (root is null) throw new InvalidOperationException(
            "runtime/info non disponibile.");
        var info = root.Value;
        if (info.ValueKind == JsonValueKind.Array && info.GetArrayLength() > 0)
            info = info[0];
        if (!info.TryGetProperty("info", out var details))
            throw new InvalidOperationException("runtime/info senza info.");
        long L(string name) =>
            details.TryGetProperty(name, out var value) &&
            value.TryGetInt64(out var number)
                ? number
                : 0;
        return new HaproxyProcessInfo(
            Text(details, "version"),
            L("uptime"),
            L("curr_conns"),
            L("cum_conns"),
            L("curr_ssl_conns"),
            L("cum_ssl_conns"),
            L("max_conn"),
            L("sess_rate"),
            L("conn_rate"),
            L("tasks"),
            L("run_queue"),
            L("idle_pct"),
            L("mem_max_mb"),
            L("nbthread"),
            L("active_peers"),
            L("connected_peers"),
            L("failed_resolutions"),
            L("dropped_logs"),
            L("bytes_out_rate"));
    }

    private async Task<string> DetectVersionAsync(CancellationToken ct)
    {
        var requested = instance.ApiVersion.Trim().ToLowerInvariant();
        if (requested is "v2" or "v3")
        {
            var detail = await ProbeAsync(requested, ct);
            if (detail is null) return requested;
            throw new InvalidOperationException(
                $"La Data Plane API non risponde su {requested}: {detail}.");
        }

        if (instance.EffectiveApiVersion is "v2" or "v3")
        {
            var cached = await ProbeAsync(instance.EffectiveApiVersion, ct);
            if (cached is null) return instance.EffectiveApiVersion;
        }

        var v3 = await ProbeAsync("v3", ct);
        if (v3 is null) return "v3";
        var v2 = await ProbeAsync("v2", ct);
        if (v2 is null) return "v2";
        throw new InvalidOperationException(
            $"Data Plane API non raggiungibile: v3 {v3}; v2 {v2}.");
    }

    private async Task<string?> ProbeAsync(string version, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync($"{version}/info", ct);
            return response.IsSuccessStatusCode
                ? null
                : $"HTTP {(int)response.StatusCode}";
        }
        catch (HttpRequestException exception)
        {
            return exception.Message;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return "timeout";
        }
    }

    private async Task<string?> RuntimeVersionAsync(
        string version,
        CancellationToken ct)
    {
        try
        {
            var root = await GetJsonAsync(version,
                "services/haproxy/runtime/info", ct);
            if (root is null) return null;
            var info = root.Value;
            if (info.ValueKind == JsonValueKind.Array && info.GetArrayLength() > 0)
                info = info[0];
            if (!info.TryGetProperty("info", out var detail)) return null;
            return Text(detail, "version");
        }
        catch (Exception exception) when (exception is HttpRequestException
                                              or TaskCanceledException
                                              or JsonException)
        {
            return null;
        }
    }

    private async Task<int?> ConfigurationVersionAsync(
        string version,
        CancellationToken ct)
    {
        try
        {
            var root = await GetJsonAsync(version,
                "services/haproxy/configuration/version", ct);
            if (root is null) return null;
            if (root.Value.ValueKind == JsonValueKind.Number &&
                root.Value.TryGetInt32(out var value))
                return value;
            if (root.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "version", "_version" })
                    if (root.Value.TryGetProperty(name, out var property) &&
                        property.TryGetInt32(out value))
                        return value;
            }
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException
                                              or TaskCanceledException
                                              or JsonException)
        {
            return null;
        }
    }

    private static void EnsureExpectedVersion(int currentVersion, int expectedVersion)
    {
        if (expectedVersion != currentVersion)
            throw new ApiException(
                StatusCodes.Status409Conflict, "configuration_drift",
                "La configurazione HAProxy è cambiata: ricaricare e riprovare.");
    }

    private async Task<List<HaproxyRouteResult>> RoutesAsync(
        string version,
        int? configVersion,
        CancellationToken ct)
    {
        var result = new List<HaproxyRouteResult>();
        var frontends = await GetArrayAsync(version,
            "services/haproxy/configuration/frontends", ct);
        foreach (var frontend in frontends)
        {
            var name = Text(frontend, "name");
            if (name.Length == 0) continue;
            var mode = Text(frontend, "mode").ToLowerInvariant();
            if (mode is not ("http" or "tcp")) mode = "http";
            var defaultBackend = Text(frontend, "default_backend");
            var encoded = Uri.EscapeDataString(name);
            var binds = await GetArrayAsync(version,
                $"services/haproxy/configuration/frontends/{encoded}/binds", ct);
            var bind = string.Join(",", binds
                .Select(x => Text(x, "port"))
                .Where(x => x.Length > 0)
                .Distinct());
            var acls = await GetArrayAsync(version,
                $"services/haproxy/configuration/frontends/{encoded}/acls", ct);
            var hosts = new Dictionary<string, List<string>>(
                StringComparer.Ordinal);
            foreach (var acl in acls)
            {
                if (!string.Equals(Text(acl, "criterion"), "var(txn.host)",
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                var value = Text(acl, "value");
                var match = Regex.Match(value, @"^-m\s+str\s+(.+)$",
                    RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                var aclName = Text(acl, "acl_name");
                if (aclName.Length == 0) continue;
                hosts[aclName] = match.Groups[1].Value
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            var rules = await GetArrayAsync(version,
                $"services/haproxy/configuration/frontends/{encoded}/backend_switching_rules",
                ct);
            foreach (var rule in rules)
            {
                var backend = Text(rule, "name");
                var condition = Text(rule, "cond");
                var test = Text(rule, "cond_test");
                var match = Regex.Match(test,
                    @"^(?<acl>[A-Za-z0-9_.-]+)(?:\s*\{\s*path_beg\s+(?<path>\S+)\s*\})?$");
                if (string.Equals(condition, "if", StringComparison.OrdinalIgnoreCase)
                    && match.Success
                    && hosts.TryGetValue(match.Groups["acl"].Value, out var values))
                {
                    var path = match.Groups["path"].Success
                        ? match.Groups["path"].Value
                        : "/";
                    foreach (var host in values)
                        AddRoute(result, name, bind, mode, host, path, backend,
                            false, null, configVersion);
                }
                else
                {
                    AddRoute(result, name, bind, mode, "", "", backend, false,
                        test, configVersion);
                }
            }
            if (defaultBackend.Length > 0)
                AddRoute(result, name, bind, mode, "", "", defaultBackend, true,
                    "default_backend", configVersion);
        }

        return result
            .GroupBy(x => (x.Frontend, x.Host, x.Path, x.Backend))
            .Select(x => x.First())
            .ToList();
    }

    /// <summary>
    /// Every place the running configuration points at this backend, read from
    /// the frontend rules themselves rather than from the flattened route view:
    /// that view dedupes by frontend/host/path/backend and drops the two
    /// <c>if</c>/<c>unless</c> spellings of two rules that happen to write the
    /// same condition. One line per rule, never merged.
    /// </summary>
    private async Task<List<string>> BackendReferencesAsync(
        string version, string backend, CancellationToken ct)
    {
        var references = new List<string>();
        var frontends = await GetArrayAsync(version,
            "services/haproxy/configuration/frontends", ct);
        foreach (var frontend in frontends)
        {
            var name = Text(frontend, "name");
            if (name.Length == 0) continue;
            if (string.Equals(Text(frontend, "default_backend"), backend,
                    StringComparison.Ordinal))
                references.Add(Trim($"frontend {name} (default_backend)", 200));

            var rules = await GetArrayAsync(version,
                $"services/haproxy/configuration/frontends/{Uri.EscapeDataString(name)}/backend_switching_rules",
                ct);
            foreach (var rule in rules)
            {
                if (!string.Equals(Text(rule, "name"), backend,
                        StringComparison.Ordinal))
                    continue;
                var condition = Text(rule, "cond");
                var test = Text(rule, "cond_test");
                // A rule without a condition is legal and unconditional: say so
                // instead of rendering an empty pair of brackets.
                var target = test.Length == 0
                    ? "use_backend"
                    : $"use_backend {condition} {test}".Trim();
                references.Add(Trim($"frontend {name} ({target})", 200));
            }
        }
        return references;
    }

    private static void AddRoute(
        List<HaproxyRouteResult> routes,
        string frontend,
        string bind,
        string mode,
        string host,
        string path,
        string backend,
        bool isDefault,
        string? raw,
        int? configVersion)
    {
        routes.Add(new HaproxyRouteResult(
            Trim(frontend, 100),
            Trim(bind, 200),
            mode,
            Trim(host, 200),
            Trim(path.Length == 0 ? "/" : path, 255),
            Trim(backend, 100),
            isDefault,
            raw is null ? null : Trim(raw, 500)));
    }

    private async Task<List<HaproxyServerResult>> ServersAsync(
        string version,
        CancellationToken ct)
    {
        var backends = await GetArrayAsync(version,
            "services/haproxy/configuration/backends?full_section=true", ct);
        var result = new List<HaproxyServerResult>();
        var index = new Dictionary<(string Backend, string Server), int>();
        foreach (var backend in backends)
        {
            var backendName = Text(backend, "name");
            if (backendName.Length == 0) continue;
            if (!backend.TryGetProperty("servers", out var servers) ||
                servers.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var server in servers.EnumerateObject())
            {
                var value = server.Value;
                var name = Text(value, "name");
                if (name.Length == 0) name = server.Name;
                if (name.Length == 0) continue;
                var address = Text(value, "address");
                var port = Text(value, "port");
                if (address.Length > 0 && port.Length > 0 &&
                    !address.Contains(':'))
                    address = $"{address}:{port}";
                var check = Text(value, "check");
                var key = (Trim(backendName, 100), Trim(name, 200));
                if (index.ContainsKey(key)) continue;
                index[key] = result.Count;
                result.Add(new HaproxyServerResult(
                    key.Item1,
                    key.Item2,
                    Trim(address, 300),
                    "config",
                    null,
                    value.TryGetProperty("weight", out var weight) &&
                    weight.TryGetInt32(out var parsedWeight) ? parsedWeight : null,
                    Configured: true,
                    Runtime: false,
                    check.Length == 0 ? null : Trim(check, 50),
                    value.TryGetProperty("backup", out var backup) &&
                    IsEnabled(backup)));
            }
        }

        var stats = await GetArrayAsync(version,
            "services/haproxy/stats/native", ct);
        foreach (var row in stats)
        {
            if (!string.Equals(Text(row, "type"), "server",
                    StringComparison.OrdinalIgnoreCase))
                continue;
            if (!row.TryGetProperty("stats", out var values)) continue;
            var backend = Text(row, "backend_name");
            var name = Text(row, "name");
            if (backend.Length == 0 || name.Length == 0) continue;
            var status = Trim(Text(values, "status"), 50);
            var checkStatus = Text(values, "check_status");
            var key = (Trim(backend, 100), Trim(name, 200));
            if (index.TryGetValue(key, out var position))
            {
                var existing = result[position];
                result[position] = existing with
                {
                    Address = existing.Address.Length == 0
                        ? Trim(Text(values, "addr"), 300)
                        : existing.Address,
                    Status = status,
                    CheckStatus = checkStatus.Length == 0
                        ? null
                        : Trim(checkStatus, 50),
                    Weight = existing.Weight ?? (values.TryGetProperty(
                        "weight", out var weight) &&
                        weight.TryGetInt32(out var parsedWeight)
                            ? parsedWeight
                            : null),
                    Runtime = true
                };
                continue;
            }
            index[key] = result.Count;
            result.Add(new HaproxyServerResult(
                key.Item1,
                key.Item2,
                Trim(Text(values, "addr"), 300),
                status,
                checkStatus.Length == 0 ? null : Trim(checkStatus, 50),
                values.TryGetProperty("weight", out var runtimeWeight) &&
                runtimeWeight.TryGetInt32(out var runtimeWeightValue)
                    ? runtimeWeightValue
                    : null,
                Configured: false,
                Runtime: true,
                Check: null,
                Backup: false));
        }
        return result
            .OrderBy(x => x.Backend, StringComparer.Ordinal)
            .ThenBy(x => x.Server, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<List<JsonElement>> GetArrayAsync(
        string version,
        string path,
        CancellationToken ct)
    {
        var root = await GetJsonAsync(version, path, ct);
        if (root is null) return [];
        var value = root.Value;
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().ToList();
        if (value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty("stats", out var stats) &&
            stats.ValueKind == JsonValueKind.Array)
            return stats.EnumerateArray().ToList();
        return [];
    }

    private async Task<List<HaproxyReloadResult>> ReloadsAsync(
        string version,
        CancellationToken ct)
    {
        var items = await GetArrayAsync(version, "services/haproxy/reloads", ct);
        var result = new List<HaproxyReloadResult>(items.Count);
        foreach (var item in items)
        {
            var response = Text(item, "response");
            result.Add(new HaproxyReloadResult(
                Trim(Text(item, "id"), 200),
                item.TryGetProperty("reload_timestamp", out var timestamp) &&
                timestamp.TryGetInt64(out var value) ? value : 0,
                Trim(Text(item, "status"), 50),
                response.Length == 0 ? null : Trim(response, 500)));
        }
        return result;
    }

    private async Task<string> GetTextAsync(
        string version,
        string path,
        CancellationToken ct)
    {
        var target = version == "v2" ? V2Path(path) : path;
        using var response = await http.GetAsync(
            $"{version}/{target}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return "";
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Data Plane API HTTP {(int)response.StatusCode} su {path}");
        return await response.Content.ReadAsStringAsync(ct);
    }

    private async Task<JsonElement?> GetJsonAsync(
        string version,
        string path,
        CancellationToken ct)
    {
        var target = version == "v2" ? V2Path(path) : path;
        using var response = await http.GetAsync(
            $"{version}/{target}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Data Plane API HTTP {(int)response.StatusCode} su {path}");
        var text = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(text)) return null;
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement.Clone();
        return version == "v2" ? UnwrapV2(root) : root;
    }

    private static JsonElement? UnwrapV2(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("data", out var data))
            return data.Clone();
        if (root.ValueKind == JsonValueKind.Array &&
            root.GetArrayLength() == 1)
        {
            var single = root[0];
            if (single.ValueKind == JsonValueKind.Object &&
                (single.TryGetProperty("info", out _) ||
                 single.TryGetProperty("stats", out _) ||
                 single.TryGetProperty("runtimeAPI", out _)))
                return single.Clone();
        }
        return root;
    }

    private static string V2Path(string path)
    {
        var match = Regex.Match(path,
            @"^services/haproxy/configuration/frontends/([^/]+)/(acls|backend_switching_rules|binds)(?:/(\d+))?$");
        if (!match.Success) return path;
        var name = Uri.UnescapeDataString(match.Groups[1].Value);
        var section = match.Groups[2].Value;
        var index = match.Groups[3].Success ? "/" + match.Groups[3].Value : "";
        var parent = section is "acls" or "backend_switching_rules"
            ? $"parent_name={Uri.EscapeDataString(name)}&parent_type=frontend"
            : $"frontend={Uri.EscapeDataString(name)}";
        return $"services/haproxy/configuration/{section}{index}?{parent}";
    }

    private async Task PostOperationAsync(
        string version,
        string path,
        int configVersion,
        string transactionId,
        object body,
        CancellationToken ct)
    {
        await SendJsonAsync(version, HttpMethod.Post,
            OperationTarget(version, path, configVersion, transactionId), body, ct);
    }

    private static string OperationTarget(
        string version, string path, int configVersion, string transactionId)
    {
        var target = version == "v2" ? V2Path(path) : path;
        var separator = target.Contains('?') ? '&' : '?';
        return string.IsNullOrEmpty(transactionId)
            ? target + separator + "version=" + configVersion
            : target + separator + "transaction_id=" +
              Uri.EscapeDataString(transactionId);
    }

    private async Task<JsonElement?> SendJsonAsync(
        string version,
        HttpMethod method,
        string target,
        object? body,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, $"{version}/{target}");
        if (body is not null)
        {
            var content = new ByteArrayContent(
                JsonSerializer.SerializeToUtf8Bytes(body));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content = content;
        }
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Data Plane API HTTP {(int)response.StatusCode} su {target}: " +
                Trim(text, 300));
        if (string.IsNullOrWhiteSpace(text)) return null;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private async Task<HttpResponseMessage> SendRawAsync(
        string version,
        HttpMethod method,
        string target,
        string raw,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, $"{version}/{target}")
        {
            Content = new StringContent(raw, Encoding.UTF8, "text/plain")
        };
        return await http.SendAsync(request, ct);
    }

    private static async Task<string> RawErrorMessageAsync(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(message.GetString()))
                return Trim(message.GetString()!, 500);
        }
        catch (JsonException)
        {
            // body non JSON: si usa il testo grezzo
        }
        return Trim(text, 500);
    }

    private async Task<HaproxyConfigResult> RunTransactionAsync(
        string version,
        int configVersion,
        IReadOnlyList<(HttpMethod Method, string Path, object? Body)> operations,
        CancellationToken ct)
    {
        string? transactionId = null;
        try
        {
            var created = await SendJsonAsync(version, HttpMethod.Post,
                $"services/haproxy/transactions?version={configVersion}",
                new { }, ct);
            transactionId = created is null ? "" : Text(created.Value, "id");
            if (transactionId.Length == 0)
                throw new InvalidOperationException(
                    "La Data Plane API non ha aperto la transazione.");
            var transaction = transactionId;
            foreach (var (method, path, body) in operations)
                await SendJsonAsync(version, method,
                    OperationTarget(version, path, configVersion, transaction),
                    body, ct);
            return await CommitAsync(version, configVersion, transaction, ct);
        }
        catch
        {
            if (!string.IsNullOrEmpty(transactionId))
                await TryDeleteTransactionAsync(version, transactionId);
            throw;
        }
    }

    private async Task<HaproxyConfigResult> CommitAsync(
        string version,
        int configVersion,
        string transactionId,
        CancellationToken ct)
    {
        using var content = new ByteArrayContent(
            JsonSerializer.SerializeToUtf8Bytes(new { }));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await http.PutAsync(
            $"{version}/services/haproxy/transactions/{Uri.EscapeDataString(transactionId)}?version={configVersion}",
            content, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Data Plane API HTTP {(int)response.StatusCode} nel commit: " +
                Trim(text, 300));
        var reloadId = response.Headers.TryGetValues("Reload-ID", out var values)
            ? values.FirstOrDefault()
            : null;
        if (string.IsNullOrEmpty(reloadId))
            return new HaproxyConfigResult(null, "committed");
        var status = await WaitReloadAsync(version, reloadId, ct);
        return new HaproxyConfigResult(reloadId, status);
    }

    private async Task<string> WaitReloadAsync(
        string version, string reloadId, CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(reloadId);
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var root = await GetJsonAsync(version,
                $"services/haproxy/reloads/{encoded}", ct);
            if (root is not null)
            {
                var status = Text(root.Value, "status").ToLowerInvariant();
                if (status == "succeeded") return status;
                if (status == "failed")
                    throw new HttpRequestException(
                        "Reload HAProxy fallito: " +
                        Trim(Text(root.Value, "response"), 300));
            }
            await Task.Delay(750, ct);
        }
        throw new HttpRequestException(
            $"Reload HAProxy {reloadId} non completato entro il timeout.");
    }

    private async Task TryDeleteTransactionAsync(string version, string transactionId)
    {
        try
        {
            using var response = await http.DeleteAsync(
                $"{version}/services/haproxy/transactions/{Uri.EscapeDataString(transactionId)}",
                CancellationToken.None);
        }
        catch (Exception)
        {
            // best effort: the transaction expires on its own
        }
    }

    private static string? DefaultsFrom(List<JsonElement> defaults, string? mode)
    {
        string? first = null;
        foreach (var item in defaults)
        {
            var name = Text(item, "name");
            if (name.Length == 0) continue;
            first ??= name;
            if (mode is not null &&
                string.Equals(Text(item, "mode"), mode,
                    StringComparison.OrdinalIgnoreCase))
                return name;
        }
        return first;
    }

    private static string UniqueAclName(string host, HashSet<string> existing)
    {
        var baseName = "h_" + Slug(host);
        if (baseName.Length > 60) baseName = baseName[..60];
        if (!existing.Contains(baseName)) return baseName;
        for (var suffix = 2; suffix < 100; suffix++)
        {
            var tail = "_" + suffix;
            var candidate = baseName.Length + tail.Length <= 60
                ? baseName + tail
                : baseName[..(60 - tail.Length)] + tail;
            if (!existing.Contains(candidate)) return candidate;
        }
        throw Guard.Unprocessable("Impossibile generare un nome ACL univoco.");
    }

    private static string Slug(string value)
    {
        var slug = Regex.Replace(value.ToLowerInvariant(), "[^a-z0-9_-]+", "_")
            .Trim('_');
        return slug.Length == 0 ? "host" : slug;
    }

    private static List<string> ParseHostValues(string value)
    {
        var match = Regex.Match(value, @"^-m\s+str\s+(.+)$",
            RegexOptions.IgnoreCase);
        if (!match.Success) return [];
        return match.Groups[1].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int IndexOf(JsonElement element, int fallback) =>
        element.TryGetProperty("index", out var value) &&
        value.TryGetInt32(out var index)
            ? index
            : fallback;

    private static (string? Address, int? Port) ParseBind(string value)
    {
        var text = value.Trim();
        string address;
        string portText;
        if (text.StartsWith('['))
        {
            var end = text.IndexOf(']');
            if (end <= 0 || end + 1 >= text.Length || text[end + 1] != ':')
                throw Guard.Unprocessable("Bind non valido (esempio [::]:443).");
            address = text[1..end];
            portText = text[(end + 2)..];
        }
        else
        {
            var colon = text.LastIndexOf(':');
            if (colon < 0)
                throw Guard.Unprocessable(
                    "Bind non valido (esempio :443 o 0.0.0.0:443).");
            address = text[..colon];
            portText = text[(colon + 1)..];
        }
        if (!int.TryParse(portText, out var port))
            throw Guard.Unprocessable("Porta del Bind non valida.");
        Guard.Port(port, "Bind");
        if (address.Length > 0 && !BindAddressPattern.IsMatch(address))
            throw Guard.Unprocessable("Indirizzo del Bind non valido.");
        return (address.Length == 0 ? null : address, port);
    }

    private static bool BindConflicts(string? address, int port, JsonElement bind)
    {
        var bindPort = Text(bind, "port");
        if (!int.TryParse(bindPort, out var start)) return false;
        var rangeEnd = Text(bind, "port-range-end");
        var end = int.TryParse(rangeEnd, out var parsedEnd) ? parsedEnd : start;
        if (port < start || port > end) return false;
        var existing = Text(bind, "address");
        return IsWildcardAddress(address) || IsWildcardAddress(existing) ||
               string.Equals(address, existing, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWildcardAddress(string? address) =>
        string.IsNullOrWhiteSpace(address) || address is "0.0.0.0" or "::" or "*";

    private static string Name(string? value, string field)
    {
        var text = Guard.Text(value, field, 60);
        if (!NamePattern.IsMatch(text))
            throw Guard.Unprocessable(
                $"{field} non valido (lettere, numeri, punto, trattino, underscore).");
        return text;
    }

    private static string Mode(string value)
    {
        var mode = value.Trim().ToLowerInvariant();
        if (mode is not ("http" or "tcp"))
            throw Guard.Unprocessable("Mode ammesso: http, tcp.");
        return mode;
    }

    private static string Balance(string? value)
    {
        var balance = (value ?? "").Trim().ToLowerInvariant();
        if (balance is not ("roundrobin" or "static-rr" or "leastconn" or "first" or "source" or "random"))
            throw Guard.Unprocessable(
                "Balance ammesso: roundrobin, static-rr, leastconn, first, source, random.");
        return balance;
    }

    private static string? OptionalBalance(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : Balance(value);

    private sealed record ConfigPlan(
        string FrontendName,
        bool NewFrontend,
        string? FrontendMode,
        string? BindAddress,
        int? BindPort,
        string BackendName,
        bool NewBackend,
        string? BackendMode,
        string? ServerName,
        string? ServerAddress,
        int? ServerPort,
        string? Host,
        string? Path,
        bool BindSsl,
        string? SslCertificate,
        string? Alpn)
    {
        public static ConfigPlan Validate(HaproxyConfigInput input)
        {
            var frontend = Name(input.FrontendName, "FrontendName");
            var backend = Name(input.BackendName, "BackendName");
            var frontendMode = input.FrontendMode is null
                ? null
                : Mode(input.FrontendMode);
            if (input.NewFrontend && frontendMode is null)
                throw Guard.Unprocessable(
                    "FrontendMode è obbligatorio per un frontend nuovo.");
            var backendMode = input.BackendMode is null
                ? null
                : Mode(input.BackendMode);
            if (input.NewBackend && backendMode is null)
                throw Guard.Unprocessable(
                    "BackendMode è obbligatorio per un backend nuovo.");

            string? bindAddress = null;
            int? bindPort = null;
            if (input.NewFrontend && string.IsNullOrWhiteSpace(input.Bind))
                throw Guard.Unprocessable(
                    "Bind è obbligatorio per un frontend nuovo.");
            if (!string.IsNullOrWhiteSpace(input.Bind))
                (bindAddress, bindPort) = ParseBind(input.Bind);

            var sslCertificate = string.IsNullOrWhiteSpace(input.SslCertificate)
                ? null
                : input.SslCertificate.Trim();
            var alpn = string.IsNullOrWhiteSpace(input.Alpn)
                ? null
                : input.Alpn.Trim();
            if (input.BindSsl && sslCertificate is null)
                throw Guard.Unprocessable(
                    "SslCertificate è obbligatorio per un bind SSL.");
            if (!input.NewFrontend &&
                (input.BindSsl || sslCertificate is not null || alpn is not null))
                throw Guard.Unprocessable(
                    "SSL/ALPN si applicano solo a un frontend nuovo.");
            if (!input.BindSsl && (sslCertificate is not null || alpn is not null))
                throw Guard.Unprocessable(
                    "SslCertificate/Alpn richiedono SSL.");

            string? host = null;
            string? path = null;
            if (!string.IsNullOrWhiteSpace(input.Host))
            {
                host = input.Host.Trim().ToLowerInvariant();
                if (!HostPattern.IsMatch(host))
                    throw Guard.Unprocessable("Host non valido.");
            }
            if (host is not null)
            {
                path = string.IsNullOrWhiteSpace(input.Path)
                    ? "/"
                    : input.Path.Trim();
                if (!path.StartsWith('/') || path.Length > 255 ||
                    path.Any(char.IsWhiteSpace) || path.Contains('}'))
                    throw Guard.Unprocessable(
                        "Path non valido: deve iniziare con /.");
            }
            else if (!string.IsNullOrWhiteSpace(input.Path))
            {
                throw Guard.Unprocessable("Path richiede Host.");
            }
            if (frontendMode == "tcp" && host is not null)
                throw Guard.Unprocessable(
                    "Un frontend tcp non supporta host/path.");

            string? serverName = null;
            string? serverAddress = null;
            int? serverPort = null;
            if (input.NewBackend)
            {
                serverAddress = (input.ServerAddress ?? "").Trim();
                if (!ServerAddressPattern.IsMatch(serverAddress))
                    throw Guard.Unprocessable(
                        "ServerAddress obbligatorio e valido per un backend nuovo.");
                serverPort = Guard.Port(input.ServerPort ?? 0, "ServerPort");
                serverName = string.IsNullOrWhiteSpace(input.ServerName)
                    ? "srv_" + Slug(backend)
                    : Name(input.ServerName, "ServerName");
            }

            return new ConfigPlan(frontend, input.NewFrontend, frontendMode,
                bindAddress, bindPort, backend, input.NewBackend, backendMode,
                serverName, serverAddress, serverPort, host, path,
                input.BindSsl, sslCertificate, alpn);
        }
    }

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        if (ssh is not null) await ssh.DisposeAsync();
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : value.ToString()
            : "";

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..max];
}

public sealed class HaproxyClientFactory(
    ISshConnector ssh,
    CredentialCipher cipher,
    IConfiguration configuration)
{
    /// <summary>
    /// Client timeout for the Data Plane API. Configurable so a test can set a
    /// short one instead of waiting ten seconds for a deliberate timeout.
    /// </summary>
    private TimeSpan ClientTimeout => TimeSpan.FromSeconds(
        configuration.GetValue("Haproxy:ClientTimeoutSeconds", 10));

    public async Task<HaproxyClient> CreateAsync(
        HaproxyInstance instance,
        Server server,
        CancellationToken ct)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = ClientTimeout
        };
        ConfigureTls(handler, instance);
        ISshSession? session = null;
        if (string.Equals(instance.Transport, "SshForward",
                StringComparison.OrdinalIgnoreCase))
        {
            session = await ssh.ConnectAsync(server, ct);
            handler.ConnectCallback = async (_, token) =>
                await session.OpenForwardAsync(
                    instance.ApiHost, instance.ApiPort, token);
        }
        else if (string.Equals(instance.Transport, "Direct",
                     StringComparison.OrdinalIgnoreCase))
        {
            if (new Uri(instance.BaseUrl).Scheme == Uri.UriSchemeHttps)
                handler.ConnectCallback = HaproxyUrlRules.DirectConnect(server);
        }
        else
        {
            throw new ApiException(StatusCodes.Status422UnprocessableEntity,
                "haproxy_transport_unsupported", "Trasporto non supportato.");
        }

        var password = Decrypt(instance.EncryptedPassword,
            instance.PasswordKeyVersion);
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(instance.BaseUrl.TrimEnd('/') + "/"),
            Timeout = ClientTimeout,
            MaxResponseContentBufferSize = 16 * 1024 * 1024
        };
        if (!string.IsNullOrEmpty(instance.Username) || password.Length > 0)
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                $"{instance.Username ?? ""}:{password}"));
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", token);
        }
        return new HaproxyClient(client, instance, session);
    }

    private string Decrypt(string? ciphertext, int? keyVersion)
    {
        if (string.IsNullOrEmpty(ciphertext)) return "";
        if (keyVersion is null)
            throw new InvalidOperationException(
                "Versione chiave della password Data Plane API mancante.");
        return cipher.Decrypt(ciphertext, keyVersion.Value);
    }

    private static void ConfigureTls(
        SocketsHttpHandler handler,
        HaproxyInstance instance)
    {
        var ca = new X509Certificate2Collection();
        if (!string.IsNullOrWhiteSpace(instance.CaPem))
            ca.ImportFromPem(instance.CaPem);
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
            {
                if (cert is null ||
                    (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                    return false;
                if (ca.Count == 0) return instance.AllowSelfSigned;
                if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
                    return false;
                using var custom = new X509Chain();
                custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                custom.ChainPolicy.CustomTrustStore.AddRange(ca);
                if (chain is not null)
                    foreach (var element in chain.ChainElements)
                        custom.ChainPolicy.ExtraStore.Add(element.Certificate);
                custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return custom.Build(new X509Certificate2(cert));
            }
        };
    }
}
