using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Xunit.Abstractions;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Runs against the disposable HAProxy 3.2 / Data Plane API 3.2.20 stack in
/// tools/haproxy-test. Skipped when HAPROXY_TEST_URL is not set.
/// </summary>
public sealed class HaproxyLiveFactAttribute : FactAttribute
{
    public HaproxyLiveFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("HAPROXY_TEST_URL")))
            Skip = "HAPROXY_TEST_URL non impostata";
    }
}

/// <summary>
/// Shares one live HAProxy and reloads it, so the tests must not run in
/// parallel: a concurrent reload leaves the stats socket in a state where the
/// Data Plane API panics with a 500.
/// </summary>
[CollectionDefinition("haproxy-live", DisableParallelization = true)]
public sealed class HaproxyLiveCollection
{
}

[Collection("haproxy-live")]
public sealed class HaproxyDataPlaneTests
{
    private readonly ITestOutputHelper _output;

    public HaproxyDataPlaneTests(ITestOutputHelper output) => _output = output;

    [HaproxyLiveFact]
    public async Task Client_applies_and_deletes_a_route_preserving_fixture_directives()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";

        using var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url!, ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var configuration = await client.ReadConfigurationAsync(
            CancellationToken.None);
        Assert.Contains(configuration.Frontends, item =>
            item.GetProperty("name").GetString() == "fe_onestep_https");
        Assert.Contains(configuration.Backends, item =>
            item.GetProperty("name").GetString() == "be_onestep_portal");
        Assert.Contains("http-request normalize-uri path-merge-slashes",
            configuration.Raw);

        var refresh = await client.RefreshAsync(CancellationToken.None);
        var configuredServer = Assert.Single(refresh.Servers,
            item => item.Server.StartsWith("onestep-portal"));
        Assert.True(configuredServer.Configured);

        var host = $"it-{Guid.NewGuid():N}.example";
        var input = new HaproxyConfigInput(
            "fe_onestep_https", false, null, null,
            "be_onestep_portal", false, null,
            null, null, null,
            host, "/");

        var applied = await client.ApplyConfigAsync(input, CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Equal("succeeded", applied.Status);

        var reloadsAfterApply = await client.ReadConfigurationAsync(
            CancellationToken.None);
        Assert.NotEmpty(reloadsAfterApply.Reloads);

        var rawAfterCreate = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.Contains("http-request normalize-uri path-merge-slashes",
            rawAfterCreate);
        Assert.Contains(host, rawAfterCreate);
        Assert.Contains("default_backend be_onestep_portal", rawAfterCreate);

        var deleted = await client.DeleteRouteAsync(
            "fe_onestep_https", host, "/", "be_onestep_portal",
            CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Equal("succeeded", deleted.Status);

        var rawAfterDelete = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.DoesNotContain(host, rawAfterDelete);
        Assert.Contains("http-request normalize-uri path-merge-slashes",
            rawAfterDelete);
        Assert.Contains("http-check send meth GET uri /health",
            rawAfterDelete);

        var conflict = new HaproxyConfigInput(
            "fe_conflict_test", true, "http", ":8443",
            "be_conflict_test", true, "http",
            "srv_conflict", "127.0.0.1", 51010,
            "conflict.example", "/");
        var conflictVersion = await CurrentVersionAsync(client);
        await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyConfigAsync(conflict, CancellationToken.None, conflictVersion));
    }


    [HaproxyLiveFact]
    public async Task Client_previews_a_route_without_changing_the_version()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";
        using var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url!, ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var before = await client.ReadConfigurationAsync(CancellationToken.None);
        var host = $"preview-{Guid.NewGuid():N}.example";
        var preview = await client.PreviewConfigAsync(
            new HaproxyConfigInput(
                "fe_onestep_https", false, null, null,
                "be_onestep_portal", false, null, null, null, null, host, "/"),
            CancellationToken.None,
            await CurrentVersionAsync(client));

