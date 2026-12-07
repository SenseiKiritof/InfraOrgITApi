using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;

namespace InfraOrgIt.UnitTests;

public sealed class HaproxyInventoryTests
{
    private static ServerApplication Deployment(
        string serverIp, int hostPort, string application)
    {
        return new ServerApplication
        {
            HostPort = hostPort,
            Server = new Server { IpAddress = serverIp },
            ApplicationVersion = new ApplicationVersion
            {
                Application = new Application { Name = application }
            }
        };
    }

    [Theory]
    [InlineData("127.0.0.1:51010")]
    [InlineData("localhost:51010")]
    [InlineData("[::1]:51010")]
    public void Loopback_matches_the_haproxy_server_ip_and_host_port(string address)
    {
        var deployments = new List<ServerApplication>
        {
            Deployment("10.0.0.5", 51010, "Portal")
        };

        var names = HaproxyEndpoints.MatchApplicationsByAddress(
            deployments, address, "10.0.0.5");

        Assert.Equal(["Portal"], names);
    }

    [Fact]
    public void Loopback_does_not_match_a_different_host_port()
    {
        var deployments = new List<ServerApplication>
        {
            Deployment("10.0.0.5", 51010, "Portal")
        };

        var names = HaproxyEndpoints.MatchApplicationsByAddress(
            deployments, "127.0.0.1:51011", "10.0.0.5");

        Assert.Empty(names);
    }

    [Fact]
    public void Non_loopback_address_keeps_the_exact_server_match()
    {
        var deployments = new List<ServerApplication>
        {
            Deployment("10.0.0.5", 51010, "Portal"),
            Deployment("10.0.0.6", 51010, "Other")
        };

        var names = HaproxyEndpoints.MatchApplicationsByAddress(
            deployments, "10.0.0.6:51010", "10.0.0.5");

        Assert.Equal(["Other"], names);
    }
}
