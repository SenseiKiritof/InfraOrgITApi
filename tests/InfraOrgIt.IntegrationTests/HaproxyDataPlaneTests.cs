using System.Net.Http.Headers;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Runs against the disposable HAProxy 3.2 / Data Plane API 3.2.20 stack in
/// tools/haproxy-test. Skipped when HAPROXY_TEST_URL is not set.
/// </summary>
public sealed class HaproxyDataPlaneTests
{
    [Fact]
    public async Task Client_applies_and_deletes_a_route_preserving_fixture_directives()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        if (string.IsNullOrWhiteSpace(url)) return;
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";

        using var http = new HttpClient { BaseAddress = new Uri(url) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url, ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var configuration = await client.ReadConfigurationAsync(
            CancellationToken.None);
        Assert.Contains(configuration.Frontends, item =>
            item.GetProperty("name").GetString() == "fe_onestep_https");
        Assert.Contains(configuration.Backends, item =>
            item.GetProperty("name").GetString() == "be_onestep_portal");
        Assert.Contains("http-request normalize-uri path-merge-slashes",
            configuration.Raw);
        Assert.NotEmpty(configuration.Reloads);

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

        var applied = await client.ApplyConfigAsync(input, CancellationToken.None);
        Assert.Equal("succeeded", applied.Status);

        var rawAfterCreate = await http.GetStringAsync(
            "/v3/services/haproxy/configuration/raw");
        Assert.Contains("http-request normalize-uri path-merge-slashes",
            rawAfterCreate);
        Assert.Contains(host, rawAfterCreate);
        Assert.Contains("default_backend be_onestep_portal", rawAfterCreate);

        var deleted = await client.DeleteRouteAsync(
            "fe_onestep_https", host, "/", "be_onestep_portal",
            CancellationToken.None);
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
        await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyConfigAsync(conflict, CancellationToken.None));
    }
}
