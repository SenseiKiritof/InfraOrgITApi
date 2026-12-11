using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// The refresh upserts the snapshot rows, so a route keeps its Id across
/// refreshes and the route endpoints stay addressable, while rows gone from
/// the live configuration and duplicates are dropped.
/// </summary>
public sealed class HaproxyRefreshSnapshotTests
{
    [Fact]
    public async Task Repeated_refresh_keeps_route_id_and_drops_gone_rows()
    {
        var connectionString = await TestMySql.CreateDatabaseAsync(
            "HaproxyRefreshSnapshot");
        var options = new DbContextOptionsBuilder<InfraOrgItDbContext>()
            .UseMySQL(connectionString)
            .Options;

        int instanceId;
        await using (var db = new InfraOrgItDbContext(options))
        {
            instanceId = await SeedInstanceAsync(db);
        }

        var routeA = new HaproxyRouteResult(
            "fe_main", ":443", "http", "a.example", "/", "be_a", false, null);
        var routeB = new HaproxyRouteResult(
            "fe_main", ":443", "http", "b.example", "/", "be_b", false, null);
        var servers = new List<HaproxyServerResult>
        {
            new("be_a", "srv_a", "10.0.0.1:8080", "UP", "L7OK", 10, true,
                true, null, false)
        };
        var certificates = new List<HaproxyCertificateResult>
        {
            new("cert_a", "/etc/ssl/a.pem", "a.example", "CA", null, null, 1024)
        };

        await SyncAsync(options, instanceId, new HaproxyRefreshResult(
            [routeA, routeB], servers, certificates, 7));
        var firstRoutes = await ReadRoutesAsync(options, instanceId);
        var firstServers = await ReadServersAsync(options, instanceId);
        var firstCertificates = await ReadCertificatesAsync(options, instanceId);
        Assert.Equal(2, firstRoutes.Count);
        Assert.Single(firstServers);
        Assert.Single(firstCertificates);

        // Same result again: identity must survive, duplicates collapse.
        await SyncAsync(options, instanceId, new HaproxyRefreshResult(
            [routeA, routeA, routeB],
            [servers[0]],
            certificates,
            8));

        var secondRoutes = await ReadRoutesAsync(options, instanceId);
        var secondServers = await ReadServersAsync(options, instanceId);
        var secondCertificates = await ReadCertificatesAsync(options, instanceId);
        Assert.Equal(2, secondRoutes.Count);
        Assert.Equal(
            firstRoutes.Select(x => x.Id).Order(),
            secondRoutes.Select(x => x.Id).Order());
        Assert.Equal(
            firstServers.Select(x => x.Id).Order(),
            secondServers.Select(x => x.Id).Order());
        Assert.Equal(
            firstCertificates.Select(x => x.Id).Order(),
            secondCertificates.Select(x => x.Id).Order());
        Assert.All(secondRoutes, x => Assert.Equal(8, x.ConfigurationVersion));

        // Route B is no longer live: only that row goes away.
        await SyncAsync(options, instanceId, new HaproxyRefreshResult(
            [routeA], servers, certificates, 9));

        var thirdRoutes = await ReadRoutesAsync(options, instanceId);
        var kept = Assert.Single(thirdRoutes);
        Assert.Equal(
            firstRoutes.Single(x => x.Host == "b.example").Id,
            secondRoutes.Single(x => x.Host == "b.example").Id);
        Assert.Equal(
            firstRoutes.Single(x => x.Host == "a.example").Id, kept.Id);
        Assert.Equal("a.example", kept.Host);
    }

    private static async Task SyncAsync(
        DbContextOptions<InfraOrgItDbContext> options,
        int instanceId,
        HaproxyRefreshResult result)
    {
        await using var db = new InfraOrgItDbContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await HaproxyRefreshRunner.SyncSnapshotsAsync(
            db, instanceId, result, DateTime.UtcNow, CancellationToken.None);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static async Task<List<HaproxyRouteSnapshot>> ReadRoutesAsync(
        DbContextOptions<InfraOrgItDbContext> options,
        int instanceId)
    {
        await using var db = new InfraOrgItDbContext(options);
        return await db.HaproxyRouteSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId)
            .ToListAsync();
    }

    private static async Task<List<HaproxyServerSnapshot>> ReadServersAsync(
        DbContextOptions<InfraOrgItDbContext> options,
        int instanceId)
    {
        await using var db = new InfraOrgItDbContext(options);
        return await db.HaproxyServerSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId)
            .ToListAsync();
    }

    private static async Task<List<HaproxyCertificateSnapshot>>
        ReadCertificatesAsync(
            DbContextOptions<InfraOrgItDbContext> options,
            int instanceId)
    {
        await using var db = new InfraOrgItDbContext(options);
        return await db.HaproxyCertificateSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId)
            .ToListAsync();
    }

    private static async Task<int> SeedInstanceAsync(InfraOrgItDbContext db)
    {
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

        var server = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "haproxy-test",
            IpAddress = "10.40.0.1",
            Hostname = "haproxy-test.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();

        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            Name = "haproxy-test",
            BaseUrl = "http://10.40.0.1:5555/",
            Transport = "SshForward",
            ApiVersion = "v3"
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }
}