        Assert.Contains(host, preview.AfterRaw);
        var after = await client.ReadConfigurationAsync(CancellationToken.None);
        Assert.Equal(before.ConfigurationVersion, after.ConfigurationVersion);
        Assert.DoesNotContain(host, after.Raw);
    }

    [HaproxyLiveFact]
    public async Task Client_creates_and_deletes_a_bind_preserving_fixture_directives()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";

        using var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url!, ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        try
        {
            await client.DeleteBindAsync(
                "fe_onestep_https", "bind_19443", CancellationToken.None, await CurrentVersionAsync(client));
        }
        catch (ApiException)
        {
            // bind assente: nessuna pulizia necessaria
        }

        var created = await client.CreateBindAsync(
            "fe_onestep_https",
            new HaproxyBindInput(null, 19443, false, null, null),
            CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Equal("succeeded", created.Status);

        var rawAfterCreate = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.Contains(":19443", rawAfterCreate);
        Assert.Contains("http-request normalize-uri path-merge-slashes",
            rawAfterCreate);

        var updated = await client.UpdateBindAsync(
            "fe_onestep_https", "bind_19443",
            new HaproxyBindInput(null, 19444, false, null, null),
            CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Equal("succeeded", updated.Status);
        var rawAfterUpdate = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.Contains(":19444", rawAfterUpdate);
        Assert.Contains("http-request normalize-uri path-merge-slashes",
            rawAfterUpdate);

        var deleted = await client.DeleteBindAsync(
            "fe_onestep_https", "bind_19443", CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Equal("succeeded", deleted.Status);

        var rawAfterDelete = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.DoesNotContain(":19443", rawAfterDelete);
        Assert.Contains("http-request normalize-uri path-merge-slashes",
            rawAfterDelete);
        Assert.Contains("http-check send meth GET uri /health",
            rawAfterDelete);
        Assert.Contains("8443", rawAfterDelete);
    }

    [HaproxyLiveFact]
    public async Task Client_reads_validates_and_applies_raw_configuration()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";

        using var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url!, ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var raw = (await client.GetRawConfigurationAsync(
            CancellationToken.None)).Raw;
        Assert.Contains("normalize-uri path-merge-slashes", raw);

        await client.ValidateRawConfigurationAsync(raw, CancellationToken.None);

        var invalid = raw.Replace(
            "normalize-uri path-merge-slashes", "normalize-uri bogus-normalizer",
            StringComparison.Ordinal);
        Assert.NotEqual(raw, invalid);
        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            client.ValidateRawConfigurationAsync(invalid, CancellationToken.None));
        Assert.Contains("unknown normalizer", exception.Message);
        Assert.Matches(@"\d+", exception.Message);

        // Config identica a quella in esecuzione: la Data Plane API risponde 201
        // senza Reload-ID (nessun reload), altrimenti 202 + Reload-ID.
        var applied = await client.ApplyRawConfigurationAsync(
            raw, CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Contains(applied.Status, new[] { "succeeded", "applied" });

        var after = (await client.GetRawConfigurationAsync(
            CancellationToken.None)).Raw;
        Assert.Contains("normalize-uri path-merge-slashes", after);
    }

    [HaproxyLiveFact]
    public async Task Client_updates_server_and_health_check_of_a_dedicated_backend()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";

        using var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url!, ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var frontend = $"fe_phase5_{suffix}";
        var backend = $"be_phase5_{suffix}";
        var server = $"srv_phase5_{suffix}";
        var port = Random.Shared.Next(20000, 30000);
        var updatedPort = port + 1;

        await client.ApplyConfigAsync(new HaproxyConfigInput(
            frontend, true, "http", $":{port}",
            backend, true, "http",
            server, "127.0.0.1", port,
            "phase5.example", "/"), CancellationToken.None, await CurrentVersionAsync(client));

        var updatedServer = await client.UpdateServerAsync(
            backend, server,
            new HaproxyServerInput(server, "127.0.0.1", updatedPort, true, null, false),
            CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Equal("succeeded", updatedServer.Status);
        var rawAfterServerUpdate = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.Contains(updatedPort.ToString(), rawAfterServerUpdate);

        var healthCheck = await client.UpdateHealthCheckAsync(
            backend,
            new HaproxyHealthCheckInput(
                "http", "GET", "/health", "phase5.example", "200"),
            CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Equal("succeeded", healthCheck.Status);
        var rawAfterHealthCheck = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.Contains("option httpchk", rawAfterHealthCheck);
        Assert.Contains("http-check send", rawAfterHealthCheck);
        Assert.Contains("http-check expect", rawAfterHealthCheck);

        var deleted = await client.DeleteServerAsync(
            backend, server, CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Equal("succeeded", deleted.Status);
        var rawAfterDelete = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.DoesNotContain(updatedPort.ToString(), rawAfterDelete);

        var cleared = await client.UpdateHealthCheckAsync(
            backend,
            new HaproxyHealthCheckInput("none", null, null, null, null),
            CancellationToken.None, await CurrentVersionAsync(client));
        Assert.Equal("succeeded", cleared.Status);
        var backendJson = await http.GetFromJsonAsync<JsonElement>(
            $"/v3/services/haproxy/configuration/backends/{backend}");
        Assert.False(backendJson.TryGetProperty("adv_check", out _));
        var checks = await http.GetStringAsync(
            $"/v3/services/haproxy/configuration/backends/{backend}/http_checks");
        Assert.Equal("[]", checks.Trim());
    }

    [HaproxyLiveFact]
    public async Task Client_rejects_a_stale_version_and_accepts_the_same_apply_once()
    {
        var (client, http) = await CreateClientAsync();
        var raw = (await client.GetRawConfigurationAsync(
            CancellationToken.None)).Raw;
        var baseline = StripHash(raw);
        var version = await CurrentVersionAsync(client);

        // Drift: la versione attesa non è più quella del nodo.
        var stale = await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyRawConfigurationAsync(raw, CancellationToken.None,
                version - 1));
        Assert.Contains("configurazione", stale.Message,
            StringComparison.OrdinalIgnoreCase);

        // Primo apply: consuma la versione.
        var applied = await client.ApplyRawConfigurationAsync(
            raw, CancellationToken.None, version);
        Assert.Contains(applied.Status, new[] { "succeeded", "applied" });

        // Secondo apply con la stessa versione di base: rifiutato, nessuna
        // scrittura. È il doppio apply che il claim del piano deve impedire.
        var current = await CurrentVersionAsync(client);
        Assert.NotEqual(version, current);
        var repeated = await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyRawConfigurationAsync(raw, CancellationToken.None,
                version));
        Assert.Contains("configurazione", repeated.Message,
            StringComparison.OrdinalIgnoreCase);
        var after = StripHash((await client.GetRawConfigurationAsync(
            CancellationToken.None)).Raw);
        Assert.Equal(baseline, after);
        await WaitHealthyAsync(http);
    }

    [HaproxyLiveFact]
    public async Task Client_rolls_the_raw_configuration_back_to_the_snapshot()
    {
        var (client, http) = await CreateClientAsync();
        var before = await client.GetRawConfigurationAsync(
            CancellationToken.None);
        var baseline = StripHash(before.Raw);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var host = $"rollback-{suffix}.example";
        var changed = baseline.Replace(
            "default_backend be_onestep_portal",
            $"default_backend be_onestep_portal\n\thttp-request set-header X-Rollback {host}",
            StringComparison.Ordinal);
        Assert.NotEqual(baseline, changed);

        var applied = await client.ApplyRawConfigurationAsync(
            changed, CancellationToken.None, before.ConfigurationVersion ?? 0);
        Assert.Contains(applied.Status, new[] { "succeeded", "applied" });
        var live = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.Contains(host, live);

        // Il rollback riusa lo snapshot pre-apply, marker compresi: sono la
        // versione che la Data Plane API usa come base.
        var current = await CurrentVersionAsync(client);
        var rolledBack = await client.ApplyRawConfigurationAsync(
            before.Raw, CancellationToken.None, current);
        Assert.Contains(rolledBack.Status, new[] { "succeeded", "applied" });
        var restored = StripHash(await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw"));
        Assert.DoesNotContain(host, restored);
        Assert.Equal(baseline, restored);

        // Due reload reali: attendere che la stats socket torni disponibile,
        // altrimenti i test successivi trovano la stats API in 500.
        await WaitHealthyAsync(http);
    }

    [HaproxyLiveFact]
    public async Task Client_renames_a_server_in_place()
    {
        var (client, http) = await CreateClientAsync();
        var before = await client.GetRawConfigurationAsync(CancellationToken.None);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var frontend = $"fe_srvrename_{suffix}";
        var backend = $"be_srvrename_{suffix}";
        var server = $"srv_old_{suffix}";
        var renamed = $"srv_new_{suffix}";
        var port = Random.Shared.Next(30000, 40000);
        var bodyCompleted = false;
        try
        {
            var applied = await client.ApplyConfigAsync(new HaproxyConfigInput(
                frontend, true, "http", $":{port}",
                backend, true, "http",
                server, "127.0.0.1", port,
                "rename-server.example", "/"),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", applied.Status);

            var updated = await client.UpdateServerAsync(
                backend, server,
                new HaproxyServerInput(
                    renamed, "127.0.0.1", port + 1, true, null, false),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", updated.Status);

            var raw = await http.GetStringAsync(
                "/v3/services/haproxy/configuration/raw");
            Assert.Contains($"server {renamed} 127.0.0.1:{port + 1}", raw);
            Assert.DoesNotContain($"server {server} ", raw);
            var servers = await http.GetFromJsonAsync<JsonElement>(
                $"/v3/services/haproxy/configuration/backends/{backend}/servers");
            var names = servers.EnumerateArray()
                .Select(x => x.GetProperty("name").GetString()).ToList();
            Assert.Equal([renamed], names);
            bodyCompleted = true;
        }
        finally
        {
            try
            {
                var current = await client.GetRawConfigurationAsync(
                    CancellationToken.None);
                await client.ApplyRawConfigurationAsync(before.Raw,
                    CancellationToken.None, current.ConfigurationVersion ?? 0);
                await WaitHealthyAsync(http);
            }
            catch (Exception exception) when (!bodyCompleted)
            {
                _output.WriteLine(
                    $"Cleanup del test fallito su {backend}: {exception.Message}");
            }
        }
    }

    [HaproxyLiveFact]
    public async Task Client_renames_a_backend_preserving_servers_checks_and_references()
    {
        var (client, http) = await CreateClientAsync();
        var before = await client.GetRawConfigurationAsync(CancellationToken.None);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var frontend = $"fe_brename_{suffix}";
        var backend = $"be_brename_old_{suffix}";
        var renamed = $"be_brename_new_{suffix}";
        var server = $"srv_brename_{suffix}";
        var port = Random.Shared.Next(30000, 40000);
        var bodyCompleted = false;
        try
        {
            var applied = await client.ApplyConfigAsync(new HaproxyConfigInput(
                frontend, true, "http", $":{port}",
                backend, true, "http",
                server, "127.0.0.1", port,
                $"brename-a-{suffix}.example", "/"),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", applied.Status);
            var rule = await client.ApplyConfigAsync(new HaproxyConfigInput(
                frontend, false, null, null,
                backend, false, null,
                null, null, null,
                $"brename-b-{suffix}.example", "/"),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", rule.Status);
            var check = await client.UpdateHealthCheckAsync(backend,
                new HaproxyHealthCheckInput("http", "GET", "/health",
                    $"brename-a-{suffix}.example", "200"),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", check.Status);
            var rawBeforeRename = await http.GetStringAsync(
                "/v3/services/haproxy/configuration/raw");
            Assert.Contains($"use_backend {backend}", rawBeforeRename);

            var result = await client.RenameBackendAsync(
                backend, new HaproxyBackendRenameInput(renamed),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", result.Status);

            var raw = await http.GetStringAsync(
                "/v3/services/haproxy/configuration/raw");
            Assert.DoesNotContain(backend, raw);
            Assert.Contains($"backend {renamed}", raw);
            Assert.Contains($"default_backend {renamed}", raw);
            Assert.Contains($"use_backend {renamed}", raw);
            Assert.Contains($"server {server} 127.0.0.1:{port}", raw);
            Assert.Contains("http-check send", raw);
            var backends = await http.GetFromJsonAsync<JsonElement>(
                "/v3/services/haproxy/configuration/backends");
            var names = backends.EnumerateArray()
                .Select(x => x.GetProperty("name").GetString()).ToList();
            Assert.Contains(renamed, names);
            Assert.DoesNotContain(backend, names);
            bodyCompleted = true;
        }
        finally
        {
            try
            {
                var current = await client.GetRawConfigurationAsync(
                    CancellationToken.None);
                await client.ApplyRawConfigurationAsync(before.Raw,
                    CancellationToken.None, current.ConfigurationVersion ?? 0);
                await WaitHealthyAsync(http);
            }
            catch (Exception exception) when (!bodyCompleted)
            {
                _output.WriteLine(
                    $"Cleanup del test fallito su {backend}: {exception.Message}");
            }
        }
    }

    [HaproxyLiveFact]
    public async Task Client_sets_server_tls_and_backend_advanced_fields()
    {
        var (client, http) = await CreateClientAsync();
        var before = await client.GetRawConfigurationAsync(CancellationToken.None);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var backend = $"be_adv_{suffix}";
        var server = $"srv_adv_{suffix}";
        var port = Random.Shared.Next(30000, 40000);
        var bodyCompleted = false;
        try
        {
            var created = await client.CreateBackendAsync(
                new HaproxyBackendCreateInput(
                    backend, "http", "leastconn", 3000, 5000, 60000, true),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", created.Status);
            var withServer = await client.CreateServerAsync(backend,
                new HaproxyServerInput(
                    server, "127.0.0.1", port, true, null, false,
                    true, "none", "str(adv.example)"),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", withServer.Status);

            var raw = await http.GetStringAsync(
                "/v3/services/haproxy/configuration/raw");
            var block = BackendBlock(raw, backend);
            Assert.Contains("option forwardfor", block);
            Assert.Contains("timeout connect 3s", block);
            Assert.Contains("timeout server 5s", block);
            Assert.Contains("timeout tunnel 1m", block);
            Assert.Contains(
                $"server {server} 127.0.0.1:{port} no-backup check ssl sni str(adv.example) verify none",
                block);

            var badVersion = await CurrentVersionAsync(client);
            var noSsl = await Assert.ThrowsAsync<ApiException>(() =>
                client.CreateServerAsync(backend,
                    new HaproxyServerInput(
                        $"srv_bad_{suffix}", "127.0.0.1", port + 5, true, null,
                        false, false, "none", ""),
                    CancellationToken.None, badVersion));
            Assert.Contains("Verify", noSsl.Message);

            var forwardVersion = await CurrentVersionAsync(client);
            var tcpForward = await Assert.ThrowsAsync<ApiException>(() =>
                client.UpdateBackendAsync(backend,
                    new HaproxyBackendUpdateInput("tcp", null, null, null, null,
                        true),
                    CancellationToken.None, forwardVersion));
            Assert.Contains("forwardfor", tcpForward.Message);

            var updatedServer = await client.UpdateServerAsync(backend, server,
                new HaproxyServerInput(
                    server, "127.0.0.1", port + 1, true, null, false,
                    false, "", ""),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", updatedServer.Status);
            var rawAfter = await http.GetStringAsync(
                "/v3/services/haproxy/configuration/raw");
            var blockAfter = BackendBlock(rawAfter, backend);
            var serverLine = blockAfter.Split('\n')
                .Single(x => x.TrimStart().StartsWith($"server {server} ",
                    StringComparison.Ordinal));
            Assert.Contains($"127.0.0.1:{port + 1}", serverLine);
            Assert.DoesNotContain(" ssl", serverLine);
            Assert.DoesNotContain("verify", serverLine);
            Assert.DoesNotContain("sni", serverLine);

            var updatedBackend = await client.UpdateBackendAsync(backend,
                new HaproxyBackendUpdateInput("http", null, 0, 0, 0, false),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Equal("succeeded", updatedBackend.Status);
            var rawCleared = await http.GetStringAsync(
                "/v3/services/haproxy/configuration/raw");
            var blockCleared = BackendBlock(rawCleared, backend);
            Assert.DoesNotContain("timeout connect", blockCleared);
            Assert.DoesNotContain("timeout server", blockCleared);
            Assert.DoesNotContain("timeout tunnel", blockCleared);
            Assert.DoesNotContain("option forwardfor", blockCleared);
            bodyCompleted = true;
        }
        finally
        {
            try
            {
                var current = await client.GetRawConfigurationAsync(
                    CancellationToken.None);
                await client.ApplyRawConfigurationAsync(before.Raw,
                    CancellationToken.None, current.ConfigurationVersion ?? 0);
                await WaitHealthyAsync(http);
            }
            catch (Exception exception) when (!bodyCompleted)
            {
                _output.WriteLine(
                    $"Cleanup del test fallito su {backend}: {exception.Message}");
            }
        }
    }

    private static string BackendBlock(string raw, string backend)
    {
        var lines = raw.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, line =>
            line == $"backend {backend}" ||
            line.StartsWith($"backend {backend} ", StringComparison.Ordinal));
        if (start < 0) return "";
        var end = start + 1;
        while (end < lines.Length && lines[end].Length > 0) end++;
        return string.Join('\n', lines[start..end]);
    }

    private static async Task WaitHealthyAsync(HttpClient http)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            using var response = await http.GetAsync(
                "/v3/services/haproxy/stats/native");
            if (response.IsSuccessStatusCode) return;
            if (DateTime.UtcNow >= deadline)
                throw new InvalidOperationException(
                    "HAProxy non è tornato sano dopo il reload: HTTP " +
                    (int)response.StatusCode);
            await Task.Delay(TimeSpan.FromMilliseconds(300));
        }
    }

    /// <summary>
    /// The Data Plane API rewrites its own `# _md5hash` and `# _version`
    /// headers on every write, so they cannot take part in a content compare.
    /// </summary>
    private static string StripHash(string raw) =>
        string.Join('\n', raw.Split('\n')
            .Where(x => !x.StartsWith("# _md5hash=", StringComparison.Ordinal) &&
                        !x.StartsWith("# _version=", StringComparison.Ordinal)));

    private static async Task<(HaproxyClient Client, HttpClient Http)>
        CreateClientAsync()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";
        var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url!, ApiVersion = "v3" };
        var client = new HaproxyClient(http, instance);
        return (client, http);
    }

    /// <summary>
    /// A backend created outside the plan flow, given a server and then deleted,
    /// leaves the appliance as it found it. Uses its own dedicated names so a
    /// failure cannot touch the fixtures the other live tests rely on.
    /// </summary>
    [HaproxyLiveFact]
    public async Task Client_creates_a_backend_with_a_server_and_deletes_it()
    {
        var (client, http) = await CreateClientAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var backend = $"be_crud_{suffix}";
        var server = $"srv_crud_{suffix}";
        var frontend = $"fe_crud_{suffix}";
        var bodyCompleted = false;

        try
        {
            var created = await client.CreateBackendAsync(
                new HaproxyBackendCreateInput(backend, "http", "leastconn"),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Contains(created.Status, new[] { "succeeded", "applied" });

            var raw = await http.GetStringAsync(
                "/v3/services/haproxy/configuration/raw");
            Assert.Contains($"backend {backend}", raw);
            Assert.Contains("balance leastconn", raw);

            var withServer = await client.CreateServerAsync(
                backend,
                new HaproxyServerInput(server, "127.0.0.1", 19999, true, null,
                    false),
                CancellationToken.None, await CurrentVersionAsync(client));
            Assert.Contains(withServer.Status,
                new[] { "succeeded", "applied" });

            // Referenced by a default_backend: the delete must refuse and say why.
            var rawWithDefault = (await client.GetRawConfigurationAsync(
                CancellationToken.None)).Raw;
            var bound = rawWithDefault + $"\nfrontend {frontend}\n" +
                        "    bind :19555\n" +
                        $"    default_backend {backend}\n";
            var applied = await client.ApplyRawConfigurationAsync(
                bound, CancellationToken.None,
                await CurrentVersionAsync(client));
            Assert.Contains(applied.Status, new[] { "succeeded", "applied" });

            var inUse = await Assert.ThrowsAsync<ApiException>(async () =>
                await client.DeleteBackendAsync(backend, CancellationToken.None,
                    await CurrentVersionAsync(client)));
            Assert.Equal(409, inUse.StatusCode);
            Assert.Equal("backend_in_use", inUse.Code);
            Assert.Contains(frontend, inUse.Message);
            Assert.Contains("default_backend", inUse.Message);

            // Remove the reference again (the raw snapshot drops the frontend, its
            // bind and the backend's server together), then the backend goes too.
            await client.ApplyRawConfigurationAsync(
                rawWithDefault, CancellationToken.None,
                await CurrentVersionAsync(client));
            var deleted = await client.DeleteBackendAsync(
                backend, CancellationToken.None,
                await CurrentVersionAsync(client));
            Assert.Contains(deleted.Status, new[] { "succeeded", "applied" });

            var after = await http.GetStringAsync(
                "/v3/services/haproxy/configuration/raw");
            Assert.DoesNotContain(backend, after);
            Assert.DoesNotContain(frontend, after);
            await WaitHealthyAsync(http);
            bodyCompleted = true;
        }
        finally
        {
            // A failed body used to leave the dedicated backend, its server and the
            // frontend the test created via raw on the appliance. The cleanup
            // removes all of them; when the body already failed, a cleanup error
            // must not hide the original one, so it is only written to the test
            // output.
            await CleanupAsync(client, frontend, backend, bodyCompleted);
        }
    }

    /// <summary>
    /// Removes what the live test created, if it is still there: the dedicated
    /// frontend goes through the raw configuration, the backend (and its servers)
    /// through the backend delete. A failing cleanup fails the test when the body
    /// succeeded and is only written out when the body already failed.
    /// </summary>
    private async Task CleanupAsync(
        HaproxyClient client, string frontend, string backend, bool bodyCompleted)
    {
        try
        {
            var raw = (await client.GetRawConfigurationAsync(
                CancellationToken.None)).Raw;
            if (raw.Contains($"frontend {frontend}", StringComparison.Ordinal))
            {
                // Drop the frontend block and every indented line under it.
                var lines = raw.Split('\n').ToList();
                var start = lines.FindIndex(x =>
                    x.TrimStart().StartsWith($"frontend {frontend}",
                        StringComparison.Ordinal));
                if (start >= 0)
                {
                    var end = start + 1;
                    while (end < lines.Count && (lines[end].StartsWith(" ") ||
                                                 lines[end].StartsWith("\t")))
                        end++;
                    lines.RemoveRange(start, end - start);
                }
                var cleaned = string.Join('\n', lines);
                await client.ApplyRawConfigurationAsync(cleaned,
                    CancellationToken.None, await CurrentVersionAsync(client));
            }
            if (raw.Contains($"backend {backend}", StringComparison.Ordinal))
                await client.DeleteBackendAsync(backend, CancellationToken.None,
                    await CurrentVersionAsync(client));
        }
        catch (Exception exception)
        {
            if (bodyCompleted) throw;
            _output.WriteLine(
                $"Cleanup del test fallito su {frontend}/{backend}: " +
                exception.Message);
        }
    }

    private static async Task<int> CurrentVersionAsync(HaproxyClient client) =>
        await client.GetVersionAsync(CancellationToken.None)
        ?? throw new InvalidOperationException(
            "Configuration-Version non disponibile.");
}
