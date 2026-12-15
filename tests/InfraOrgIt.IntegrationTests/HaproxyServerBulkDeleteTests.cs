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
/// Bulk server delete: one Data Plane transaction, one commit and one reload for
/// the whole list, with the per-target checks and the snapshot running before
/// the transaction opens.
/// </summary>
public sealed class HaproxyServerBulkDeleteTests : IAsyncLifetime
{
    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("HaproxyBulkServerDelete");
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
    public async Task Deletes_every_target_in_one_transaction_and_one_commit()
    {
        await using var stub = BulkStub.Start();
        var seeded = await SeedAsync("bulk", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "bulk.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/servers/delete",
            new[]
            {
                new { backend = "be_a", server = "s1" },
                new { backend = "be_a", server = "s2" },
                new { backend = "be_b", server = "s3" }
            }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);

        Assert.Equal(1, stub.TransactionCreates);
        Assert.Equal(1, stub.Commits);
        Assert.Equal(3, stub.TransactionDeletes.Count);
        Assert.All(stub.TransactionDeletes, path =>
            Assert.Contains("transaction_id=tx-1", path));
        Assert.Equal(0, stub.TxRollbacks);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.True(await db.HaproxyConfigSnapshots.AnyAsync(x =>
            x.HaproxyInstanceId == seeded.InstanceId &&
            x.Reason == "Pre-delete"));
        Assert.True(await db.AuditEvents.AnyAsync(x =>
            x.Action == "haproxy.server.delete.bulk" &&
            x.TargetId == seeded.InstanceId));
    }

