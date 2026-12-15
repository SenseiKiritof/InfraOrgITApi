using System.Net;
using System.Net.Http.Json;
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
/// A structured write on a node that belongs to a cluster diverges the cluster
/// silently: the API answers 409 cluster_member unless the request confirms it
/// with allowClusterDivergence=true. The consistency check hashes the running
/// raw configuration of every node.
/// </summary>
public sealed class HaproxyClusterGuardTests : IAsyncLifetime
{
    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("HaproxyClusterGuard");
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
    public async Task Every_structured_write_on_a_cluster_member_gets_409_without_confirmation()
    {
        var seeded = await SeedClusterAsync("all");
        // Every write shares haproxy-apply (10/min per user): two admins keep
        // the table under the limiter.
        using var first = await ClientForAsync(
            "guard.first", seeded.ProviderEnvironmentId, serverAdmin: true);
        using var second = await ClientForAsync(
            "guard.second", seeded.ProviderEnvironmentId, serverAdmin: true);

        var writes = StructuredWrites(seeded.InstanceId);
        for (var index = 0; index < writes.Count; index++)
        {
            var (method, path, body) = writes[index];
            var client = index < 7 ? first : second;
            using var response = await SendAsync(
                client, method, path, body, ifMatch: "7");
            var payload = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Conflict,
                $"{method} {path}: atteso 409, ricevuto " +
                $"{(int)response.StatusCode} {payload}");
            Assert.Contains("cluster_member", payload);
        }
    }

    [Fact]
    public async Task Confirmation_flag_lets_the_write_pass_the_cluster_guard()
    {
        var seeded = await SeedClusterAsync("flag");
        using var admin = await ClientForAsync(
            "guard.flag", seeded.ProviderEnvironmentId, serverAdmin: true);

        // Past the guard the handler refuses for missing Data Plane credentials
        // (422): the request was no longer blocked by the cluster.
        using var response = await SendAsync(
            admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends" +
            "?allowClusterDivergence=true",
            new { name = "be_new", mode = "http" }, ifMatch: "7");
        var payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.DoesNotContain("cluster_member", payload);
    }

    [Fact]
    public async Task Write_on_a_non_cluster_instance_is_not_blocked()
    {
        var seeded = await SeedStandaloneInstanceAsync("plain");
        using var admin = await ClientForAsync(
            "guard.plain", seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(
            admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends",
            new { name = "be_new", mode = "http" }, ifMatch: "7");
        var payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.DoesNotContain("cluster_member", payload);
    }

    [Fact]
    public async Task Write_without_rights_on_a_cluster_member_is_forbidden()
    {
        var seeded = await SeedClusterAsync("role");
        using var reader = await ClientForAsync(
            "guard.reader", seeded.ProviderEnvironmentId, serverAdmin: false);

        using var response = await SendAsync(
            reader, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends",
            new { name = "be_new", mode = "http" }, ifMatch: "7");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Consistency_is_true_when_nodes_share_the_same_configuration()
    {
        const string raw = "global\n    daemon\n";
        await using var first = FakeDataPlaneApi.Start("fe_main", rawBody: raw);
        await using var second = FakeDataPlaneApi.Start("fe_main", rawBody: raw);
        var seeded = await SeedConsistencyClusterAsync(
            "same", first.BaseUrl, second.BaseUrl);

        using var admin = await ClientForAsync(
            "guard.same", seeded.ProviderEnvironmentId, serverAdmin: true);
        using var response = await admin.GetAsync(
            $"/api/haproxy/clusters/{seeded.ClusterId}/consistency");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        var json = JsonSerializer.Deserialize<JsonElement>(body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(json.GetProperty("consistent").GetBoolean());
        var nodes = json.GetProperty("nodes").EnumerateArray().ToList();
        Assert.Equal(2, nodes.Count);
        var hashes = nodes.Select(x => x.GetProperty("configHash").GetString())
            .ToList();
        Assert.All(hashes, hash =>
            Assert.False(string.IsNullOrWhiteSpace(hash)));
        Assert.Single(hashes.Distinct());
    }

    [Fact]
    public async Task Consistency_is_false_when_nodes_differ()
    {
        await using var first = FakeDataPlaneApi.Start(
            "fe_main", rawBody: "global\n    daemon\n");
        await using var second = FakeDataPlaneApi.Start(
            "fe_main", rawBody: "global\n    maxconn 100\n");
        var seeded = await SeedConsistencyClusterAsync(
            "diff", first.BaseUrl, second.BaseUrl);

        using var admin = await ClientForAsync(
            "guard.diff", seeded.ProviderEnvironmentId, serverAdmin: true);
        var response = await admin.GetAsync(
            $"/api/haproxy/clusters/{seeded.ClusterId}/consistency");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        var json = JsonSerializer.Deserialize<JsonElement>(body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.False(json.GetProperty("consistent").GetBoolean());
        var hashes = json.GetProperty("nodes").EnumerateArray()
            .Select(x => x.GetProperty("configHash").GetString())
            .ToList();
        Assert.Equal(2, hashes.Distinct().Count());
    }

    [Fact]
    public async Task Consistency_is_unknown_when_a_node_configuration_is_unavailable()
    {
        await using var first = FakeDataPlaneApi.Start("fe_main");
        var seeded = await SeedConsistencyClusterAsync(
            "unknown", first.BaseUrl, null);

        using var admin = await ClientForAsync(
            "guard.unknown", seeded.ProviderEnvironmentId, serverAdmin: true);
        var response = await admin.GetAsync(
            $"/api/haproxy/clusters/{seeded.ClusterId}/consistency");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        var json = JsonSerializer.Deserialize<JsonElement>(body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(JsonValueKind.Null,
            json.GetProperty("consistent").ValueKind);
        var unavailable = json.GetProperty("nodes").EnumerateArray()
            .Single(x => x.GetProperty("configHash").ValueKind ==
                         JsonValueKind.Null);
        Assert.Contains("Data Plane API",
            unavailable.GetProperty("reason").GetString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    private static List<(HttpMethod Method, string Path, object? Body)>
        StructuredWrites(int id)
    {
        var routeKey = new
        {
            frontend = "fe_main", bind = "", mode = "http", host = "",
            path = "/", backend = "be_main", isDefault = false
        };
        var server = new
        {
            name = "srv1", address = "10.0.0.9", port = 8080,
            checkEnabled = false, weight = (int?)null, backup = false
        };
        return
        [
            (HttpMethod.Put, $"/api/haproxy/instances/{id}/routes",
                new
                {
                    key = routeKey,
                    input = new
                    {
                        host = "", path = "", backendName = "be_main"
                    }
                }),
            (HttpMethod.Delete, $"/api/haproxy/instances/{id}/routes",
                routeKey),
            (HttpMethod.Put,
                $"/api/haproxy/instances/{id}/frontends/fe_main",
                new { mode = "http", defaultBackend = "be_main" }),
            (HttpMethod.Post,
                $"/api/haproxy/instances/{id}/frontends/fe_main/binds",
                new
                {
                    address = "", port = 8080, ssl = false,
                    sslCertificate = "", alpn = ""
                }),
            (HttpMethod.Put,
                $"/api/haproxy/instances/{id}/frontends/fe_main/binds/:443",
                new
                {
                    address = "", port = 443, ssl = true,
                    sslCertificate = "", alpn = ""
                }),
            (HttpMethod.Delete,
                $"/api/haproxy/instances/{id}/frontends/fe_main/binds/:443",
                null),
            (HttpMethod.Put,
                $"/api/haproxy/instances/{id}/backends/be_main",
                new { mode = "http", balance = (string?)null }),
            (HttpMethod.Post, $"/api/haproxy/instances/{id}/backends",
                new { name = "be_new", mode = "http" }),
            (HttpMethod.Delete,
                $"/api/haproxy/instances/{id}/backends/be_main", new { }),
            (HttpMethod.Post,
                $"/api/haproxy/instances/{id}/backends/be_main/servers",
                server),
            (HttpMethod.Put,
                $"/api/haproxy/instances/{id}/backends/be_main/servers/srv1",
                server),
            (HttpMethod.Delete,
                $"/api/haproxy/instances/{id}/backends/be_main/servers/srv1",
                new { }),
            (HttpMethod.Put,
                $"/api/haproxy/instances/{id}/backends/be_main/health-check",
                new
                {
                    type = "http", method = (string?)null, uri = (string?)null,
                    host = (string?)null, expectedStatus = (string?)null
                })
        ];
    }

    private sealed record Seeded(
        int ProviderEnvironmentId, int ClusterId, int InstanceId);

    /// <summary>
    /// Cluster with one uncredentialed node: the 409 fires before the
    /// credentials check, so no stub is needed.
    /// </summary>
    private async Task<Seeded> SeedClusterAsync(string suffix)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var (environmentId, _) = await SeedEnvironmentAsync(db, suffix);
        var cluster = new HaproxyCluster
        {
            ProviderEnvironmentId = environmentId,
            Name = "cluster-" + suffix,
            Mode = "active-active"
        };
        db.HaproxyClusters.Add(cluster);
        await db.SaveChangesAsync();
        var instance = await CreateInstanceAsync(db, scope.ServiceProvider,
            environmentId, cluster.Id, "node-a", baseUrl: null);
        return new Seeded(environmentId, cluster.Id, instance.Id);
    }

    private async Task<Seeded> SeedStandaloneInstanceAsync(string suffix)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var (environmentId, _) = await SeedEnvironmentAsync(db, suffix);
        var instance = await CreateInstanceAsync(db, scope.ServiceProvider,
            environmentId, clusterId: null, "node-a", baseUrl: null);
        return new Seeded(environmentId, 0, instance.Id);
    }

    /// <summary>
    /// Cluster whose nodes point at the given stubs; a null url creates a
    /// stats-only node whose configuration is not available.
    /// </summary>
    private async Task<Seeded> SeedConsistencyClusterAsync(
        string suffix, params string?[] baseUrls)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var (environmentId, _) = await SeedEnvironmentAsync(db, suffix);
        var cluster = new HaproxyCluster
        {
            ProviderEnvironmentId = environmentId,
            Name = "cluster-" + suffix,
            Mode = "active-active"
        };
        db.HaproxyClusters.Add(cluster);
        await db.SaveChangesAsync();
        var firstId = 0;
        for (var index = 0; index < baseUrls.Length; index++)
        {
            var instance = await CreateInstanceAsync(db, scope.ServiceProvider,
                environmentId, cluster.Id,
                $"node-{(char)('a' + index)}", baseUrls[index]);
            if (index == 0) firstId = instance.Id;
        }
        return new Seeded(environmentId, cluster.Id, firstId);
    }

    private static async Task<(int ProviderEnvironmentId, int ServerId)>
        SeedEnvironmentAsync(InfraOrgItDbContext db, string suffix)
    {
        var provider = new Provider { Name = "Guard Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Guard Env " + suffix,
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
            Name = "Guard proxy " + suffix,
            IpAddress = "10.71.0.1",
            Hostname = "guard.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        return (providerEnvironment.Id, server.Id);
    }

    private static async Task<HaproxyInstance> CreateInstanceAsync(
        InfraOrgItDbContext db, IServiceProvider services,
        int providerEnvironmentId, int? clusterId, string name,
        string? baseUrl)
    {
        var server = await db.Servers
            .Where(x => x.ProviderEnvironmentId == providerEnvironmentId)
            .FirstAsync();
        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            ClusterId = clusterId,
            Name = name,
            BaseUrl = baseUrl ?? "http://127.0.0.1:5555",
            Transport = "Direct",
            ApiVersion = baseUrl is null ? "stats" : "v3"
        };
        if (baseUrl is not null)
        {
            var cipher = services.GetRequiredService<CredentialCipher>();
            var (secret, keyVersion) = cipher.Encrypt("stub");
            instance.Username = "stub";
            instance.EncryptedPassword = secret;
            instance.PasswordKeyVersion = keyVersion;
        }
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance;
    }

    private async Task<HttpClient> ClientForAsync(
        string username, int providerEnvironmentId, bool serverAdmin)
    {
        var client = await CreateUserClientAsync(username);
        if (!serverAdmin) return client;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var user = await db.Users.SingleAsync(x => x.Username == username);
        var group = new Group
        {
            Name = "Group " + Guid.NewGuid().ToString("N")[..8]
        };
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
        return client;
    }

    private async Task<HttpClient> CreateUserClientAsync(string username)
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
        var sessions = scope.ServiceProvider
            .GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
            ["ServerAdmin"]));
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
}
