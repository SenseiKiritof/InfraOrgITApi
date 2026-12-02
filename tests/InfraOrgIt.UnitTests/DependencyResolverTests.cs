using InfraOrgIt.Api.Features.Topology;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;

namespace InfraOrgIt.UnitTests;

/// <summary>
/// Edge proxy 1 (env 1) forwards app.example.test to the internal proxy 2,
/// which forwards it to the application server 3. The caller runs on server 4
/// in env 2. All hosts and addresses are fictitious.
/// </summary>
public sealed class DependencyResolverTests
{
    private const int CallerApp = 41;
    private const int RootApp = 31;
    private const int SysApp = 32;

    private static readonly Server Edge = NewServer(1, 1, "10.0.0.1", "edge-01.example.test");
    private static readonly Server Internal = NewServer(2, 1, "10.0.0.2", "proxy-02.example.test");
    private static readonly Server AppServer = NewServer(3, 1, "10.0.0.3", "app-03.example.test",
        new ServerApplication { Id = RootApp, ServerId = 3, ExposedPort = 8080 },
        new ServerApplication { Id = SysApp, ServerId = 3, ExposedPort = 80, HostPort = 9090 });
    private static readonly Server Caller = NewServer(4, 2, "10.0.0.4", "caller-04.example.test",
        new ServerApplication { Id = CallerApp, ServerId = 4, ExposedPort = 8080 });

    private static readonly ProxyConnection EdgeToInternal = NewConnection(10, 1, 2,
        new ProxyRoute { Id = 101, Route = "/", VirtualHost = "App.Example.Test", TargetProxyConnectionId = 20 },
        new ProxyRoute { Id = 102, Route = "/sys/", VirtualHost = "app.example.test", TargetServerApplicationId = SysApp },
        new ProxyRoute { Id = 103, Route = "/only", VirtualHost = "docs.example.test", ListenPort = 8443 });

    private static readonly ProxyConnection InternalToApp = NewConnection(20, 2, 3,
        new ProxyRoute { Id = 201, Route = "/", VirtualHost = "app.example.test", TargetServerApplicationId = RootApp });

    [Fact]
    public void Virtual_hosts_come_from_entry_proxies_only()
    {
        var (virtualHosts, _) = Resolve();

        var app = Assert.Single(virtualHosts, x => x.Host == "app.example.test");
        Assert.Equal(1, app.EnvironmentId);
        Assert.Equal([1], app.EntryServerIds);
        Assert.Contains(virtualHosts, x => x.Host == "docs.example.test" && x.EnvironmentId == 1);
    }

    [Fact]
    public void Longest_prefix_on_a_segment_boundary_wins()
    {
        var dependency = Single("https://app.example.test/sys/api");

        Assert.Equal(SysApp, dependency.TargetServerApplicationId);
        Assert.Equal([102], dependency.ProxyRouteIds);
        Assert.Equal("app.example.test", dependency.Host);
        Assert.Equal(1, dependency.HostEnvironmentId);
    }

    [Fact]
    public void A_partial_segment_falls_back_and_follows_the_chain()
    {
        var dependency = Single("https://APP.example.test/sysx");

        Assert.Equal(RootApp, dependency.TargetServerApplicationId);
        Assert.Equal([101, 201], dependency.ProxyRouteIds);
        Assert.Equal(1, dependency.HostEnvironmentId);
    }

    [Fact]
    public void Unmatched_path_keeps_the_host_without_target()
    {
        var dependency = Single("https://docs.example.test:8443/other");

        Assert.Null(dependency.TargetServerApplicationId);
        Assert.Empty(dependency.ProxyRouteIds);
        Assert.Equal("docs.example.test", dependency.Host);
        Assert.Equal(1, dependency.HostEnvironmentId);
    }

    [Fact]
    public void Listen_port_mismatch_is_an_external_host()
    {
        var (virtualHosts, dependencies) = Resolve("https://docs.example.test/only");

        var dependency = Assert.Single(dependencies);
        Assert.Null(dependency.TargetServerApplicationId);
        Assert.Equal(2, dependency.HostEnvironmentId);
        Assert.Contains(virtualHosts, x =>
            x.Host == "docs.example.test" && x.EnvironmentId == 2 && x.EntryServerIds.Count == 0);
    }

