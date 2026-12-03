using System.Net.Http.Json;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.Features.Monitoring;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InfraOrgIt.IntegrationTests;

public sealed class MonitoringApiTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("MonitoringApiTests");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:MySql", _connectionString);
            builder.UseSetting("Auth:SecureCookies", "false");
            builder.UseSetting("Auth:BootstrapAdminUsername", "");
            builder.UseSetting("Oidc:Issuer", "http://localhost:8080/realms/test");
            builder.UseSetting("Oidc:ClientId", "test");
            builder.UseSetting("Oidc:ClientSecret", "test");
            builder.UseSetting("Oidc:RedirectUri", "http://localhost:3000/auth/callback");
            builder.UseSetting("Frontend:BaseUrl", "http://localhost:3000");
            builder.UseSetting("ServerAccess:CurrentKeyVersion", "1");
            builder.UseSetting("ServerAccess:CredentialKeys:1", TestCredentialKey);
            builder.UseSetting("Monitoring:Enabled", "false");
        });
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Overview_aggregates_cached_snapshots_and_counts()
    {
        var seeded = await SeedServersAsync();
        var cache = _factory.Services.GetRequiredService<HostMetricsCache>();
        var now = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);

        var ok = Reading(cpu: 50, cores: 4, memUsed: 4000, memTotal: 8000,
            diskUsed: 500, diskTotal: 1000);
        cache.Set(seeded.Ok, new HostMetricSnapshot(
            seeded.Ok, now.AddMinutes(-2), ok, "Ok", [], null));

        var warning = Reading(cpu: 88, cores: 2, memUsed: 9000, memTotal: 10000,
            swapUsed: 500, swapTotal: 1000, diskUsed: 900, diskTotal: 1000);
        cache.Set(seeded.Warning, new HostMetricSnapshot(
            seeded.Warning, now.AddMinutes(-1), warning, "Warning",
            ["cpu", "memory", "swap", "disk"], null));

        cache.Set(seeded.Offline, new HostMetricSnapshot(
            seeded.Offline, now, null, "Offline", [], "Timeout"));

        using var client = await ClientForAsync("monitoring.user");

        var overview = await client.GetFromJsonAsync<JsonElement>(
            "/api/monitoring/overview");

        Assert.Equal(
            DateTime.SpecifyKind(now, DateTimeKind.Utc),
            overview.GetProperty("capturedAtUtc").GetDateTime());

        var totals = overview.GetProperty("totals");
        Assert.Equal(6, totals.GetProperty("cpuCores").GetInt32());
        Assert.Equal(3.8, totals.GetProperty("cpuCoresUsed").GetDouble(), 1);
        Assert.Equal(62.7, totals.GetProperty("cpuPercent").GetDouble(), 1);
        Assert.Equal(18000, totals.GetProperty("memoryTotalMb").GetInt64());
        Assert.Equal(13000, totals.GetProperty("memoryUsedMb").GetInt64());
        Assert.Equal(72.2, totals.GetProperty("memoryPercent").GetDouble(), 1);
        Assert.Equal(1000, totals.GetProperty("swapTotalMb").GetInt64());
        Assert.Equal(500, totals.GetProperty("swapUsedMb").GetInt64());
        Assert.Equal(50d, totals.GetProperty("swapPercent").GetDouble(), 1);
        Assert.Equal(2000d, totals.GetProperty("diskTotalGb").GetDouble(), 1);
        Assert.Equal(1400d, totals.GetProperty("diskUsedGb").GetDouble(), 1);
        Assert.Equal(70d, totals.GetProperty("diskPercent").GetDouble(), 1);
        Assert.Equal(4, totals.GetProperty("servers").GetInt32());
        Assert.Equal(2, totals.GetProperty("online").GetInt32());
        Assert.Equal(1, totals.GetProperty("warning").GetInt32());
        Assert.Equal(0, totals.GetProperty("critical").GetInt32());
        Assert.Equal(1, totals.GetProperty("offline").GetInt32());
        Assert.Equal(1, totals.GetProperty("unknown").GetInt32());

        var thresholds = overview.GetProperty("thresholds");
        Assert.Equal(80d, thresholds.GetProperty("cpuWarningPercent").GetDouble());
        Assert.Equal(95d, thresholds.GetProperty("memoryCriticalPercent").GetDouble());

        var servers = overview.GetProperty("servers").EnumerateArray().ToList();
        Assert.Equal(4, servers.Count);
        var warningServer = servers.Single(x =>
            x.GetProperty("id").GetInt32() == seeded.Warning);
        Assert.Equal("Warning", warningServer.GetProperty("status").GetString());
        Assert.Equal("10.30.0.1",
            warningServer.GetProperty("ipAddress").GetString());
        Assert.Equal("Provider / Env",
            warningServer.GetProperty("environment").GetString());
        Assert.Equal(["cpu", "memory", "swap", "disk"],
            warningServer.GetProperty("issues").EnumerateArray()
                .Select(x => x.GetString()).ToList());
        Assert.Equal(88d, warningServer.GetProperty("cpuPercent").GetDouble());

        var offlineServer = servers.Single(x =>
            x.GetProperty("id").GetInt32() == seeded.Offline);
        Assert.Equal("Offline", offlineServer.GetProperty("status").GetString());
        Assert.Equal("Timeout", offlineServer.GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null,
            offlineServer.GetProperty("cpuPercent").ValueKind);

        var unknownServer = servers.Single(x =>
            x.GetProperty("id").GetInt32() == seeded.Unknown);
        Assert.Equal("Unknown", unknownServer.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Series_aggregates_samples_per_bucket()
    {
        var seeded = await SeedServersAsync();
        var current = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);
        var first = new DateTime(current.Year, current.Month, current.Day,
            current.Hour, current.Minute, 0, DateTimeKind.Utc).AddMinutes(-3);
        var second = first.AddMinutes(1);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            db.ServerMetricSamples.AddRange(
                Sample(seeded.Ok, first, cpu: 50, cores: 4,
                    memUsed: 4000, memTotal: 8000, diskUsed: 500, diskTotal: 1000),
                Sample(seeded.Warning, first, cpu: 88, cores: 2,
                    memUsed: 9000, memTotal: 10000, diskUsed: 900, diskTotal: 1000),
                Sample(seeded.Ok, second, cpu: 50, cores: 4,
                    memUsed: 4000, memTotal: 8000, diskUsed: 500, diskTotal: 1000));
            await db.SaveChangesAsync();
        }

        using var client = await ClientForAsync("monitoring.series");

        var series = await client.GetFromJsonAsync<JsonElement>(
            "/api/monitoring/series?minutes=60");

        Assert.Equal(1, series.GetProperty("resolutionMinutes").GetInt32());
        var points = series.GetProperty("points").EnumerateArray().ToList();
        Assert.Equal(2, points.Count);

        Assert.Equal(DateTime.SpecifyKind(first, DateTimeKind.Utc),
            points[0].GetProperty("bucket").GetDateTime());
        Assert.Equal(62.7, points[0].GetProperty("cpuPercent").GetDouble(), 1);
        Assert.Equal(13000, points[0].GetProperty("memoryUsedMb").GetInt64());
        Assert.Equal(18000, points[0].GetProperty("memoryTotalMb").GetInt64());
        Assert.Equal(72.2, points[0].GetProperty("memoryPercent").GetDouble(), 1);
        Assert.Equal(1400d, points[0].GetProperty("diskUsedGb").GetDouble(), 1);
        Assert.Equal(2000d, points[0].GetProperty("diskTotalGb").GetDouble(), 1);
        Assert.Equal(70d, points[0].GetProperty("diskPercent").GetDouble(), 1);
        Assert.Equal(2, points[0].GetProperty("servers").GetInt32());

        Assert.Equal(50d, points[1].GetProperty("cpuPercent").GetDouble(), 1);
        Assert.Equal(50d, points[1].GetProperty("memoryPercent").GetDouble(), 1);
        Assert.Equal(50d, points[1].GetProperty("diskPercent").GetDouble(), 1);
        Assert.Equal(1, points[1].GetProperty("servers").GetInt32());
    }

    private static ServerMetricSample Sample(
        int serverId,
        DateTime bucket,
        double cpu,
        int cores,
        long memUsed,
        long memTotal,
        double diskUsed,
        double diskTotal) =>
        new()
        {
            ServerId = serverId,
            CapturedAtUtc = bucket,
            ResolutionMinutes = 1,
            Bucket = bucket,
            CpuPercent = cpu,
            CpuCores = cores,
            MemoryTotalMb = memTotal,
            MemoryUsedMb = memUsed,
            DiskTotalGb = diskTotal,
            DiskUsedGb = diskUsed
        };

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
            diskTotal, diskUsed, load1, load1, load1, 3600, 100);

    private async Task<SeededServers> SeedServersAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();

        var provider = new Provider { Name = "Provider" };
        var environment = new EnvironmentDefinition
        {
            Name = "Env",
            Description = ""
        };
        db.Providers.Add(provider);
        db.EnvironmentDefinitions.Add(environment);
        await db.SaveChangesAsync();

        var providerEnvironment = new ProviderEnvironment
        {
            ProviderId = provider.Id,
            EnvironmentDefinitionId = environment.Id
        };
        db.ProviderEnvironments.Add(providerEnvironment);
        await db.SaveChangesAsync();

        var (secret, version) = cipher.Encrypt("ssh-secret");
        var credential = new ServerCredential
        {
            Name = "monitoring-cred",
            Username = "deploy",
            AuthType = "Password",
            EncryptedSecret = secret,
            KeyVersion = version
        };
        db.ServerCredentials.Add(credential);
        await db.SaveChangesAsync();

        var servers = new List<Server>();
        foreach (var name in new[] { "ok", "warning", "offline", "unknown" })
        {
            var server = new Server
            {
                ProviderEnvironmentId = providerEnvironment.Id,
                Name = $"monitoring-{name}",
                IpAddress = "10.30.0.1",
                Hostname = $"{name}.local",
                CredentialId = credential.Id
            };
            db.Servers.Add(server);
            servers.Add(server);
        }
        await db.SaveChangesAsync();

        return new SeededServers(servers[0].Id, servers[1].Id,
            servers[2].Id, servers[3].Id);
    }

    private async Task<HttpClient> ClientForAsync(string username)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var user = await db.Users.SingleOrDefaultAsync(x => x.Username == username);
        if (user is null)
        {
            user = new User { Username = username, Name = "Test", Surname = "User" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf", []));

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            "Cookie", $"{SessionCookie.Session(false)}={sessionId}");
        return client;
    }

    private sealed record SeededServers(
        int Ok, int Warning, int Offline, int Unknown);
}
