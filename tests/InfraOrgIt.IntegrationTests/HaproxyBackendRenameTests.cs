using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Backend rename: one Data Plane transaction clones the backend, moves every
/// frontend reference to the new name and deletes the old backend; the route
/// and server snapshots move in place so manual bindings survive. Stale rows
/// already carrying the new name are dropped to avoid the unique indexes.
/// </summary>
public sealed class HaproxyBackendRenameTests : IAsyncLifetime
{
    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("HaproxyBackendRename");
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("ConnectionStrings:MySql", _connectionString);
                builder.UseSetting("Auth:SecureCookies", "false");
                builder.UseSetting("Auth:BootstrapAdminUsername", "");
                builder.UseSetting("Oidc:Issuer",
                    "http://localhost:8080/realms/test");
                builder.UseSetting("Oidc:ClientId", "test");
                builder.UseSetting("Oidc:ClientSecret", "test");
                builder.UseSetting("Oidc:RedirectUri",
                    "http://localhost:3000/auth/callback");
                builder.UseSetting("Frontend:BaseUrl",
                    "http://localhost:3000");
                builder.UseSetting("ServerAccess:CurrentKeyVersion", "1");
                builder.UseSetting("ServerAccess:CredentialKeys:1",
                    Convert.ToBase64String(
                        Enumerable.Range(0, 32).Select(x => (byte)x).ToArray()));
                builder.UseSetting("Haproxy:RefreshEnabled", "false");
            });
    }

    public Task DisposeAsync()
    {
        _factory?.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Renames_backend_in_one_transaction_and_preserves_bindings()
    {
        await using var stub = RenameStub.Start();
        var seeded = await SeedAsync("happy", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "happy.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_old/rename",
            new { name = "be_new" }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);

        Assert.Equal(1, stub.TransactionCreates);
        Assert.Equal(1, stub.Commits);
        Assert.Equal(0, stub.TxRollbacks);
        var operations = stub.Operations;
        Assert.Equal(
            [
                "POST backends",
                "POST backends/be_new/servers",
                "PUT backends/be_new/http_checks",
                "PUT frontends/fe_main",
                "PUT frontends/fe_main/backend_switching_rules/0",
                "PUT frontends/fe_rules/backend_switching_rules/0",
                "DELETE backends/be_old"
            ],
            operations.Select(x => x.Signature).ToArray());
        Assert.All(operations, x =>
            Assert.Equal("tx-1", x.TransactionId));
        var clone = operations[0].Body;
        Assert.Equal("be_new", clone.GetProperty("name").GetString());
        Assert.False(clone.TryGetProperty("servers", out _));
        Assert.False(clone.TryGetProperty("http_check_list", out _));
        Assert.Equal("leastconn",
            clone.GetProperty("balance").GetProperty("algorithm").GetString());
        Assert.Equal("srv_a", operations[1].Body.GetProperty("name").GetString());
        Assert.Equal("127.0.0.1",
            operations[1].Body.GetProperty("address").GetString());
        Assert.Equal(2, operations[2].Body.GetArrayLength());
        Assert.Equal("be_new",
            operations[3].Body.GetProperty("default_backend").GetString());
        Assert.Equal("be_new", operations[4].Body.GetProperty("name").GetString());
        Assert.Equal("if", operations[4].Body.GetProperty("cond").GetString());
        Assert.Equal("be_new", operations[5].Body.GetProperty("name").GetString());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var renamed = await db.HaproxyRouteSnapshots
            .SingleAsync(x => x.Id == seeded.RouteSnapshotId);
        Assert.Equal("be_new", renamed.Backend);
        var binding = await db.HaproxyRouteBindings
            .SingleAsync(x => x.Id == seeded.BindingId);
        Assert.Equal(seeded.RouteSnapshotId, binding.HaproxyRouteSnapshotId);
        Assert.Equal("Ignored", binding.Status);
        var server = await db.HaproxyServerSnapshots
            .SingleAsync(x => x.Id == seeded.ServerSnapshotId);
        Assert.Equal("be_new", server.Backend);
        Assert.True(await db.HaproxyConfigSnapshots.AnyAsync(x =>
            x.HaproxyInstanceId == seeded.InstanceId &&
            x.Reason == "Pre-rename"));
        Assert.True(await db.AuditEvents.AnyAsync(x =>
            x.Action == "haproxy.backend.rename" &&
            x.TargetId == seeded.InstanceId));
    }

    [Fact]
    public async Task Stale_rows_already_carrying_the_new_name_are_dropped_first()
    {
        await using var stub = RenameStub.Start();
        var seeded = await SeedAsync("collision", stub.BaseUrl, withStale: true);
        using var admin = await ClientForAsync(
            "collision.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_old/rename",
            new { name = "be_new" }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.False(await db.HaproxyRouteSnapshots
            .AnyAsync(x => x.Id == seeded.StaleSnapshotId));
        Assert.False(await db.HaproxyRouteBindings
            .AnyAsync(x => x.Id == seeded.StaleBindingId));
        var renamed = await db.HaproxyRouteSnapshots
            .SingleAsync(x => x.Id == seeded.RouteSnapshotId);
        Assert.Equal("be_new", renamed.Backend);
        Assert.True(await db.HaproxyRouteBindings
            .AnyAsync(x => x.Id == seeded.BindingId &&
                           x.HaproxyRouteSnapshotId == seeded.RouteSnapshotId));
    }

    [Fact]
    public async Task Conflict_when_new_name_exists()
    {
        await using var stub = RenameStub.Start(backends: ["be_old", "be_new"]);
        var seeded = await SeedAsync("exists", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "exists.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_old/rename",
            new { name = "be_new" }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("esiste già", body);
        Assert.Equal(0, stub.TransactionCreates);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.False(await db.HaproxyConfigSnapshots.AnyAsync(x =>
            x.HaproxyInstanceId == seeded.InstanceId));
        Assert.Equal("be_old", (await db.HaproxyRouteSnapshots
            .SingleAsync(x => x.Id == seeded.RouteSnapshotId)).Backend);
    }

    [Fact]
    public async Task Missing_backend_returns_404_without_writes()
    {
        await using var stub = RenameStub.Start(fullBackendMissing: true);
        var seeded = await SeedAsync("missing", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "missing.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_old/rename",
            new { name = "be_new" }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("be_old", body);
        Assert.Equal(0, stub.TransactionCreates);
    }

    [Fact]
    public async Task Drift_returns_409_before_the_snapshot()
    {
        await using var stub = RenameStub.Start(version: "8");
        var seeded = await SeedAsync("drift", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "drift.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_old/rename",
            new { name = "be_new" }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("configuration_drift", body);
        Assert.Equal(0, stub.TransactionCreates);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.False(await db.HaproxyConfigSnapshots.AnyAsync(x =>
            x.HaproxyInstanceId == seeded.InstanceId));
    }

    [Fact]
    public async Task Failed_step_discards_transaction_and_leaves_snapshots()
    {
        await using var stub = RenameStub.Start(failOnFragment: "frontends/fe_rules");
        var seeded = await SeedAsync("midfail", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "midfail.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_old/rename",
            new { name = "be_new" }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("haproxy_config_failed", body);
        Assert.Equal(0, stub.Commits);
        Assert.Equal(1, stub.TxRollbacks);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.Equal("be_old", (await db.HaproxyRouteSnapshots
            .SingleAsync(x => x.Id == seeded.RouteSnapshotId)).Backend);
        Assert.Equal("be_old", (await db.HaproxyServerSnapshots
            .SingleAsync(x => x.Id == seeded.ServerSnapshotId)).Backend);
    }

    [Fact]
    public async Task Unchanged_or_invalid_name_is_rejected_before_writes()
    {
        await using var stub = RenameStub.Start();
        var seeded = await SeedAsync("invalid", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "invalid.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var same = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_old/rename",
            new { name = "be_old" }, ifMatch: "7");
        using var invalid = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_old/rename",
            new { name = "not valid!" }, ifMatch: "7");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, same.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Equal(0, stub.TransactionCreates);
    }

    [Fact]
    public async Task Cluster_member_requires_the_divergence_flag()
    {
        await using var stub = RenameStub.Start();
        var seeded = await SeedAsync("cluster", stub.BaseUrl, cluster: true);
        using var admin = await ClientForAsync(
            "cluster.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_old/rename",
            new { name = "be_new" }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("cluster_member", body);
        Assert.Equal(0, stub.TransactionCreates);
    }

    private sealed record Seeded(
        int ProviderEnvironmentId, int InstanceId, int RouteSnapshotId,
        int BindingId, int ServerSnapshotId, int StaleSnapshotId = 0,
        int StaleBindingId = 0);

    private async Task<Seeded> SeedAsync(
        string suffix, string baseUrl, bool cluster = false,
        bool withStale = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var provider = new Provider { Name = "Rename Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Rename Env " + suffix, Description = ""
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
            Name = "Rename proxy " + suffix,
            IpAddress = "10.73.0.1",
            Hostname = "rename.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        int? clusterId = null;
        if (cluster)
        {
            var entity = new HaproxyCluster
            {
                ProviderEnvironmentId = providerEnvironment.Id,
                Name = "rename-cluster-" + suffix,
                Mode = "active-active"
            };
            db.HaproxyClusters.Add(entity);
            await db.SaveChangesAsync();
            clusterId = entity.Id;
        }
        var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
        var (secret, keyVersion) = cipher.Encrypt("stub");
        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            ClusterId = clusterId,
            Name = "hap-rename-" + suffix,
            BaseUrl = baseUrl,
            Transport = "Direct",
            ApiVersion = "v3",
            Username = "stub",
            EncryptedPassword = secret,
            PasswordKeyVersion = keyVersion
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        var route = new HaproxyRouteSnapshot
        {
            HaproxyInstanceId = instance.Id,
            Frontend = "fe_main",
            Bind = ":443",
            Host = "a.test",
            Path = "/",
            Backend = "be_old",
            CollectedAt = DateTime.UtcNow
        };
        var serverSnapshot = new HaproxyServerSnapshot
        {
            HaproxyInstanceId = instance.Id,
            Backend = "be_old",
            Server = "srv_a",
            Address = "127.0.0.1",
            CollectedAt = DateTime.UtcNow
        };
        db.HaproxyRouteSnapshots.Add(route);
        db.HaproxyServerSnapshots.Add(serverSnapshot);
        await db.SaveChangesAsync();
        var binding = new HaproxyRouteBinding
        {
            HaproxyInstanceId = instance.Id,
            HaproxyRouteSnapshotId = route.Id,
            ProxyRouteId = null,
            Status = "Ignored"
        };
        db.HaproxyRouteBindings.Add(binding);
        await db.SaveChangesAsync();
        var staleId = 0;
        var staleBindingId = 0;
        if (withStale)
        {
            var stale = new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instance.Id,
                Frontend = "fe_main",
                Bind = ":443",
                Host = "a.test",
                Path = "/",
                Backend = "be_new",
                CollectedAt = DateTime.UtcNow
            };
            db.HaproxyRouteSnapshots.Add(stale);
            await db.SaveChangesAsync();
            var staleBinding = new HaproxyRouteBinding
            {
                HaproxyInstanceId = instance.Id,
                HaproxyRouteSnapshotId = stale.Id,
                ProxyRouteId = null,
                Status = "Ignored"
            };
            db.HaproxyRouteBindings.Add(staleBinding);
            await db.SaveChangesAsync();
            staleId = stale.Id;
            staleBindingId = staleBinding.Id;
        }
        return new Seeded(providerEnvironment.Id, instance.Id, route.Id,
            binding.Id, serverSnapshot.Id, staleId, staleBindingId);
    }

    private async Task<HttpClient> ClientForAsync(
        string username, int providerEnvironmentId, bool serverAdmin)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var user = await db.Users.SingleOrDefaultAsync(
            x => x.Username == username);
        if (user is null)
        {
            user = new User
            {
                Username = username, Name = "Test", Surname = "User"
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }
        var group = new Group
        {
            Name = "Group " + Guid.NewGuid().ToString("N")[..8]
        };
        if (serverAdmin)
        {
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            db.GroupUsers.Add(new GroupUser
            {
                GroupsId = group.Id, UsersId = user.Id
            });
            var role = await db.Roles.SingleAsync(x => x.Name == "ServerAdmin");
            db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
            {
                ProviderEnvironmentId = providerEnvironmentId,
                GroupId = group.Id,
                RoleId = role.Id
            });
            await db.SaveChangesAsync();
        }
        var sessions = scope.ServiceProvider
            .GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
            serverAdmin ? ["ServerAdmin"] : []));
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string url, object? body = null,
        string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    /// <summary>
    /// Tiny Data Plane API for the rename transaction: full backend with one
    /// server and an HTTP check, two frontends (one default_backend, one rule)
    /// and a transaction that records each operation in order.
    /// </summary>
    private sealed class RenameStub : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly string _version;
        private readonly string[] _backends;
        private readonly bool _fullBackendMissing;
        private readonly string? _failOnFragment;

        public string BaseUrl { get; }
        public int TransactionCreates { get; private set; }
        public int Commits { get; private set; }
        public int TxRollbacks { get; private set; }
        public List<RecordedOperation> Operations { get; } = [];

        private RenameStub(string version, string[] backends,
            bool fullBackendMissing, string? failOnFragment)
        {
            _version = version;
            _backends = backends;
            _fullBackendMissing = fullBackendMissing;
            _failOnFragment = failOnFragment;
            var listener = new System.Net.Sockets.TcpListener(
                IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = Task.Run(() => LoopAsync(_stop.Token));
        }

        public static RenameStub Start(
            string version = "7", string[]? backends = null,
            bool fullBackendMissing = false, string? failOnFragment = null) =>
            new(version, backends ?? ["be_old", "be_other"], fullBackendMissing,
                failOnFragment);

        private async Task LoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception) when (ct.IsCancellationRequested ||
                                        !_listener.IsListening)
                {
                    return;
                }
                try
                {
                    var method = new HttpMethod(context.Request.HttpMethod);
                    using var reader = new StreamReader(
                        context.Request.InputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync(ct);
                    var path = context.Request.Url?.AbsolutePath ?? "";
                    var query = context.Request.Url?.Query ?? "";
                    var (status, responseBody) = Route(method, path, query, body);
                    context.Response.StatusCode = (int)status;
                    if (responseBody.Length > 0)
                    {
                        var bytes = Encoding.UTF8.GetBytes(responseBody);
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength64 = bytes.Length;
                        await context.Response.OutputStream.WriteAsync(
                            bytes, ct);
                    }
                }
                finally
                {
                    context.Response.Close();
                }
            }
        }

        private (HttpStatusCode Status, string Body) Route(
            HttpMethod method, string path, string query, string requestBody)
        {
            const string root = "/v3/services/haproxy/configuration";
            if (method == HttpMethod.Get && path == "/v3/info")
                return (HttpStatusCode.OK, """{"api":{"version":"v3.0"}}""");
            if (method == HttpMethod.Get && path == root + "/version")
                return (HttpStatusCode.OK, _version);
            if (method == HttpMethod.Get && path == root + "/raw")
                return (HttpStatusCode.OK, "global\n    daemon\n");
            if (method == HttpMethod.Get && path == root + "/backends")
                return (HttpStatusCode.OK, JsonSerializer.Serialize(
                    _backends.Select(x => new { name = x })));
            if (method == HttpMethod.Get && path == root + "/backends/be_old")
            {
                if (_fullBackendMissing)
                    return (HttpStatusCode.NotFound,
                        """{"message":"missing object: backend be_old does not exist"}""");
                return (HttpStatusCode.OK, """
                    {
                      "name": "be_old",
                      "mode": "http",
                      "balance": {"algorithm": "leastconn"},
                      "servers": {
                        "srv_a": {
                          "name": "srv_a", "address": "127.0.0.1",
                          "port": 5000, "check": "enabled",
                          "backup": "disabled"
                        }
                      },
                      "http_check_list": [
                        {"method": "GET", "uri": "/health", "type": "send"},
                        {"match": "status", "pattern": "200", "type": "expect"}
                      ]
                    }
                    """);
            }
            if (method == HttpMethod.Get && path == root + "/frontends")
                return (HttpStatusCode.OK, """
                    [
                      {"name":"fe_main","mode":"http","default_backend":"be_old"},
                      {"name":"fe_rules","mode":"http","default_backend":"be_other"}
                    ]
                    """);
            if (method == HttpMethod.Get && path == root + "/frontends/fe_main")
                return (HttpStatusCode.OK, """
                    {"name":"fe_main","mode":"http","default_backend":"be_old"}
                    """);
            if (method == HttpMethod.Get && path == root + "/frontends/fe_rules")
                return (HttpStatusCode.OK, """
                    {"name":"fe_rules","mode":"http","default_backend":"be_other"}
                    """);
            if (method == HttpMethod.Get &&
                path == root + "/frontends/fe_main/backend_switching_rules")
                return (HttpStatusCode.OK, """
                    [
                      {"name":"be_old","cond":"if","cond_test":"h_x"},
                      {"name":"be_other"}
                    ]
                    """);
            if (method == HttpMethod.Get &&
                path == root + "/frontends/fe_rules/backend_switching_rules")
                return (HttpStatusCode.OK, """[{"name":"be_old"}]""");
            const string transactions = "/v3/services/haproxy/transactions";
            if (method == HttpMethod.Post && path == transactions)
            {
                TransactionCreates++;
                return (HttpStatusCode.Created,
                    $$"""{"id":"tx-1","version":{{int.Parse(_version)}}}""");
            }
            if (method == HttpMethod.Delete && path == transactions + "/tx-1")
            {
                TxRollbacks++;
                return (HttpStatusCode.NoContent, "");
            }
            if (method == HttpMethod.Put && path == transactions + "/tx-1")
            {
                Commits++;
                return (HttpStatusCode.OK,
                    $$"""{"id":"tx-1","version":{{int.Parse(_version) + 1}}}""");
            }
            if (method != HttpMethod.Get &&
                query.Contains("transaction_id=tx-1", StringComparison.Ordinal))
            {
                var relative = path.StartsWith(root + "/", StringComparison.Ordinal)
                    ? path[(root.Length + 1)..]
                    : path;
                JsonElement parsedBody = default;
                if (requestBody.Length > 0)
                {
                    using var document = JsonDocument.Parse(requestBody);
                    parsedBody = document.RootElement.Clone();
                }
                Operations.Add(new RecordedOperation(
                    method.Method, relative, parsedBody,
                    query.Split("transaction_id=")[1].Split('&')[0]));
                if (_failOnFragment is not null &&
                    path.Contains(_failOnFragment, StringComparison.Ordinal))
                    return (HttpStatusCode.InternalServerError,
                        """{"message":"write rifiutata"}""");
                return (HttpStatusCode.Accepted, "{}");
            }
            return (HttpStatusCode.Forbidden,
                """{"message":"unexpected request"}""");
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            if (_listener.IsListening) _listener.Stop();
            try
            {
                await _loop;
            }
            catch (Exception)
            {
                // listener stopped mid-run: nothing to report
            }
            _listener.Close();
            _stop.Dispose();
        }
    }

    private sealed record RecordedOperation(
        string Method, string RelativePath, JsonElement Body,
        string TransactionId)
    {
        public string Signature => $"{Method} {RelativePath}";
    }
}