    [Theory]
    [InlineData("http://10.0.0.3:9090/status", SysApp)]
    [InlineData("http://app-03.example.test:8080/health", RootApp)]
    [InlineData("http://APP-03.example.test:8080", RootApp)]
    public void Server_address_and_port_resolve_to_the_application(string url, int expected)
    {
        var dependency = Single(url);

        Assert.Equal(expected, dependency.TargetServerApplicationId);
        Assert.Null(dependency.Host);
        Assert.Null(dependency.HostEnvironmentId);
        Assert.Empty(dependency.ProxyRouteIds);
    }

    [Fact]
    public void External_host_gets_a_virtual_host_in_the_caller_environment()
    {
        var (virtualHosts, dependencies) = Resolve("https://partner.example.test/api", "https://partner.example.test/v2");

        Assert.All(dependencies, x =>
        {
            Assert.Equal("partner.example.test", x.Host);
            Assert.Equal(2, x.HostEnvironmentId);
            Assert.Null(x.TargetServerApplicationId);
        });
        var external = Assert.Single(virtualHosts, x => x.Host == "partner.example.test");
        Assert.Equal(2, external.EnvironmentId);
        Assert.Empty(external.EntryServerIds);
    }

    [Fact]
    public void Chains_stop_after_five_hops()
    {
        var loop = new ProxyConnection { Id = 30, SourceServerId = 1, TargetServerId = 2 };
        loop.Routes.Add(new ProxyRoute
        {
            Id = 301, ProxyConnectionId = 30, Route = "/", VirtualHost = "loop.example.test",
            TargetProxyConnectionId = 30
        });

        var (_, dependencies) = DependencyResolver.Resolve(
            [Edge, Internal, AppServer, Caller], [loop],
            [new ServerApplicationDependency { Id = 1, SourceServerApplicationId = CallerApp, Url = "http://loop.example.test/" }]);

        var dependency = Assert.Single(dependencies);
        Assert.Null(dependency.TargetServerApplicationId);
        Assert.Equal(5, dependency.ProxyRouteIds.Count);
    }

    [Fact]
    public void Dependencies_of_out_of_scope_applications_are_skipped()
    {
        var (_, dependencies) = DependencyResolver.Resolve(
            [Edge, Internal, AppServer, Caller], [EdgeToInternal, InternalToApp],
            [new ServerApplicationDependency { Id = 1, SourceServerApplicationId = 999, Url = "https://app.example.test/" }]);

        Assert.Empty(dependencies);
    }

    private static TopologyDependencyDto Single(string url) => Assert.Single(Resolve(url).Dependencies);

    private static (List<TopologyVirtualHostDto> VirtualHosts, List<TopologyDependencyDto> Dependencies) Resolve(
        params string[] urls) =>
        DependencyResolver.Resolve(
            [Edge, Internal, AppServer, Caller],
            [EdgeToInternal, InternalToApp],
            urls.Select((url, index) => new ServerApplicationDependency
            {
                Id = index + 1,
                SourceServerApplicationId = CallerApp,
                Url = url
            }).ToList());

    private static Server NewServer(
        int id, int environmentId, string ip, string hostname, params ServerApplication[] applications)
    {
        var server = new Server
        {
            Id = id,
            ProviderEnvironmentId = environmentId,
            Name = hostname,
            IpAddress = ip,
            Hostname = hostname
        };
        server.ServerApplications.AddRange(applications);
        return server;
    }

    private static ProxyConnection NewConnection(int id, int source, int target, params ProxyRoute[] routes)
    {
        var connection = new ProxyConnection { Id = id, SourceServerId = source, TargetServerId = target };
        foreach (var route in routes)
        {
            route.ProxyConnectionId = id;
            connection.Routes.Add(route);
        }
        return connection;
    }
}
