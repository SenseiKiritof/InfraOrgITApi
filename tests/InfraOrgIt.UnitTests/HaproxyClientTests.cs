using System.Net;
using System.Text;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Http;

namespace InfraOrgIt.UnitTests;

public sealed class HaproxyClientTests
{
    [Fact]
    public async Task Refreshes_routes_and_server_snapshots()
    {
        var handler = new FakeHandler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}""",
            ["/v3/services/haproxy/configuration/version"] = "1",
            ["/v3/services/haproxy/configuration/frontends"] =
                """[{"name":"fe_https","default_backend":"be_default"}]""",
            ["/v3/services/haproxy/configuration/frontends/fe_https/binds"] =
                """[{"port":443}]""",
            ["/v3/services/haproxy/configuration/frontends/fe_https/acls"] =
                """[{"acl_name":"h_shop","criterion":"var(txn.host)","value":"-m str shop.example"}]""",
            ["/v3/services/haproxy/configuration/frontends/fe_https/backend_switching_rules"] =
                """[{"name":"be_shop","cond":"if","cond_test":"h_shop { path_beg /app/ }"}]""",
            ["/v3/services/haproxy/stats/native"] =
                """{"stats":[{"type":"server","name":"web01","backend_name":"be_shop","stats":{"addr":"10.0.0.1:8080","status":"UP","check_status":"200","weight":1}}]}"""
        });
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance
        {
            BaseUrl = "http://haproxy.local",
            ApiVersion = "v3"
        };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.RefreshAsync(CancellationToken.None);

        var route = result.Routes.Single(x => x.Host == "shop.example");
        Assert.Equal("fe_https", route.Frontend);
        Assert.Equal("shop.example", route.Host);
        Assert.Equal("/app/", route.Path);
        Assert.Equal("be_shop", route.Backend);
        Assert.Equal("443", route.Bind);
        Assert.Contains(result.Routes,
            x => x.IsDefault && x.Backend == "be_default");
        var server = Assert.Single(result.Servers);
        Assert.Equal("be_shop", server.Backend);
        Assert.Equal("web01", server.Server);
        Assert.Equal("UP", server.Status);
        Assert.Equal(1, result.ConfigurationVersion);
    }

    [Fact]
    public async Task Reads_stats_and_process_metrics()
    {
        var handler = new FakeHandler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}""",
            ["/v3/services/haproxy/stats/native"] = """
                {"stats":[
                  {"type":"frontend","name":"fe_https","stats":{"req_tot":10,"hrsp_5xx":2,"scur":1,"qcur":2,"rtime":12}},
                  {"type":"server","backend_name":"be_shop","name":"web01","stats":{"req_tot":8,"status":"UP","check_status":"200","addr":"10.0.0.1:8080","bin":100,"bout":200}}
                ]}
                """,
            ["/v3/services/haproxy/runtime/info"] = """
                {"info":{"version":"2.8.30","uptime":100,"curr_conns":2,"cum_conns":20,"tasks":5,"nbthread":4}}
                """
        });
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var stats = await client.StatsAsync(CancellationToken.None);
        var process = await client.ProcessAsync(CancellationToken.None);

        Assert.Equal(2, stats.Count);
        var frontend = Assert.Single(stats, x => x.Kind == "frontend");
        Assert.Equal(10, frontend.ReqTot);
        Assert.Equal(2, frontend.H5xx);
        var server = Assert.Single(stats, x => x.Kind == "server");
        Assert.Equal("be_shop", server.Proxy);
        Assert.Equal("web01", server.Server);
        Assert.Equal(100, server.Bin);
        Assert.Equal("2.8.30", process.Version);
        Assert.Equal(20, process.CumConns);
        Assert.Equal(4, process.Threads);
    }

    [Fact]
    public async Task Refreshes_certificate_metadata()
    {
        var handler = new FakeHandler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}""",
            ["/v3/services/haproxy/storage/ssl_certificates"] =
                """[{"storage_name":"site.pem","file":"/etc/haproxy/ssl/site.pem"}]""",
            ["/v3/services/haproxy/storage/ssl_certificates/site.pem"] =
                """{"storage_name":"site.pem","file":"/etc/haproxy/ssl/site.pem","domains":"example.com","issuers":"Example CA","not_after":"2027-01-01T00:00:00Z","size":2048}"""
        });
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.RefreshAsync(CancellationToken.None);

        var certificate = Assert.Single(result.Certificates);
        Assert.Equal("site.pem", certificate.StorageName);
        Assert.Equal("example.com", certificate.Domains);
        Assert.Equal("Example CA", certificate.Issuer);
        Assert.Equal(2048, certificate.Size);
    }

    [Fact]
    public async Task ApplyConfig_creates_backend_frontend_and_route_in_transaction()
    {
        var handler = new ConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);
        var input = new HaproxyConfigInput(
            "fe_test", true, "http", ":443",
            "be_test", true, "http",
            null, "10.0.0.5", 8080,
            "app.example", "/");

        var result = await client.ApplyConfigAsync(input, CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);
        Assert.Equal("succeeded", result.Status);

        var posts = handler.Requests
            .Where(x => x.Method == HttpMethod.Post &&
                        x.Path.Contains("/configuration/", StringComparison.Ordinal) &&
                        !x.Path.EndsWith("/transactions", StringComparison.Ordinal))
            .ToList();
        Assert.All(posts, x => Assert.Contains("transaction_id=tx1", x.Query));
        Assert.All(posts, x => Assert.DoesNotContain("version=", x.Query));
        Assert.Contains(posts, x => x.Path.EndsWith("/backends", StringComparison.Ordinal));
        Assert.Contains(posts, x => x.Path.EndsWith("/servers", StringComparison.Ordinal));
        Assert.Contains(posts, x => x.Path.EndsWith("/frontends", StringComparison.Ordinal));
        Assert.Contains(posts, x => x.Path.EndsWith("/binds", StringComparison.Ordinal));
        Assert.Contains(posts, x => x.Path.EndsWith("/acls/0", StringComparison.Ordinal));
        Assert.Contains(posts,
            x => x.Path.EndsWith("/backend_switching_rules/0", StringComparison.Ordinal));

        var backend = Body(posts.Single(x =>
            x.Path.EndsWith("/backends", StringComparison.Ordinal)));
        Assert.Equal("be_test", backend.GetProperty("name").GetString());
        Assert.Equal("http", backend.GetProperty("mode").GetString());
        Assert.Equal("http", backend.GetProperty("from").GetString());

        var server = Body(posts.Single(x =>
            x.Path.EndsWith("/servers", StringComparison.Ordinal)));
        Assert.Equal("srv_be_test", server.GetProperty("name").GetString());
        Assert.Equal("10.0.0.5", server.GetProperty("address").GetString());
        Assert.Equal(8080, server.GetProperty("port").GetInt32());
        Assert.Equal("enabled", server.GetProperty("check").GetString());

        var frontend = Body(posts.Single(x =>
            x.Path.EndsWith("/frontends", StringComparison.Ordinal)));
        Assert.Equal("fe_test", frontend.GetProperty("name").GetString());
        Assert.Equal("http", frontend.GetProperty("mode").GetString());
        Assert.Equal("be_test", frontend.GetProperty("default_backend").GetString());

        var bind = Body(posts.Single(x =>
            x.Path.EndsWith("/binds", StringComparison.Ordinal)));
        Assert.Equal(443, bind.GetProperty("port").GetInt32());
        Assert.False(bind.TryGetProperty("address", out _));

        var acl = Body(posts.Single(x =>
            x.Path.EndsWith("/acls/0", StringComparison.Ordinal)));
        Assert.Equal("h_app_example", acl.GetProperty("acl_name").GetString());
        Assert.Equal("var(txn.host)", acl.GetProperty("criterion").GetString());
        Assert.Equal("-m str app.example", acl.GetProperty("value").GetString());

        var rule = Body(posts.Single(x =>
            x.Path.EndsWith("/backend_switching_rules/0", StringComparison.Ordinal)));
        Assert.Equal("be_test", rule.GetProperty("name").GetString());
        Assert.Equal("if", rule.GetProperty("cond").GetString());
        Assert.Equal("h_app_example { path_beg / }",
            rule.GetProperty("cond_test").GetString());

        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
        Assert.DoesNotContain(handler.Requests, x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task ApplyConfig_rejects_new_backend_without_server_address()
    {
        var handler = new ConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);
        var input = new HaproxyConfigInput(
            "fe_test", true, "http", ":443",
            "be_test", true, "http",
            null, null, 8080,
            "app.example", "/");

        await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyConfigAsync(input, CancellationToken.None, 1));
    }

    [Fact]
    public async Task ApplyConfig_rejects_tcp_frontend_with_host()
    {
        var handler = new ConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);
        var input = new HaproxyConfigInput(
            "fe_tcp", true, "tcp", ":443",
            "be_tcp", true, "tcp",
            null, "10.0.0.5", 8080,
            "app.example", null);

        await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyConfigAsync(input, CancellationToken.None, 1));
    }

    [Fact]
    public async Task ApplyConfig_rejects_missing_existing_frontend()
    {
        var handler = new ConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);
        var input = new HaproxyConfigInput(
            "fe_missing", false, null, null,
            "be_test", true, "http",
            null, "10.0.0.5", 8080,
            "app.example", "/");

        await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyConfigAsync(input, CancellationToken.None, 1));
    }

    [Fact]
    public async Task ApplyConfig_rejects_bind_used_by_another_frontend()
    {
        var handler = new ConfigHandler
        {
            Frontends =
                """[{"name":"fe_https","binds":{"bind_1":{"port":443}}}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);
        var input = new HaproxyConfigInput(
            "fe_test", true, "http", ":443",
            "be_test", true, "http",
            null, "10.0.0.5", 8080,
            "app.example", "/");

        await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyConfigAsync(input, CancellationToken.None, 1));

        Assert.DoesNotContain(handler.Requests, x =>
            x.Method == HttpMethod.Post &&
            x.Path.EndsWith("/transactions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApplyConfig_creates_ssl_bind()
    {
        var handler = new ConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);
        var input = new HaproxyConfigInput(
            "fe_test", true, "http", ":443",
            "be_test", true, "http",
            null, "10.0.0.5", 8080,
            "app.example", "/",
            true, "/etc/haproxy/certs/test.pem", "h2,http/1.1");

        var result = await client.ApplyConfigAsync(input, CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);

        var bind = Body(handler.Requests.Single(x =>
            x.Method == HttpMethod.Post &&
            x.Path.EndsWith("/binds", StringComparison.Ordinal)));
        Assert.Equal(443, bind.GetProperty("port").GetInt32());
        Assert.True(bind.GetProperty("ssl").GetBoolean());
        Assert.Equal("/etc/haproxy/certs/test.pem",
            bind.GetProperty("ssl_certificate").GetString());
        Assert.Equal("h2,http/1.1", bind.GetProperty("alpn").GetString());
    }

    [Fact]
    public async Task ApplyConfig_rejects_ssl_bind_without_certificate()
    {
        var handler = new ConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);
        var input = new HaproxyConfigInput(
            "fe_test", true, "http", ":443",
            "be_test", true, "http",
            null, "10.0.0.5", 8080,
            "app.example", "/",
            true);

        await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyConfigAsync(input, CancellationToken.None, 1));
    }

    [Fact]
    public async Task UpdateRoute_updates_unique_acl_and_rule()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http"}]""",
            Backends = """[{"name":"be_old","mode":"http"},{"name":"be_new","mode":"http"}]""",
            Acls = """[{"acl_name":"h_shop","criterion":"var(txn.host)","value":"-m str old.example","index":0}]""",
            Rules = """[{"name":"be_old","cond":"if","cond_test":"h_shop { path_beg /old }","index":0}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateRouteAsync(
            "fe_https", "old.example", "/old", "be_old",
            new HaproxyRouteUpdateInput("new.example", "/new", "be_new"),
            CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);
        Assert.Equal("succeeded", result.Status);

        var aclPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/acls/0");
        Assert.Contains("transaction_id=tx1", aclPut.Query);
        Assert.DoesNotContain("version=", aclPut.Query);
        var aclBody = Body(aclPut);
        Assert.Equal("h_shop", aclBody.GetProperty("acl_name").GetString());
        Assert.Equal("var(txn.host)", aclBody.GetProperty("criterion").GetString());
        Assert.Equal("-m str new.example", aclBody.GetProperty("value").GetString());

        var rulePut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/backend_switching_rules/0");
        Assert.Contains("transaction_id=tx1", rulePut.Query);
        Assert.DoesNotContain("version=", rulePut.Query);
        var ruleBody = Body(rulePut);
        Assert.Equal("be_new", ruleBody.GetProperty("name").GetString());
        Assert.Equal("if", ruleBody.GetProperty("cond").GetString());
        Assert.Equal("h_shop { path_beg /new }",
            ruleBody.GetProperty("cond_test").GetString());

        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
        Assert.DoesNotContain(handler.Requests, x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task UpdateRoute_splits_shared_acl()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http"}]""",
            Backends = """[{"name":"be_old","mode":"http"},{"name":"be_new","mode":"http"}]""",
            Acls = """[{"acl_name":"h_shop","criterion":"var(txn.host)","value":"-m str a.example b.example","index":0}]""",
            Rules = """[{"name":"be_old","cond":"if","cond_test":"h_shop","index":0}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateRouteAsync(
            "fe_https", "a.example", "/", "be_old",
            new HaproxyRouteUpdateInput("a2.example", "/new", "be_new"),
            CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);

        var aclPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/acls/0");
        var aclPutBody = Body(aclPut);
        Assert.Equal("h_shop", aclPutBody.GetProperty("acl_name").GetString());
        Assert.Equal("-m str b.example",
            aclPutBody.GetProperty("value").GetString());

        var aclPost = handler.Requests.Single(x =>
            x.Method == HttpMethod.Post &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/acls/1");
        var aclPostBody = Body(aclPost);
        Assert.Equal("h_a2_example",
            aclPostBody.GetProperty("acl_name").GetString());
        Assert.Equal("-m str a2.example",
            aclPostBody.GetProperty("value").GetString());

        var rulePost = handler.Requests.Single(x =>
            x.Method == HttpMethod.Post &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/backend_switching_rules/1");
        var rulePostBody = Body(rulePost);
        Assert.Equal("be_new", rulePostBody.GetProperty("name").GetString());
        Assert.Equal("h_a2_example { path_beg /new }",
            rulePostBody.GetProperty("cond_test").GetString());

        Assert.DoesNotContain(handler.Requests, x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task UpdateRoute_rejects_missing_route()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http"}]""",
            Backends = """[{"name":"be_old","mode":"http"}]""",
            Acls = """[{"acl_name":"h_shop","criterion":"var(txn.host)","value":"-m str other.example","index":0}]""",
            Rules = "[]"
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        await Assert.ThrowsAsync<ApiException>(() =>
            client.UpdateRouteAsync(
                "fe_https", "old.example", "/", "be_old",
                new HaproxyRouteUpdateInput("new.example", "/", "be_old"),
                CancellationToken.None, 1));
    }

    [Fact]
    public async Task UpdateRoute_returns_unchanged_without_transaction()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http"}]""",
            Backends = """[{"name":"be_shop","mode":"http"}]""",
            Acls = """[{"acl_name":"h_shop","criterion":"var(txn.host)","value":"-m str shop.example","index":0}]""",
            Rules = """[{"name":"be_shop","cond":"if","cond_test":"h_shop { path_beg / }","index":0}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateRouteAsync(
            "fe_https", "shop.example", "/", "be_shop",
            new HaproxyRouteUpdateInput("shop.example", "/", "be_shop"),
            CancellationToken.None, 1);

        Assert.Equal("unchanged", result.Status);
        Assert.DoesNotContain(handler.Requests, x =>
            x.Method == HttpMethod.Post &&
            x.Path.EndsWith("/transactions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateDefaultBackend_replaces_frontend_default_backend()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http","default_backend":"be_old","balance":"roundrobin"}]""",
            Backends = """[{"name":"be_old","mode":"http"},{"name":"be_new","mode":"http"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateDefaultBackendAsync(
            "fe_https", "be_new", CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);
        Assert.Equal("succeeded", result.Status);

        var frontendPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https");
        Assert.Contains("transaction_id=tx1", frontendPut.Query);
        var frontendBody = Body(frontendPut);
        Assert.Equal("fe_https", frontendBody.GetProperty("name").GetString());
        Assert.Equal("be_new",
            frontendBody.GetProperty("default_backend").GetString());
        Assert.Equal("roundrobin",
            frontendBody.GetProperty("balance").GetString());

        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
    }

    [Fact]
    public async Task UpdateDefaultBackend_rejects_unknown_backend()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http","default_backend":"be_old"}]""",
            Backends = """[{"name":"be_old","mode":"http"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        await Assert.ThrowsAsync<ApiException>(() =>
            client.UpdateDefaultBackendAsync(
                "fe_https", "be_missing", CancellationToken.None, 1));
    }

    [Fact]
    public async Task CreateBind_generates_name_and_commits()
    {
        var handler = new BindCrudHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.CreateBindAsync(
            "fe_https", new HaproxyBindInput(null, 19443, false, null, null),
            CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);
        Assert.Equal("succeeded", result.Status);

        var post = handler.Requests.Single(x =>
            x.Method == HttpMethod.Post &&
            x.Path.EndsWith("/frontends/fe_https/binds", StringComparison.Ordinal));
        Assert.Contains("transaction_id=tx1", post.Query);
        var body = Body(post);
        Assert.Equal("bind_19443", body.GetProperty("name").GetString());
        Assert.Equal(19443, body.GetProperty("port").GetInt32());
        Assert.False(body.TryGetProperty("address", out _));
        Assert.False(body.TryGetProperty("ssl", out _));

        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
        Assert.DoesNotContain(handler.Requests, x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task CreateBind_rejects_conflicting_port()
    {
        var handler = new BindCrudHandler
        {
            FrontendBinds = """[{"name":"bind_1","port":19443}]""",
            Frontends =
                """[{"name":"fe_https","binds":{"bind_1":{"name":"bind_1","port":19443}}}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.CreateBindAsync(
                "fe_https", new HaproxyBindInput(null, 19443, false, null, null),
                CancellationToken.None, 1));

        Assert.Equal(409, exception.StatusCode);
        Assert.DoesNotContain(handler.Requests, x =>
            x.Method == HttpMethod.Post &&
            x.Path.EndsWith("/transactions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateBind_preserves_name_and_commits()
    {
        var handler = new BindCrudHandler
        {
            FrontendBinds = """[{"name":"bind_1","port":443}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateBindAsync(
            "fe_https", "bind_1",
            new HaproxyBindInput("0.0.0.0", 8080, false, null, null),
            CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);

        var put = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/binds/bind_1");
        Assert.Contains("transaction_id=tx1", put.Query);
        var body = Body(put);
        Assert.Equal("bind_1", body.GetProperty("name").GetString());
        Assert.Equal(8080, body.GetProperty("port").GetInt32());
        Assert.Equal("0.0.0.0", body.GetProperty("address").GetString());
    }

    [Fact]
    public async Task UpdateBind_accepts_existing_colon_name()
    {
        var handler = new BindCrudHandler
        {
            FrontendBinds =
                """[{"name":":8443","port":8443,"ssl":true,"ssl_certificate":"/etc/haproxy/certs/test.pem","alpn":"h2"}]""",
            Frontends =
                """[{"name":"fe_https","binds":{":8443":{"name":":8443","port":8443}}}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateBindAsync(
            "fe_https", ":8443",
            new HaproxyBindInput(
                null, 8443, true, "/etc/haproxy/certs/test.pem", "h2"),
            CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);
        var put = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path.Contains("/frontends/fe_https/binds/", StringComparison.Ordinal));
        Assert.Contains("transaction_id=tx1", put.Query);
        Assert.Equal(":8443", Body(put).GetProperty("name").GetString());
    }

    [Fact]
    public async Task DeleteBind_rejects_last_bind()
    {
        var handler = new BindCrudHandler
        {
            FrontendBinds = """[{"name":"bind_1","port":443}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteBindAsync("fe_https", "bind_1", CancellationToken.None, 1));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("almeno un bind", exception.Message);
        Assert.DoesNotContain(handler.Requests, x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task UpdateFrontend_preserves_unmodeled_fields()
    {
        var handler = new BindCrudHandler
        {
            Frontend =
                """{"name":"fe_https","mode":"http","default_backend":"be_old","balance":"roundrobin","maxconn":2000}""",
            Backends =
                """[{"name":"be_old","mode":"http"},{"name":"be_new","mode":"http"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateFrontendAsync(
            "fe_https", new HaproxyFrontendUpdateInput("http", "be_new"),
            CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);

        var put = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https");
        Assert.Contains("transaction_id=tx1", put.Query);
        var body = Body(put);
        Assert.Equal("http", body.GetProperty("mode").GetString());
        Assert.Equal("be_new", body.GetProperty("default_backend").GetString());
        Assert.Equal("roundrobin", body.GetProperty("balance").GetString());
        Assert.Equal(2000, body.GetProperty("maxconn").GetInt32());
    }

    [Fact]
    public async Task DeleteRoute_deletes_rule_and_acl_for_unique_host()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http"}]""",
            Backends = """[{"name":"be_old","mode":"http"}]""",
            Acls = """[{"acl_name":"h_shop","criterion":"var(txn.host)","value":"-m str old.example","index":0}]""",
            Rules = """[{"name":"be_old","cond":"if","cond_test":"h_shop { path_beg / }","index":0}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.DeleteRouteAsync(
            "fe_https", "old.example", "/", "be_old", CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);

        var ruleDelete = handler.Requests.Single(x =>
            x.Method == HttpMethod.Delete &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/backend_switching_rules/0");
        Assert.Contains("transaction_id=tx1", ruleDelete.Query);

        var aclDelete = handler.Requests.Single(x =>
            x.Method == HttpMethod.Delete &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/acls/0");
        Assert.Contains("transaction_id=tx1", aclDelete.Query);

        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
    }

    [Fact]
    public async Task DeleteRoute_removes_host_from_shared_acl()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http"}]""",
            Backends = """[{"name":"be_old","mode":"http"}]""",
            Acls = """[{"acl_name":"h_shop","criterion":"var(txn.host)","value":"-m str a.example b.example","index":0}]""",
            Rules = """[{"name":"be_old","cond":"if","cond_test":"h_shop { path_beg / }","index":0}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.DeleteRouteAsync(
            "fe_https", "a.example", "/", "be_old", CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);

        var aclPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/acls/0");
        Assert.Contains("transaction_id=tx1", aclPut.Query);
        Assert.DoesNotContain("version=", aclPut.Query);
        var aclBody = Body(aclPut);
        Assert.Equal("h_shop", aclBody.GetProperty("acl_name").GetString());
        Assert.Equal("var(txn.host)", aclBody.GetProperty("criterion").GetString());
        Assert.Equal("-m str b.example", aclBody.GetProperty("value").GetString());

        Assert.DoesNotContain(handler.Requests, x => x.Method == HttpMethod.Delete);
        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
    }

    [Fact]
    public async Task DeleteRoute_keeps_acl_when_other_rules_reference_it()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http"}]""",
            Backends = """[{"name":"be_old","mode":"http"},{"name":"be_other","mode":"http"}]""",
            Acls = """[{"acl_name":"h_shop","criterion":"var(txn.host)","value":"-m str a.example","index":0}]""",
            Rules = """[{"name":"be_old","cond":"if","cond_test":"h_shop { path_beg /one }","index":0},{"name":"be_other","cond":"if","cond_test":"h_shop { path_beg /two }","index":1}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.DeleteRouteAsync(
            "fe_https", "a.example", "/one", "be_old", CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);

        var ruleDelete = handler.Requests.Single(x =>
            x.Method == HttpMethod.Delete &&
            x.Path == "/v3/services/haproxy/configuration/frontends/fe_https/backend_switching_rules/0");
        Assert.Contains("transaction_id=tx1", ruleDelete.Query);

        Assert.DoesNotContain(handler.Requests, x =>
            x.Method == HttpMethod.Delete &&
            x.Path.EndsWith("/acls/0", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path.EndsWith("/acls/0", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
    }

    [Fact]
    public async Task DeleteRoute_rejects_missing_route()
    {
        var handler = new RouteUpdateHandler
        {
            Frontends = """[{"name":"fe_https","mode":"http"}]""",
            Backends = """[{"name":"be_old","mode":"http"}]""",
            Acls = """[{"acl_name":"h_shop","criterion":"var(txn.host)","value":"-m str other.example","index":0}]""",
            Rules = "[]"
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteRouteAsync(
                "fe_https", "old.example", "/", "be_old",
                CancellationToken.None, 1));
    }

    [Fact]
    public async Task ReadConfiguration_reads_full_sections_raw_and_reloads()
    {
        var handler = new FakeHandler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}""",
            ["/v3/services/haproxy/configuration/global"] =
                """{"daemon":true,"maxconn":2048}""",
            ["/v3/services/haproxy/configuration/defaults"] =
                """[{"name":"http","mode":"http"}]""",
            ["/v3/services/haproxy/configuration/frontends"] =
                """[{"name":"fe_https","binds":[{"name":"bind_1","port":443}]}]""",
            ["/v3/services/haproxy/configuration/backends"] =
                """[{"name":"be_shop","servers":{"web01":{"name":"web01","address":"10.0.0.1","port":8080}}}]""",
            ["/v3/services/haproxy/configuration/raw"] =
                "global\n    daemon\n\ndefaults\n    mode http\n",
            ["/v3/services/haproxy/reloads"] =
                """[{"id":"r1","reload_timestamp":1730000000,"status":"succeeded","response":""}]"""
        });
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.ReadConfigurationAsync(CancellationToken.None);

        Assert.Contains("daemon", result.Raw, StringComparison.Ordinal);
        Assert.NotNull(result.Global);
        Assert.Single(result.Defaults);
        Assert.Single(result.Frontends);
        Assert.Single(result.Backends);
        var reload = Assert.Single(result.Reloads);
        Assert.Equal("r1", reload.Id);
        Assert.Equal(1730000000, reload.ReloadTimestamp);
        Assert.Equal("succeeded", reload.Status);
        Assert.Null(reload.Response);
        Assert.Contains(handler.Requests, x =>
            x.Path == "/v3/services/haproxy/configuration/frontends" &&
            x.Query.Contains("full_section=true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadConfiguration_can_skip_raw_for_operators()
    {
        var handler = new FakeHandler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}""",
            ["/v3/services/haproxy/configuration/global"] =
                """{"daemon":true}""",
            ["/v3/services/haproxy/configuration/defaults"] = "[]",
            ["/v3/services/haproxy/configuration/frontends"] = "[]",
            ["/v3/services/haproxy/configuration/backends"] = "[]",
            ["/v3/services/haproxy/reloads"] = "[]"
        });
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.ReadConfigurationAsync(
            includeRaw: false, CancellationToken.None);

        Assert.Equal("", result.Raw);
        Assert.DoesNotContain(handler.Requests, request =>
            request.Path.EndsWith("/configuration/raw", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_merges_configured_and_runtime_servers()
    {
        var handler = new FakeHandler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}""",
            ["/v3/services/haproxy/configuration/version"] = "1",
            ["/v3/services/haproxy/configuration/frontends"] = "[]",
            ["/v3/services/haproxy/configuration/backends"] =
                """[{"name":"be_shop","servers":{"web01":{"name":"web01","address":"10.0.0.1","port":8080,"check":"enabled","weight":10,"backup":true}}}]""",
            ["/v3/services/haproxy/stats/native"] = """
                {"stats":[
                  {"type":"server","backend_name":"be_shop","name":"web01","stats":{"addr":"10.0.0.1:8080","status":"UP","check_status":"200","weight":10}},
                  {"type":"server","backend_name":"be_shop","name":"web02","stats":{"addr":"10.0.0.2:8080","status":"DOWN","check_status":"503","weight":1}}
                ]}
                """,
            ["/v3/services/haproxy/storage/ssl_certificates"] = "[]"
        });
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.RefreshAsync(CancellationToken.None);

        Assert.Equal(2, result.Servers.Count);
        var configured = result.Servers.Single(x => x.Server == "web01");
        Assert.True(configured.Configured);
        Assert.True(configured.Runtime);
        Assert.Equal("enabled", configured.Check);
        Assert.True(configured.Backup);
        Assert.Equal("UP", configured.Status);
        Assert.Equal(10, configured.Weight);
        Assert.Equal("10.0.0.1:8080", configured.Address);

        var runtimeOnly = result.Servers.Single(x => x.Server == "web02");
        Assert.False(runtimeOnly.Configured);
        Assert.True(runtimeOnly.Runtime);
        Assert.Null(runtimeOnly.Check);
        Assert.False(runtimeOnly.Backup);
        Assert.Equal("DOWN", runtimeOnly.Status);

        Assert.Contains(handler.Requests, x =>
            x.Path == "/v3/services/haproxy/configuration/backends" &&
            x.Query.Contains("full_section=true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateBackend_preserves_unmodeled_fields()
    {
        var handler = new BackendCrudHandler
        {
            Backend = """{"name":"be_shop","mode":"http","balance":"roundrobin","httpchk_params":{"method":"GET","uri":"/health"}}"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateBackendAsync(
            "be_shop", new HaproxyBackendUpdateInput("tcp"),
            CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);
        Assert.Equal("succeeded", result.Status);

        var put = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop");
        Assert.Contains("transaction_id=tx1", put.Query);
        Assert.DoesNotContain("version=", put.Query);
        var body = Body(put);
        Assert.Equal("be_shop", body.GetProperty("name").GetString());
        Assert.Equal("tcp", body.GetProperty("mode").GetString());
        Assert.Equal("roundrobin", body.GetProperty("balance").GetString());
        Assert.Equal("GET",
            body.GetProperty("httpchk_params").GetProperty("method").GetString());
        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
    }

    [Fact]
    public async Task CreateBackend_creates_in_transaction_with_balance()
    {
        var handler = new BackendCollectionHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.CreateBackendAsync(
            new HaproxyBackendCreateInput("be_new", "http", "leastconn"),
            CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);

        var post = handler.Requests.Single(x =>
            x.Method == HttpMethod.Post &&
            x.Path == "/v3/services/haproxy/configuration/backends");
        Assert.Contains("transaction_id=tx1", post.Query);
        var body = Body(post);
        Assert.Equal("be_new", body.GetProperty("name").GetString());
        Assert.Equal("http", body.GetProperty("mode").GetString());
        Assert.Equal("leastconn",
            body.GetProperty("balance").GetProperty("algorithm").GetString());
        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
    }

    [Fact]
    public async Task CreateBackend_rejects_existing_name()
    {
        var handler = new BackendCollectionHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.CreateBackendAsync(
                new HaproxyBackendCreateInput("be_shop", "http", null),
                CancellationToken.None, 1));

        Assert.Equal(StatusCodes.Status409Conflict, exception.StatusCode);
        Assert.DoesNotContain(handler.Requests, x =>
            x.Method == HttpMethod.Post &&
            x.Path == "/v3/services/haproxy/configuration/backends");
    }

    [Fact]
    public async Task DeleteBackend_deletes_in_transaction()
    {
        var handler = new BackendCollectionHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.DeleteBackendAsync(
            "be_shop", CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);

        var delete = handler.Requests.Single(x =>
            x.Method == HttpMethod.Delete &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop");
        Assert.Contains("transaction_id=tx1", delete.Query);
        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
    }

    [Fact]
    public async Task DeleteBackend_rejects_backend_used_as_default_backend()
    {
        var handler = new BackendCollectionHandler
        {
            Frontends = """[{"name":"fe_https","default_backend":"be_shop"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteBackendAsync("be_shop", CancellationToken.None, 1));

        Assert.Equal(StatusCodes.Status409Conflict, exception.StatusCode);
        Assert.Equal("backend_in_use", exception.Code);
        Assert.Contains("default_backend", exception.Message);
        Assert.Contains("fe_https", exception.Message);
        Assert.DoesNotContain(handler.Requests,
            x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task DeleteBackend_rejects_backend_used_by_raw_use_backend_rule()
    {
        var handler = new BackendCollectionHandler
        {
            Frontends = """[{"name":"fe_https"}]""",
            Rules =
                """[{"name":"be_shop","cond":"if","cond_test":"h_shop { path_beg /app/ }"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteBackendAsync("be_shop", CancellationToken.None, 1));

        Assert.Equal(StatusCodes.Status409Conflict, exception.StatusCode);
        Assert.Equal("backend_in_use", exception.Code);
        Assert.Contains("path_beg /app/", exception.Message);
        Assert.DoesNotContain(handler.Requests,
            x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task DeleteBackend_rejects_missing_backend()
    {
        var handler = new BackendCollectionHandler
        {
            Backends = """[{"name":"be_other","mode":"http"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteBackendAsync("be_shop", CancellationToken.None, 1));

        Assert.Equal(StatusCodes.Status404NotFound, exception.StatusCode);
        Assert.DoesNotContain(handler.Requests,
            x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task DeleteBackend_lists_two_raw_rules_of_the_same_frontend()
    {
        // Same frontend, same backend, two rules with the same condition text
        // but opposite spellings: the flattened route view would collapse them
        // to one entry and lose the if/unless.
        var handler = new BackendCollectionHandler
        {
            Frontends = """[{"name":"fe_https"}]""",
            Rules =
                """[{"name":"be_shop","cond":"if","cond_test":"h_shop"},{"name":"be_shop","cond":"unless","cond_test":"h_shop"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteBackendAsync("be_shop", CancellationToken.None, 1));

        Assert.Equal("backend_in_use", exception.Code);
        Assert.Contains("use_backend if h_shop", exception.Message);
        Assert.Contains("use_backend unless h_shop", exception.Message);
        Assert.Equal(2, exception.Message.Split("frontend fe_https").Length - 1);
    }

    [Fact]
    public async Task DeleteBackend_renders_an_unconditional_rule_as_such()
    {
        var handler = new BackendCollectionHandler
        {
            Frontends = """[{"name":"fe_https"}]""",
            Rules = """[{"name":"be_shop"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteBackendAsync("be_shop", CancellationToken.None, 1));

        Assert.Contains("frontend fe_https (use_backend)", exception.Message);
        Assert.DoesNotContain("(/)", exception.Message);
        Assert.DoesNotContain("()", exception.Message);
    }

    [Fact]
    public async Task DeleteBackend_skips_the_snapshot_when_the_delete_is_refused()
    {
        var handler = new BackendCollectionHandler
        {
            Frontends = """[{"name":"fe_https","default_backend":"be_shop"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);
        var snapshotCalls = 0;

        await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteBackendAsync("be_shop", CancellationToken.None, 1,
                _ =>
                {
                    snapshotCalls++;
                    return Task.CompletedTask;
                }));

        Assert.Equal(0, snapshotCalls);
        Assert.DoesNotContain(handler.Requests,
            x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task DeleteServer_fails_when_the_snapshot_cannot_be_taken()
    {
        var handler = new BackendCrudHandler { Servers = """[{"name":"srv1"}]""" };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteServerAsync("be_shop", "srv1", CancellationToken.None, 1,
                _ => throw new ApiException(
                    StatusCodes.Status502BadGateway, "haproxy_config_failed",
                    "Snapshot pre-eliminazione non disponibile.")));

        Assert.Equal(StatusCodes.Status502BadGateway, exception.StatusCode);
        Assert.DoesNotContain(handler.Requests,
            x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public void RequireSnapshotSource_refuses_a_missing_version_or_body()
    {
        Assert.Throws<ApiException>(() =>
            HaproxyEndpoints.RequireSnapshotSource(null, "global\n"));
        Assert.Throws<ApiException>(() =>
            HaproxyEndpoints.RequireSnapshotSource(3, ""));
        // Both present: the snapshot can be taken.
        HaproxyEndpoints.RequireSnapshotSource(3, "global\n");
    }

    [Fact]
    public async Task DeleteBackend_fails_when_the_snapshot_cannot_be_taken()
    {
        var handler = new BackendCollectionHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        // The handler answers the raw read with an empty configuration: the
        // snapshot would be meaningless, so the delete must not start.
        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteBackendAsync("be_shop", CancellationToken.None, 1,
                _ => throw new ApiException(
                    StatusCodes.Status502BadGateway, "haproxy_config_failed",
                    "Snapshot pre-eliminazione non disponibile.")));

        Assert.Equal(StatusCodes.Status502BadGateway, exception.StatusCode);
        Assert.Equal("haproxy_config_failed", exception.Code);
        Assert.DoesNotContain(handler.Requests,
            x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task DeleteBackend_snapshots_right_before_the_transaction()
    {
        var handler = new BackendCollectionHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);
        var snapshotCalls = 0;
        var snapshotBeforeTransaction = false;

        var result = await client.DeleteBackendAsync(
            "be_shop", CancellationToken.None, 1,
            _ =>
            {
                snapshotCalls++;
                snapshotBeforeTransaction = !handler.Requests.Any(x =>
                    x.Method == HttpMethod.Post &&
                    x.Path == "/v3/services/haproxy/transactions");
                return Task.CompletedTask;
            });

        Assert.Equal("r1", result.ReloadId);
        Assert.Equal(1, snapshotCalls);
        Assert.True(snapshotBeforeTransaction);
    }

    [Fact]
    public async Task UpdateBackend_sets_balance_and_preserves_unmodeled_fields()
    {
        var handler = new BackendCollectionHandler
        {
            Backend =
                """{"name":"be_shop","mode":"http","balance":{"algorithm":"roundrobin"},"retries":3,"server_timeout":60000}"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        await client.UpdateBackendAsync(
            "be_shop", new HaproxyBackendUpdateInput("http", "leastconn"),
            CancellationToken.None, 1);

        var put = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop");
        var body = Body(put);
        Assert.Equal("leastconn",
            body.GetProperty("balance").GetProperty("algorithm").GetString());
        Assert.Equal(3, body.GetProperty("retries").GetInt32());
        Assert.Equal(60000, body.GetProperty("server_timeout").GetInt32());
    }

    [Fact]
    public async Task UpdateBackend_without_balance_keeps_the_existing_one()
    {
        var handler = new BackendCollectionHandler
        {
            Backend =
                """{"name":"be_shop","mode":"http","balance":{"algorithm":"roundrobin"},"retries":3,"server_timeout":60000}"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        await client.UpdateBackendAsync(
            "be_shop", new HaproxyBackendUpdateInput("tcp"),
            CancellationToken.None, 1);

        var put = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop");
        var body = Body(put);
        Assert.Equal("roundrobin",
            body.GetProperty("balance").GetProperty("algorithm").GetString());
        Assert.Equal("tcp", body.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task CreateServer_creates_with_check_weight_backup()
    {
        var handler = new BackendCrudHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.CreateServerAsync(
            "be_shop",
            new HaproxyServerInput("srv_new", "10.0.0.9", 8080, true, 20, true),
            CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);

        var post = handler.Requests.Single(x =>
            x.Method == HttpMethod.Post &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop/servers");
        Assert.Contains("transaction_id=tx1", post.Query);
        var body = Body(post);
        Assert.Equal("srv_new", body.GetProperty("name").GetString());
        Assert.Equal("10.0.0.9", body.GetProperty("address").GetString());
        Assert.Equal(8080, body.GetProperty("port").GetInt32());
        Assert.Equal("enabled", body.GetProperty("check").GetString());
        Assert.Equal(20, body.GetProperty("weight").GetInt32());
        Assert.Equal("enabled", body.GetProperty("backup").GetString());
        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
    }

    [Fact]
    public async Task UpdateServer_preserves_unmodeled_fields()
    {
        var handler = new BackendCrudHandler
        {
            Servers = """[{"name":"srv_a","address":"10.0.0.1","port":8080,"check":"enabled","ssl":"verify none","cookie":"s1"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateServerAsync(
            "be_shop", "srv_a",
            new HaproxyServerInput("srv_a", "10.0.0.2", 9090, false, 5, false),
            CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);

        var put = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop/servers/srv_a");
        Assert.Contains("transaction_id=tx1", put.Query);
        var body = Body(put);
        Assert.Equal("srv_a", body.GetProperty("name").GetString());
        Assert.Equal("10.0.0.2", body.GetProperty("address").GetString());
        Assert.Equal(9090, body.GetProperty("port").GetInt32());
        Assert.Equal("disabled", body.GetProperty("check").GetString());
        Assert.Equal(5, body.GetProperty("weight").GetInt32());
        Assert.Equal("disabled", body.GetProperty("backup").GetString());
        Assert.Equal("verify none", body.GetProperty("ssl").GetString());
        Assert.Equal("s1", body.GetProperty("cookie").GetString());
    }

    [Fact]
    public async Task DeleteServer_deletes()
    {
        var handler = new BackendCrudHandler
        {
            Servers =
                """[{"name":"srv_a","address":"10.0.0.1","port":8080,"check":"enabled"}]"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.DeleteServerAsync(
            "be_shop", "srv_a", CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);

        var delete = handler.Requests.Single(x =>
            x.Method == HttpMethod.Delete &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop/servers/srv_a");
        Assert.Contains("transaction_id=tx1", delete.Query);
        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/transactions/tx1");
    }

    [Fact]
    public async Task DeleteServer_rejects_missing_server()
    {
        var handler = new BackendCrudHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.DeleteServerAsync("be_shop", "srv_missing",
                CancellationToken.None, 1));

        Assert.Equal(404, exception.StatusCode);
        Assert.DoesNotContain(handler.Requests, x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task UpdateHealthCheck_http_sets_adv_check_and_send_expect()
    {
        var handler = new BackendCrudHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateHealthCheckAsync(
            "be_shop",
            new HaproxyHealthCheckInput(
                "http", "GET", "/health", "phase5.example", "200"),
            CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);

        var backendPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop");
        Assert.Equal("httpchk",
            Body(backendPut).GetProperty("adv_check").GetString());

        var httpPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop/http_checks");
        var checks = Body(httpPut);
        Assert.Equal(2, checks.GetArrayLength());
        var send = checks[0];
        Assert.Equal("send", send.GetProperty("type").GetString());
        Assert.Equal("GET", send.GetProperty("method").GetString());
        Assert.Equal("/health", send.GetProperty("uri").GetString());
        var header = send.GetProperty("headers")[0];
        Assert.Equal("Host", header.GetProperty("name").GetString());
        Assert.Equal("phase5.example", header.GetProperty("fmt").GetString());
        var expect = checks[1];
        Assert.Equal("expect", expect.GetProperty("type").GetString());
        Assert.Equal("status", expect.GetProperty("match").GetString());
        Assert.Equal("200", expect.GetProperty("pattern").GetString());

        var tcpPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop/tcp_checks");
        Assert.Equal(0, Body(tcpPut).GetArrayLength());
    }

    [Fact]
    public async Task UpdateHealthCheck_none_clears()
    {
        var handler = new BackendCrudHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.UpdateHealthCheckAsync(
            "be_shop",
            new HaproxyHealthCheckInput("none", null, null, null, null),
            CancellationToken.None, 1);

        Assert.Equal("succeeded", result.Status);

        var backendPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop");
        var body = Body(backendPut);
        Assert.True(body.TryGetProperty("adv_check", out var advCheck));
        Assert.Equal(JsonValueKind.Null, advCheck.ValueKind);

        var httpPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop/http_checks");
        Assert.Equal(0, Body(httpPut).GetArrayLength());
        var tcpPut = handler.Requests.Single(x =>
            x.Method == HttpMethod.Put &&
            x.Path == "/v3/services/haproxy/configuration/backends/be_shop/tcp_checks");
        Assert.Equal(0, Body(tcpPut).GetArrayLength());
    }

    [Fact]
    public async Task GetRaw_returns_config()
    {
        var handler = new RawConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var raw = await client.GetRawConfigurationAsync(CancellationToken.None);

        Assert.Contains("normalize-uri path-merge-slashes", raw.Raw);
        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Get &&
            x.Path == "/v3/services/haproxy/configuration/raw");
    }

    [Fact]
    public async Task ValidateRaw_sends_text_plain_and_only_validate()
    {
        var handler = new RawConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        await client.ValidateRawConfigurationAsync("global\n", CancellationToken.None);

        var post = handler.Requests.Single(x =>
            x.Method == HttpMethod.Post &&
            x.Path == "/v3/services/haproxy/configuration/raw");
        Assert.Contains("only_validate=true", post.Query);
        Assert.Equal("text/plain", post.ContentType);
        Assert.Equal("global\n", post.Body);
    }

    [Fact]
    public async Task ValidateRaw_maps_400_message_to_argument_exception()
    {
        var handler = new RawConfigHandler
        {
            ValidateError =
                """{"code":400,"message":"config: unknown normalizer 'bogus-normalizer' at line 5"}"""
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            client.ValidateRawConfigurationAsync("global\n", CancellationToken.None));

        Assert.Contains("unknown normalizer", exception.Message);
        Assert.Contains("line 5", exception.Message);
    }

    [Fact]
    public async Task ApplyRaw_sends_version_force_reload_and_waits_reload()
    {
        var handler = new RawConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var result = await client.ApplyRawConfigurationAsync(
            "global\n", CancellationToken.None, 1);

        Assert.Equal("r1", result.ReloadId);
        Assert.Equal("succeeded", result.Status);

        var post = handler.Requests.Single(x =>
            x.Method == HttpMethod.Post &&
            x.Path == "/v3/services/haproxy/configuration/raw");
        Assert.Contains("version=1", post.Query);
        Assert.Contains("force_reload=true", post.Query);
        Assert.Equal("text/plain", post.ContentType);
        Assert.Equal("global\n", post.Body);
        Assert.Contains(handler.Requests, x =>
            x.Method == HttpMethod.Get &&
            x.Path == "/v3/services/haproxy/reloads/r1");
    }

    [Fact]
    public async Task ApplyRaw_rejects_a_stale_expected_version()
    {
        var handler = new RawConfigHandler();
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            client.ApplyRawConfigurationAsync(
                "global\n", CancellationToken.None, expectedVersion: 2));

        Assert.Equal(409, exception.StatusCode);
        Assert.Equal("configuration_drift", exception.Code);
        Assert.DoesNotContain(handler.Requests, x =>
            x.Method == HttpMethod.Post &&
            x.Path == "/v3/services/haproxy/configuration/raw");
    }

    [Fact]
    public async Task SetServerState_v3_puts_admin_state_on_backend_server()
    {
        var handler = new FakeHandler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}""",
            ["/v3/services/haproxy/runtime/backends/be_shop/servers/web01"] = "{}"
        });
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        await client.SetServerStateAsync(
            "be_shop", "web01", "drain", CancellationToken.None);

        var put = handler.Requests.Single(x => x.Method == HttpMethod.Put);
        Assert.Equal(
            "/v3/services/haproxy/runtime/backends/be_shop/servers/web01",
            put.Path);
        Assert.Equal("", put.Query);
        Assert.Equal("""{"admin_state":"drain"}""", put.Body);
    }

    [Fact]
    public async Task SetServerState_v2_puts_admin_state_with_backend_query()
    {
        var handler = new FakeHandler(new Dictionary<string, string>
        {
            ["/v2/info"] = """{"api":{"version":"v2.0"}}""",
            ["/v2/services/haproxy/runtime/servers/web01"] = "{}"
        });
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v2" };
        await using var client = new HaproxyClient(http, instance);

        await client.SetServerStateAsync(
            "be_shop", "web01", "drain", CancellationToken.None);

        var put = handler.Requests.Single(x => x.Method == HttpMethod.Put);
        Assert.Equal("/v2/services/haproxy/runtime/servers/web01", put.Path);
        Assert.Equal("?backend=be_shop", put.Query);
        Assert.Equal("""{"admin_state":"drain"}""", put.Body);
    }

    [Fact]
    public async Task SetServerState_rejects_unsupported_state_without_http()
    {
        var handler = new FakeHandler(new Dictionary<string, string>
        {
            ["/v3/info"] = """{"api":{"version":"v3.0"}}"""
        });
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://haproxy.local/")
        };
        var instance = new HaproxyInstance { ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.SetServerStateAsync(
                "be_shop", "web01", "reload", CancellationToken.None));

        Assert.Empty(handler.Requests);
    }

    private static JsonElement Body(RecordedRequest request)
    {
        using var document = JsonDocument.Parse(request.Body);
        return document.RootElement.Clone();
    }

    private sealed record RecordedRequest(
        HttpMethod Method, string Path, string Query, string Body,
        string? ContentType = null);

    private sealed class ConfigHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];
        public string Frontends { get; set; } = "[]";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method, path, uri.Query, body));

            if (path == "/v3/info")
                return Json("""{"api":{"version":"v3.0"}}""");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/version")
                return Json("1");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/frontends")
                return Json(Frontends);
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/backends")
                return Json("[]");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/defaults")
                return Json("""[{"name":"http","mode":"http"}]""");
            if (request.Method == HttpMethod.Post &&
                path == "/v3/services/haproxy/transactions")
                return Json("""{"id":"tx1"}""", HttpStatusCode.Created);
            if (request.Method == HttpMethod.Put &&
                path == "/v3/services/haproxy/transactions/tx1")
            {
                var response = new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                response.Headers.Add("Reload-ID", "r1");
                return response;
            }
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/reloads/r1")
                return Json("""{"id":"r1","status":"succeeded"}""");
            if (uri.Query.Contains("version=", StringComparison.Ordinal) &&
                uri.Query.Contains("transaction_id=", StringComparison.Ordinal))
                return Json(
                    """{"code":400,"message":"both version and transaction specified"}""",
                    HttpStatusCode.BadRequest);
            if (request.Method == HttpMethod.Post)
                return Json("{}", HttpStatusCode.Created);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(
            string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }

    private sealed class RouteUpdateHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];
        public string Frontends { get; set; } = "[]";
        public string Backends { get; init; } = "[]";
        public string Acls { get; init; } = "[]";
        public string Rules { get; init; } = "[]";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method, path, uri.Query, body));

            if (path == "/v3/info")
                return Json("""{"api":{"version":"v3.0"}}""");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/version")
                return Json("1");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/frontends")
                return Json(Frontends);
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/backends")
                return Json(Backends);
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/frontends/fe_https/acls")
                return Json(Acls);
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/frontends/fe_https/backend_switching_rules")
                return Json(Rules);
            if (request.Method == HttpMethod.Post &&
                path == "/v3/services/haproxy/transactions")
                return Json("""{"id":"tx1"}""", HttpStatusCode.Created);
            if (uri.Query.Contains("version=", StringComparison.Ordinal) &&
                uri.Query.Contains("transaction_id=", StringComparison.Ordinal))
                return Json(
                    """{"code":400,"message":"both version and transaction specified"}""",
                    HttpStatusCode.BadRequest);
            if (request.Method == HttpMethod.Put &&
                path == "/v3/services/haproxy/configuration/frontends/fe_https")
            {
                Frontends = "[" + body + "]";
                return Json(body);
            }
            if (request.Method == HttpMethod.Put &&
                path == "/v3/services/haproxy/transactions/tx1")
            {
                var response = new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                response.Headers.Add("Reload-ID", "r1");
                return response;
            }
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/reloads/r1")
                return Json("""{"id":"r1","status":"succeeded"}""");
            if (request.Method == HttpMethod.Post ||
                request.Method == HttpMethod.Put ||
                request.Method == HttpMethod.Delete)
                return Json("{}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(
            string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }

    private sealed class BindCrudHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];
        public string FrontendBinds { get; set; } = "[]";
        public string Frontends { get; set; } =
            """[{"name":"fe_https","binds":{}}]""";
        public string Frontend { get; set; } =
            """{"name":"fe_https","mode":"http","default_backend":"be_old"}""";
        public string Backends { get; set; } =
            """[{"name":"be_old","mode":"http"}]""";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method, path, uri.Query, body));

            if (path == "/v3/info")
                return Json("""{"api":{"version":"v3.0"}}""");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/version")
                return Json("1");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/backends")
                return Json(Backends);
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/frontends")
                return Json(Frontends);
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/frontends/fe_https/binds")
                return Json(FrontendBinds);
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/frontends/fe_https")
                return Json(Frontend);
            if (request.Method == HttpMethod.Post &&
                path == "/v3/services/haproxy/transactions")
                return Json("""{"id":"tx1"}""", HttpStatusCode.Created);
            if (request.Method == HttpMethod.Put &&
                path == "/v3/services/haproxy/transactions/tx1")
            {
                var response = new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                response.Headers.Add("Reload-ID", "r1");
                return response;
            }
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/reloads/r1")
                return Json("""{"id":"r1","status":"succeeded"}""");
            if (request.Method == HttpMethod.Post ||
                request.Method == HttpMethod.Put ||
                request.Method == HttpMethod.Delete)
                return Json("{}", request.Method == HttpMethod.Post
                    ? HttpStatusCode.Created
                    : HttpStatusCode.OK);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(
            string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }

    private sealed class BackendCrudHandler : HttpMessageHandler
    {
        private const string BackendPath =
            "/v3/services/haproxy/configuration/backends/be_shop";

        public List<RecordedRequest> Requests { get; } = [];
        public string Backend { get; init; } =
            """{"name":"be_shop","mode":"http"}""";
        public string Servers { get; init; } = "[]";
        public string HttpChecks { get; init; } = "[]";
        public string TcpChecks { get; init; } = "[]";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method, path, uri.Query, body));

            if (path == "/v3/info")
                return Json("""{"api":{"version":"v3.0"}}""");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/version")
                return Json("1");
            if (request.Method == HttpMethod.Get && path == BackendPath)
                return Json(Backend);
            if (request.Method == HttpMethod.Get &&
                path == BackendPath + "/servers")
                return Json(Servers);
            if (request.Method == HttpMethod.Get &&
                path == BackendPath + "/http_checks")
                return Json(HttpChecks);
            if (request.Method == HttpMethod.Get &&
                path == BackendPath + "/tcp_checks")
                return Json(TcpChecks);
            if (request.Method == HttpMethod.Post &&
                path == "/v3/services/haproxy/transactions")
                return Json("""{"id":"tx1"}""", HttpStatusCode.Created);
            if (request.Method == HttpMethod.Put &&
                path == "/v3/services/haproxy/transactions/tx1")
            {
                var response = new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                response.Headers.Add("Reload-ID", "r1");
                return response;
            }
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/reloads/r1")
                return Json("""{"id":"r1","status":"succeeded"}""");
            if (request.Method == HttpMethod.Post ||
                request.Method == HttpMethod.Put ||
                request.Method == HttpMethod.Delete)
                return Json("{}", request.Method == HttpMethod.Post
                    ? HttpStatusCode.Created
                    : HttpStatusCode.OK);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(
            string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }

    private sealed class BackendCollectionHandler : HttpMessageHandler
    {
        private const string BackendsPath =
            "/v3/services/haproxy/configuration/backends";
        private const string FrontendsPath =
            "/v3/services/haproxy/configuration/frontends";

        public List<RecordedRequest> Requests { get; } = [];
        public string Backends { get; init; } =
            """[{"name":"be_shop","mode":"http"}]""";
        public string Backend { get; init; } =
            """{"name":"be_shop","mode":"http"}""";
        public string Defaults { get; init; } =
            """[{"name":"unnamed_defaults_1","mode":"http"}]""";
        public string Frontends { get; init; } = "[]";
        public string Binds { get; init; } = "[]";
        public string Acls { get; init; } = "[]";
        public string Rules { get; init; } = "[]";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method, path, uri.Query, body));

            if (path == "/v3/info")
                return Json("""{"api":{"version":"v3.0"}}""");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/version")
                return Json("1");
            if (request.Method == HttpMethod.Get && path == BackendsPath)
                return Json(Backends);
            if (request.Method == HttpMethod.Get &&
                path == BackendsPath + "/be_shop")
                return Json(Backend);
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/defaults")
                return Json(Defaults);
            if (request.Method == HttpMethod.Get && path == FrontendsPath)
                return Json(Frontends);
            if (request.Method == HttpMethod.Get &&
                path.StartsWith(FrontendsPath + "/", StringComparison.Ordinal))
            {
                if (path.EndsWith("/binds", StringComparison.Ordinal))
                    return Json(Binds);
                if (path.EndsWith("/acls", StringComparison.Ordinal))
                    return Json(Acls);
                if (path.EndsWith("/backend_switching_rules",
                        StringComparison.Ordinal))
                    return Json(Rules);
            }
            if (request.Method == HttpMethod.Post &&
                path == "/v3/services/haproxy/transactions")
                return Json("""{"id":"tx1"}""", HttpStatusCode.Created);
            if (request.Method == HttpMethod.Put &&
                path == "/v3/services/haproxy/transactions/tx1")
            {
                var response = new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                response.Headers.Add("Reload-ID", "r1");
                return response;
            }
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/reloads/r1")
                return Json("""{"id":"r1","status":"succeeded"}""");
            if (request.Method == HttpMethod.Post ||
                request.Method == HttpMethod.Put ||
                request.Method == HttpMethod.Delete)
                return Json("{}", request.Method == HttpMethod.Post
                    ? HttpStatusCode.Created
                    : HttpStatusCode.OK);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(
            string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }

    private sealed class RawConfigHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];
        public string Raw { get; init; } =
            "global\n    daemon\n\nfrontend fe\n    normalize-uri path-merge-slashes\n";
        public string ValidateError { get; init; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method, path, uri.Query, body,
                request.Content?.Headers.ContentType?.MediaType));

            if (path == "/v3/info")
                return Json("""{"api":{"version":"v3.0"}}""");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/version")
                return Json("1");
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/configuration/raw")
                return Text(Raw);
            if (request.Method == HttpMethod.Post &&
                path == "/v3/services/haproxy/configuration/raw")
            {
                if (uri.Query.Contains("only_validate=true", StringComparison.Ordinal))
                {
                    return ValidateError.Length > 0
                        ? Json(ValidateError, HttpStatusCode.BadRequest)
                        : Text("", HttpStatusCode.Accepted);
                }
                var response = new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                response.Headers.Add("Reload-ID", "r1");
                return response;
            }
            if (request.Method == HttpMethod.Get &&
                path == "/v3/services/haproxy/reloads/r1")
                return Json("""{"id":"r1","status":"succeeded"}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Text(
            string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/plain")
            };

        private static HttpResponseMessage Json(
            string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }

    private sealed class FakeHandler(Dictionary<string, string> responses)
        : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method, path,
                request.RequestUri?.Query ?? "", body));
            if (!responses.TryGetValue(path, out var response))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }
}
