using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// The binding proposes a link between a HAProxy route and the inventory proxy
/// route and only confirms it when the match is unique. Ambiguous matches stay
/// Suggested, and an ignored pairing is never proposed again.
/// </summary>
public sealed class HaproxyRouteBindingServiceTests
{
    [Fact]
    public async Task Unique_match_is_confirmed_and_ambiguous_stays_suggested()
    {
        var connectionString = await TestMySql.CreateDatabaseAsync(
            "HaproxyBinding");
        var options = new DbContextOptionsBuilder<InfraOrgItDbContext>()
            .UseMySQL(connectionString)
            .Options;
        await using (var migration = new InfraOrgItDbContext(options))
        {
            await migration.Database.MigrateAsync();
        }

        using var scope = new Scope(options);
        var db = scope.Db;
        var provider = new Provider { Name = "Binding Provider" };
        var environment = new EnvironmentDefinition
        {
            Name = "Binding Env", Description = ""
        };
        db.Providers.Add(provider);
        db.EnvironmentDefinitions.Add(environment);
        await db.SaveChangesAsync();
        var providerEnvironment = new ProviderEnvironment
        {
            ProviderId = provider.Id, EnvironmentDefinitionId = environment.Id
        };
        db.ProviderEnvironments.Add(providerEnvironment);
        await db.SaveChangesAsync();
        var server = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "Proxy A", IpAddress = "10.40.0.1", Hostname = "proxy.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        var target = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "App A", IpAddress = "10.40.0.3", Hostname = "app.local"
        };
        db.Servers.Add(target);
        await db.SaveChangesAsync();
        var connection = new ProxyConnection
        {
            SourceServerId = server.Id, TargetServerId = target.Id,
            Direction = "Outgoing"
        };
        db.ProxyConnections.Add(connection);
        await db.SaveChangesAsync();

        // Due rotte di inventario con lo stesso virtual host: match ambiguo.
        db.ProxyRoutes.Add(new ProxyRoute
        {
            ProxyConnectionId = connection.Id, Route = "/a",
            VirtualHost = "ambiguous.test", ListenPort = 443
        });
        db.ProxyRoutes.Add(new ProxyRoute
        {
            ProxyConnectionId = connection.Id, Route = "/b",
            VirtualHost = "ambiguous.test", ListenPort = 443
        });
        // Una sola rotta per questo host: match univoco.
        db.ProxyRoutes.Add(new ProxyRoute
        {
            ProxyConnectionId = connection.Id, Route = "/c",
            VirtualHost = "unique.test", ListenPort = 443
        });
        await db.SaveChangesAsync();

        var haproxyServer = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "HAProxy 1", IpAddress = "10.40.0.2", Hostname = "hap.local"
        };
        db.Servers.Add(haproxyServer);
        await db.SaveChangesAsync();
        var instance = new HaproxyInstance
        {
            ServerId = haproxyServer.Id, Name = "hap-binding",
            BaseUrl = "http://127.0.0.1:5555", Transport = "SshForward",
            ApiVersion = "v3"
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
        {
            HaproxyInstanceId = instance.Id, Frontend = "fe", Bind = ":443",
            Host = "unique.test", Path = "/", Backend = "be",
            CollectedAt = DateTime.UtcNow
        });
        db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
        {
            HaproxyInstanceId = instance.Id, Frontend = "fe", Bind = ":443",
            Host = "ambiguous.test", Path = "/", Backend = "be",
            CollectedAt = DateTime.UtcNow
        });
        db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
        {
            HaproxyInstanceId = instance.Id, Frontend = "fe", Bind = ":443",
            Host = "nowhere.test", Path = "/", Backend = "be",
            CollectedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var created = await new HaproxyRouteBindingService(db)
            .ReconcileAsync(instance.Id, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(2, created);

        var bindings = await db.HaproxyRouteBindings
            .OrderBy(x => x.Id).ToListAsync();
        var unique = bindings.Single(x => x.ProxyRouteId != null);
        Assert.Equal("Confirmed", unique.Status);
        Assert.Equal("auto", unique.DecidedBy);
        var ambiguous = bindings.Single(x => x.ProxyRouteId == null);
        Assert.Equal("Suggested", ambiguous.Status);

        // Idempotente: una seconda riconciliazione non duplica nulla.
        var again = await new HaproxyRouteBindingService(db)
            .ReconcileAsync(instance.Id, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(0, again);
    }

    [Fact]
    public async Task Ignored_binding_is_not_proposed_again()
    {
        var connectionString = await TestMySql.CreateDatabaseAsync(
            "HaproxyBindingIgnored");
        var options = new DbContextOptionsBuilder<InfraOrgItDbContext>()
            .UseMySQL(connectionString)
            .Options;
        await using (var migration = new InfraOrgItDbContext(options))
        {
            await migration.Database.MigrateAsync();
        }

        using var scope = new Scope(options);
        var db = scope.Db;
        var provider = new Provider { Name = "Ignored Provider" };
        var environment = new EnvironmentDefinition
        {
            Name = "Ignored Env", Description = ""
        };
        db.Providers.Add(provider);
        db.EnvironmentDefinitions.Add(environment);
        await db.SaveChangesAsync();
        var providerEnvironment = new ProviderEnvironment
        {
            ProviderId = provider.Id, EnvironmentDefinitionId = environment.Id
        };
        db.ProviderEnvironments.Add(providerEnvironment);
        await db.SaveChangesAsync();
        var server = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "Proxy B", IpAddress = "10.41.0.1", Hostname = "proxy2.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        var target = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "App B", IpAddress = "10.41.0.3", Hostname = "app2.local"
        };
        db.Servers.Add(target);
        await db.SaveChangesAsync();
        var connection = new ProxyConnection
        {
            SourceServerId = server.Id, TargetServerId = target.Id,
            Direction = "Outgoing"
        };
        db.ProxyConnections.Add(connection);
        await db.SaveChangesAsync();
        db.ProxyRoutes.Add(new ProxyRoute
        {
            ProxyConnectionId = connection.Id, Route = "/",
            VirtualHost = "ignored.test", ListenPort = 443
        });
        await db.SaveChangesAsync();
        var haproxy = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "HAProxy 2", IpAddress = "10.41.0.2", Hostname = "hap2.local"
        };
        db.Servers.Add(haproxy);
        await db.SaveChangesAsync();
        var instance = new HaproxyInstance
        {
            ServerId = haproxy.Id, Name = "hap-ignored",
            BaseUrl = "http://127.0.0.1:5555", Transport = "SshForward",
            ApiVersion = "v3"
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
        {
            HaproxyInstanceId = instance.Id, Frontend = "fe", Bind = ":443",
            Host = "ignored.test", Path = "/", Backend = "be",
            CollectedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        await new HaproxyRouteBindingService(db)
            .ReconcileAsync(instance.Id, DateTime.UtcNow, CancellationToken.None);
        var binding = await db.HaproxyRouteBindings.SingleAsync();
        binding.Status = "Ignored";
        binding.DecidedBy = "admin";
        binding.DecidedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var again = await new HaproxyRouteBindingService(db)
            .ReconcileAsync(instance.Id, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(0, again);
        Assert.Single(await db.HaproxyRouteBindings.ToListAsync());
    }

    private sealed class Scope(DbContextOptions<InfraOrgItDbContext> options)
        : IDisposable
    {
        public InfraOrgItDbContext Db { get; } = new(options);
        public void Dispose() => Db.Dispose();
    }
}