    [Fact]
    public async Task Missing_server_refuses_the_whole_list_without_writes()
    {
        await using var stub = BulkStub.Start();
        var seeded = await SeedAsync("missing", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "missing.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/servers/delete",
            new[]
            {
                new { backend = "be_a", server = "s1" },
                new { backend = "be_a", server = "nope" }
            }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("nope", body);
        Assert.Equal(0, stub.TransactionCreates);
        Assert.Equal(0, stub.Commits);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.False(await db.HaproxyConfigSnapshots.AnyAsync(x =>
            x.HaproxyInstanceId == seeded.InstanceId));
    }

    [Fact]
    public async Task Drift_returns_409_before_the_snapshot()
    {
        await using var stub = BulkStub.Start(version: "8");
        var seeded = await SeedAsync("drift", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "drift.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/servers/delete",
            new[] { new { backend = "be_a", server = "s1" } }, ifMatch: "7");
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
    public async Task Error_mid_list_discards_the_transaction_and_never_commits()
    {
        await using var stub = BulkStub.Start(failOnDelete: "s2");
        var seeded = await SeedAsync("midfail", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "midfail.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/servers/delete",
            new[]
            {
                new { backend = "be_a", server = "s1" },
                new { backend = "be_a", server = "s2" }
            }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("haproxy_config_failed", body);
        Assert.Equal(0, stub.Commits);
        Assert.Equal(1, stub.TxRollbacks);
        Assert.Equal(2, stub.TransactionDeletes.Count);
    }

    [Fact]
    public async Task Empty_list_is_rejected()
    {
        await using var stub = BulkStub.Start();
        var seeded = await SeedAsync("empty", stub.BaseUrl);
        using var admin = await ClientForAsync(
            "empty.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/servers/delete",
            Array.Empty<object>(), ifMatch: "7");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, stub.TransactionCreates);
    }

    [Fact]
    public async Task Cluster_member_still_requires_the_divergence_flag()
    {
        await using var stub = BulkStub.Start();
        var seeded = await SeedAsync("cluster", stub.BaseUrl, cluster: true);
        using var admin = await ClientForAsync(
            "cluster.admin", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/servers/delete",
            new[] { new { backend = "be_a", server = "s1" } }, ifMatch: "7");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("cluster_member", body);
        Assert.Equal(0, stub.TransactionCreates);
    }

    private sealed record Seeded(int ProviderEnvironmentId, int InstanceId);

    private async Task<Seeded> SeedAsync(
        string suffix, string baseUrl, bool cluster = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var provider = new Provider { Name = "Bulk Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Bulk Env " + suffix,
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
            Name = "Bulk proxy " + suffix,
            IpAddress = "10.72.0.1",
            Hostname = "bulk.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        int? clusterId = null;
        if (cluster)
        {
            var entity = new HaproxyCluster
            {
                ProviderEnvironmentId = providerEnvironment.Id,
                Name = "bulk-cluster-" + suffix,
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
            Name = "hap-bulk-" + suffix,
            BaseUrl = baseUrl,
            Transport = "Direct",
            ApiVersion = "v3",
            Username = "stub",
            EncryptedPassword = secret,
            PasswordKeyVersion = keyVersion
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        return new Seeded(providerEnvironment.Id, instance.Id);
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
    /// Tiny Data Plane API: two backends with servers, one transaction that
    /// records every operation, an optional failing delete and a commit that
    /// answers without a Reload-ID.
    /// </summary>
    private sealed class BulkStub : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly string _version;
        private readonly string? _failOnDelete;
        private readonly List<(string Method, string Path)> _requests = [];

        public string BaseUrl { get; }
        public int TransactionCreates { get; private set; }
        public int Commits { get; private set; }
        public int TxRollbacks { get; private set; }
        public List<string> TransactionDeletes { get; } = [];

        private BulkStub(string version, string? failOnDelete)
        {
            _version = version;
            _failOnDelete = failOnDelete;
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

        public static BulkStub Start(
            string version = "7", string? failOnDelete = null) =>
            new(version, failOnDelete);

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
                    var path = (context.Request.Url?.AbsolutePath ?? "") +
                               (context.Request.Url?.Query ?? "");
                    lock (_requests) _requests.Add((method.Method, path));
                    var (status, body) = Route(method, path);
                    context.Response.StatusCode = (int)status;
                    if (body.Length > 0)
                    {
                        var bytes = Encoding.UTF8.GetBytes(body);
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
            HttpMethod method, string fullPath)
        {
            var path = fullPath.Split('?')[0];
            var query = fullPath.Contains('?')
                ? fullPath[(fullPath.IndexOf('?') + 1)..]
                : "";
            const string prefix = "/v3/services/haproxy/configuration";
            if (method == HttpMethod.Get && path == "/v3/info")
                return (HttpStatusCode.OK, """{"api":{"version":"v3.0"}}""");
            if (method == HttpMethod.Get && path == prefix + "/version")
                return (HttpStatusCode.OK, _version);
            if (method == HttpMethod.Get && path == prefix + "/raw")
                return (HttpStatusCode.OK, "global\n    daemon\n");
            if (method == HttpMethod.Get && path == prefix + "/backends/be_a/servers")
                return (HttpStatusCode.OK,
                    """[{"name":"s1"},{"name":"s2"}]""");
            if (method == HttpMethod.Get && path == prefix + "/backends/be_b/servers")
                return (HttpStatusCode.OK, """[{"name":"s3"}]""");
            if (method == HttpMethod.Post && path == "/v3/services/haproxy/transactions")
            {
                TransactionCreates++;
                return (HttpStatusCode.Created,
                    $$"""{"id":"tx-1","version":{{int.Parse(_version)}}}""");
            }
            if (method == HttpMethod.Delete &&
                path == "/v3/services/haproxy/transactions/tx-1")
            {
                TxRollbacks++;
                return (HttpStatusCode.NoContent, "");
            }
            if (method == HttpMethod.Delete &&
                path.StartsWith(prefix + "/backends/", StringComparison.Ordinal) &&
                path.Contains("/servers/", StringComparison.Ordinal))
            {
                var server = path[(path.LastIndexOf('/') + 1)..];
                if (query.Contains("transaction_id=", StringComparison.Ordinal))
                {
                    TransactionDeletes.Add(server + "?" + query);
                    if (_failOnDelete == server)
                        return (HttpStatusCode.InternalServerError,
                            """{"message":"delete rifiutata"}""");
                    return (HttpStatusCode.OK, "{}");
                }
                return (HttpStatusCode.BadRequest, """{"message":"no transaction"}""");
            }
            if (method == HttpMethod.Put &&
                path == "/v3/services/haproxy/transactions/tx-1")
            {
                Commits++;
                return (HttpStatusCode.OK, """{"id":"tx-1","version":8}""");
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
}
