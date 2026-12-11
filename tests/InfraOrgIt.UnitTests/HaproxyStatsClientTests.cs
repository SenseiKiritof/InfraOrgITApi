using System.Net;
using InfraOrgIt.Api.Features.Haproxy;

namespace InfraOrgIt.UnitTests;

public sealed class HaproxyStatsClientTests
{
    [Theory]
    [InlineData("ready", "ready")]
    [InlineData("drain", "drain")]
    [InlineData("maint", "maint")]
    [InlineData("check-on", "ehlth")]
    [InlineData("check-off", "dhlth")]
    [InlineData("force-up", "hrunn")]
    [InlineData("force-nolb", "hnolb")]
    [InlineData("force-down", "hdown")]
    [InlineData("shutdown", "shutdown")]
    public async Task SetServerAction_maps_action_to_stats_form(
        string action, string mapped)
    {
        var handler = new StatsHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        await using var client = new HaproxyStatsClient(http, null);

        await client.SetServerActionAsync(
            "be_shop", "web01", action, CancellationToken.None);

        var form = Assert.Single(handler.Forms);
        Assert.Equal("web01", form["s"]);
        Assert.Equal("be_shop", form["b"]);
        Assert.Equal(mapped, form["action"]);
    }

    [Fact]
    public async Task SetServerAction_rejects_unknown_action()
    {
        var handler = new StatsHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        await using var client = new HaproxyStatsClient(http, null);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            client.SetServerActionAsync(
                "be_shop", "web01", "reload", CancellationToken.None));

        Assert.Equal("Azione stats non supportata.", exception.Message);
        Assert.Empty(handler.Forms);
    }

    private sealed class StatsHandler : HttpMessageHandler
    {
        public List<Dictionary<string, string>> Forms { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Forms.Add(body.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(
                    pair => WebUtility.UrlDecode(pair[0]),
                    pair => WebUtility.UrlDecode(pair.ElementAtOrDefault(1) ?? "")));
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Location = new Uri("http://haproxy.local/;st=DONE");
            return response;
        }
    }
}
