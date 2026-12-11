using InfraOrgIt.Api.Features.Topology;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Gli archi HAProxy nella topologia derivano dai soli binding Confirmed e
/// restano dentro il perimetro del diagramma: un binding di un ambiente fuori
/// scope non produce alcun arco.
/// </summary>
public sealed class TopologyHaproxyEdgeTests
{
    [Fact]
    public async Task Only_confirmed_bindings_of_visible_environments_produce_edges()
    {
        var connectionString = await TestMySql.CreateDatabaseAsync(
            "TopologyHaproxyEdge");
        var options = new DbContextOptionsBuilder<InfraOrgItDbContext>()
            .UseMySQL(connectionString)
            .Options;
        await using (var migration = new InfraOrgItDbContext(options))
        {
            await migration.Database.MigrateAsync();
        }

        int providerId;
        int visibleDefinitionId;
        int visibleInstanceId;
        int hiddenInstanceId;
        int proxyRouteId;
        int suggestedRouteId;
        await using (var db = new InfraOrgItDbContext(options))
        {
            var provider = new Provider { Name = "Topo Edge Provider" };
            var visibleDefinition = new EnvironmentDefinition
            {
                Name = "Topo Edge Env", Description = ""
            };
            var hiddenDefinition = new EnvironmentDefinition
            {
                Name = "Topo Edge Env 2", Description = ""
            };
            db.Providers.Add(provider);
            db.EnvironmentDefinitions.AddRange(visibleDefinition, hiddenDefinition);
            await db.SaveChangesAsync();
            providerId = provider.Id;
            visibleDefinitionId = visibleDefinition.Id;

            var visibleEnvironment = new ProviderEnvironment
            {
                ProviderId = provider.Id,
                EnvironmentDefinitionId = visibleDefinition.Id
            };
            var hiddenEnvironment = new ProviderEnvironment
            {
                ProviderId = provider.Id,
                EnvironmentDefinitionId = hiddenDefinition.Id
            };
            db.ProviderEnvironments.AddRange(visibleEnvironment, hiddenEnvironment);
            await db.SaveChangesAsync();

            var proxyServer = new Server
            {
                ProviderEnvironmentId = visibleEnvironment.Id,
                Name = "proxy-edge", IpAddress = "10.50.0.1",
                Hostname = "p1.local"
            };
            var appServer = new Server
            {
                ProviderEnvironmentId = visibleEnvironment.Id,
                Name = "app-edge", IpAddress = "10.50.0.2",
                Hostname = "a1.local"
            };
            var hiddenProxy = new Server
            {
                ProviderEnvironmentId = hiddenEnvironment.Id,
                Name = "proxy-hidden", IpAddress = "10.51.0.1",
                Hostname = "p2.local"
            };
            var hiddenApp = new Server
            {
                ProviderEnvironmentId = hiddenEnvironment.Id,
                Name = "app-hidden", IpAddress = "10.51.0.2",
                Hostname = "a2.local"
            };
            db.Servers.AddRange(proxyServer, appServer, hiddenProxy, hiddenApp);
            await db.SaveChangesAsync();

            var connection = new ProxyConnection
            {
                SourceServerId = proxyServer.Id,
                TargetServerId = appServer.Id,
                Direction = "Outgoing"
            };
            var hiddenConnection = new ProxyConnection
            {
                SourceServerId = hiddenProxy.Id,
                TargetServerId = hiddenApp.Id,
                Direction = "Outgoing"
            };
            db.ProxyConnections.AddRange(connection, hiddenConnection);
            await db.SaveChangesAsync();

            var route = new ProxyRoute
            {
                ProxyConnectionId = connection.Id,
                Route = "/api",
                VirtualHost = "api.edge.test",
                ListenPort = 443
            };
            var suggestedRoute = new ProxyRoute
            {
                ProxyConnectionId = connection.Id,
                Route = "/suggested",
                VirtualHost = "suggested.edge.test",
                ListenPort = 443
            };
            var hiddenRoute = new ProxyRoute
            {
                ProxyConnectionId = hiddenConnection.Id,
                Route = "/hidden",
                VirtualHost = "hidden.edge.test",
                ListenPort = 443
            };
            db.ProxyRoutes.AddRange(route, suggestedRoute, hiddenRoute);
            await db.SaveChangesAsync();
            proxyRouteId = route.Id;
            suggestedRouteId = suggestedRoute.Id;

            var visibleInstance = new HaproxyInstance
            {
                ServerId = proxyServer.Id, Name = "hap-visible",
                BaseUrl = "http://127.0.0.1:5555", Transport = "SshForward",
                ApiVersion = "v3"
            };
            var hiddenInstance = new HaproxyInstance
            {
                ServerId = hiddenProxy.Id, Name = "hap-hidden",
                BaseUrl = "http://127.0.0.1:5556", Transport = "SshForward",
                ApiVersion = "v3"
            };
            db.HaproxyInstances.AddRange(visibleInstance, hiddenInstance);
            await db.SaveChangesAsync();
            visibleInstanceId = visibleInstance.Id;
            hiddenInstanceId = hiddenInstance.Id;

            var snapshot = new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = visibleInstance.Id, Frontend = "fe",
                Bind = ":443", Host = "api.edge.test", Path = "/api",
                Backend = "be", CollectedAt = DateTime.UtcNow
            };
            var suggestedSnapshot = new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = visibleInstance.Id, Frontend = "fe",
                Bind = ":443", Host = "suggested.edge.test", Path = "/suggested",
                Backend = "be", CollectedAt = DateTime.UtcNow
            };
            var hiddenSnapshot = new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = hiddenInstance.Id, Frontend = "fe",
                Bind = ":443", Host = "hidden.edge.test", Path = "/hidden",
                Backend = "be", CollectedAt = DateTime.UtcNow
            };
            db.HaproxyRouteSnapshots.AddRange(
                snapshot, suggestedSnapshot, hiddenSnapshot);
            await db.SaveChangesAsync();

            db.HaproxyRouteBindings.AddRange(
                new HaproxyRouteBinding
                {
                    HaproxyInstanceId = visibleInstance.Id,
                    HaproxyRouteSnapshotId = snapshot.Id,
                    ProxyRouteId = route.Id, Status = "Confirmed"
                },
                new HaproxyRouteBinding
                {
                    HaproxyInstanceId = visibleInstance.Id,
                    HaproxyRouteSnapshotId = suggestedSnapshot.Id,
                    ProxyRouteId = suggestedRoute.Id, Status = "Suggested"
                },
                new HaproxyRouteBinding
                {
                    HaproxyInstanceId = hiddenInstance.Id,
                    HaproxyRouteSnapshotId = hiddenSnapshot.Id,
                    ProxyRouteId = hiddenRoute.Id, Status = "Confirmed"
                });
            await db.SaveChangesAsync();
        }

        await using var scoped = new InfraOrgItDbContext(options);
        var service = new TopologyService(scoped);
        var topology = await service.BuildAsync(
            new TopologyFilter(providerId, visibleDefinitionId, null),
            CancellationToken.None);

        var edge = Assert.Single(topology.HaproxyEdges);
        Assert.Equal(visibleInstanceId, edge.SourceServerId);
        Assert.Equal(proxyRouteId, edge.ProxyRouteId);
        Assert.DoesNotContain(topology.HaproxyEdges,
            x => x.SourceServerId == hiddenInstanceId);
        Assert.DoesNotContain(topology.HaproxyEdges,
            x => x.ProxyRouteId == suggestedRouteId);
    }
}
