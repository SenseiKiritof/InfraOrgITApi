using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// P3 cluster apply: a parent plan with one child per node, canary selection
/// and the divergence flag. The Data Plane API calls are not exercised here;
/// the plan shape and the guards are.
/// </summary>
public sealed class HaproxyClusterPlanTests : IAsyncLifetime
{
    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("HaproxyCluster");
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
    public async Task Child_plan_of_a_cluster_cannot_be_applied_directly()
    {
        var seeded = await SeedClusterAsync("child");
        using var manager = await ClientForAsync("cluster.manager",
            seeded.ProviderEnvironmentId);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var parent = new HaproxyChangePlan
        {
            HaproxyInstanceId = seeded.PrimaryInstanceId,
            CreatedBy = "cluster.manager",
            Kind = "Config",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            InputCiphertext = "x",
            InputKeyVersion = 1,
            Status = "Pending",
            ClusterId = seeded.ClusterId
        };
        db.HaproxyChangePlans.Add(parent);
        await db.SaveChangesAsync();
        var child = new HaproxyChangePlan
        {
            HaproxyInstanceId = seeded.SecondaryInstanceId,
            CreatedBy = "cluster.manager",
            Kind = "Config",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            InputCiphertext = "x",
            InputKeyVersion = 1,
            Status = "Pending",
            ClusterId = seeded.ClusterId,
            ParentPlanId = parent.Id,
            NodeState = "Pending"
        };
        db.HaproxyChangePlans.Add(child);
        await db.SaveChangesAsync();
        var childId = child.Id;

        using var response = await SendAsync(manager, HttpMethod.Post,
            $"/api/haproxy/changes/{childId}/apply");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("child_plan_not_appliable", body);
    }

    [Fact]
    public async Task Parent_plan_without_a_unique_primary_requires_a_canary()
    {
        var seeded = await SeedClusterAsync("canary", primaryRoles: false);
        using var manager = await ClientForAsync("cluster.canary.manager",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "cluster.canary.manager");

        using var response = await SendAsync(manager, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("canary_required",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Health_check_timeout_outside_the_range_is_rejected()
    {
        var seeded = await SeedClusterAsync("timeout");
        using var manager = await ClientForAsync("cluster.timeout.manager",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "cluster.timeout.manager");

        using var response = await SendAsync(manager, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply?healthCheckTimeoutSeconds=1");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_health_check_timeout",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Canary_outside_the_cluster_is_rejected()
    {
        var seeded = await SeedClusterAsync("outsider");
        using var manager = await ClientForAsync("cluster.outsider.manager",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "cluster.outsider.manager");

        using var response = await SendAsync(manager, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply?canaryInstanceId=999999");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("canary_required",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unreachable_node_aborts_the_apply_before_any_write()
    {
        var seeded = await SeedClusterAsync("unreachable");
        using var manager = await ClientForAsync("cluster.unreachable.manager",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded,
            "cluster.unreachable.manager");

        // I nodi puntano a 127.0.0.1:5555 dove non risponde nessuna Data Plane
        // API, quindi il preflight deve fermare l'apply senza scrivere.
        using var response = await SendAsync(manager, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply");
        Assert.True(
            response.StatusCode is HttpStatusCode.Conflict
                or HttpStatusCode.BadGateway,
            $"atteso 409/502, ricevuto {(int)response.StatusCode}");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var children = await db.HaproxyChangePlans
            .Where(x => x.ParentPlanId == planId).ToListAsync();
        Assert.All(children, x => Assert.NotEqual("Applied", x.NodeState));
    }

    [Fact]
    public async Task Cluster_action_without_a_unique_active_node_requires_one()
    {
        var seeded = await SeedClusterAsync("bulk", primaryRoles: false);
        using var manager = await ClientForAsync("cluster.bulk.manager",
            seeded.ProviderEnvironmentId);

        using var response = await SendAsync(manager, HttpMethod.Post,
            $"/api/haproxy/clusters/{seeded.ClusterId}/status",
            new { backend = "be", server = "srv", action = "ready" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("cluster_node_required",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Cluster_action_on_a_node_outside_the_cluster_is_rejected()
    {
        var seeded = await SeedClusterAsync("bulknode");
        using var manager = await ClientForAsync("cluster.bulknode.manager",
            seeded.ProviderEnvironmentId);

        using var response = await SendAsync(manager, HttpMethod.Post,
            $"/api/haproxy/clusters/{seeded.ClusterId}/status",
            new
            {
                backend = "be", server = "srv", action = "ready",
                instanceId = 999999
            });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("cluster_node_required",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Cluster_list_exposes_divergence_after_a_failed_rollback()
    {
        var seeded = await SeedClusterAsync("divergent");
        using var manager = await ClientForAsync("cluster.divergent.manager",
            seeded.ProviderEnvironmentId);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            db.HaproxyChangePlans.Add(new HaproxyChangePlan
            {
                HaproxyInstanceId = seeded.PrimaryInstanceId,
                CreatedBy = "cluster.divergent.manager",
                Kind = "Config",
                ExpiresAt = DateTime.UtcNow.AddMinutes(5),
                InputCiphertext = "x",
                InputKeyVersion = 1,
                Status = "RollbackFailed",
                ClusterId = seeded.ClusterId,
                AppliedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var response = await SendAsync(manager, HttpMethod.Get,
            "/api/haproxy/clusters");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = await response.Content.ReadFromJsonAsync<List<JsonElement>>();
        var cluster = Assert.Single(items!,
            x => x.GetProperty("id").GetInt32() == seeded.ClusterId);
        Assert.True(cluster.GetProperty("divergent").GetBoolean());
        Assert.Equal(JsonValueKind.Number,
            cluster.GetProperty("lastPlanId").ValueKind);
    }

    private async Task<int> SeedParentPlanAsync(
        SeededCluster seeded, string owner)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var parent = new HaproxyChangePlan
        {
            HaproxyInstanceId = seeded.PrimaryInstanceId,
            CreatedBy = owner,
            Kind = "Config",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            InputCiphertext = "x",
            InputKeyVersion = 1,
            Status = "Pending",
            ClusterId = seeded.ClusterId
        };
        db.HaproxyChangePlans.Add(parent);
        await db.SaveChangesAsync();
        foreach (var instanceId in
                 new[] { seeded.PrimaryInstanceId, seeded.SecondaryInstanceId })
        {
            db.HaproxyChangePlans.Add(new HaproxyChangePlan
            {
                HaproxyInstanceId = instanceId,
                CreatedBy = owner,
                Kind = "Config",
                ExpiresAt = DateTime.UtcNow.AddMinutes(5),
                InputCiphertext = "x",
                InputKeyVersion = 1,
                Status = "Pending",
                ClusterId = seeded.ClusterId,
                ParentPlanId = parent.Id,
                NodeState = "Pending"
            });
        }
        await db.SaveChangesAsync();
        return parent.Id;
    }

    [Fact]
    public async Task Bulk_confirm_confirms_only_the_suggested_with_a_route()
    {
        var seeded = await SeedClusterAsync("bindingbulk");
        using var manager = await ClientForAsync("cluster.bindingbulk.manager",
            seeded.ProviderEnvironmentId);
        int withRoute;
        int withoutRoute;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var envId = seeded.ProviderEnvironmentId;
            var proxy = new Server
            {
                ProviderEnvironmentId = envId, Name = "Proxy bulk",
                IpAddress = "10.60.0.1", Hostname = "pb.local"
            };
            var target = new Server
            {
                ProviderEnvironmentId = envId, Name = "App bulk",
                IpAddress = "10.60.0.2", Hostname = "ab.local"
            };
            db.Servers.AddRange(proxy, target);
            await db.SaveChangesAsync();
            var connection = new ProxyConnection
            {
                SourceServerId = proxy.Id, TargetServerId = target.Id,
                Direction = "Outgoing"
            };
            db.ProxyConnections.Add(connection);
            await db.SaveChangesAsync();
            var route = new ProxyRoute
            {
                ProxyConnectionId = connection.Id, Route = "/api",
                VirtualHost = "bulk.test", ListenPort = 443
            };
            db.ProxyRoutes.Add(route);
            await db.SaveChangesAsync();
            var instance = new HaproxyInstance
            {
                ServerId = proxy.Id, Name = "hap-bulk",
                BaseUrl = "http://127.0.0.1:5555", Transport = "SshForward",
                ApiVersion = "v3"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            var first = new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instance.Id, Frontend = "fe", Bind = ":443",
                Host = "bulk.test", Path = "/api", Backend = "be",
                CollectedAt = DateTime.UtcNow
            };
            var second = new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instance.Id, Frontend = "fe", Bind = ":443",
                Host = "orphan.test", Path = "/", Backend = "be",
                CollectedAt = DateTime.UtcNow
            };
            db.HaproxyRouteSnapshots.AddRange(first, second);
            await db.SaveChangesAsync();
            var linked = new HaproxyRouteBinding
            {
                HaproxyInstanceId = instance.Id,
                HaproxyRouteSnapshotId = first.Id,
                ProxyRouteId = route.Id,
                Status = "Suggested"
            };
            var orphan = new HaproxyRouteBinding
            {
                HaproxyInstanceId = instance.Id,
                HaproxyRouteSnapshotId = second.Id,
                ProxyRouteId = null,
                Status = "Suggested"
            };
            db.HaproxyRouteBindings.AddRange(linked, orphan);
            await db.SaveChangesAsync();
            withRoute = linked.Id;
            withoutRoute = orphan.Id;
        }

        using var response = await SendAsync(manager, HttpMethod.Post,
            "/api/haproxy/bindings/confirm",
            new { bindingIds = new[] { withRoute, withoutRoute } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"confirmed\":1", body);
        Assert.Contains("\"skipped\":1", body);

        using var verify = _factory.Services.CreateScope();
        var verifyDb = verify.ServiceProvider
            .GetRequiredService<InfraOrgItDbContext>();
        Assert.Equal("Confirmed",
            (await verifyDb.HaproxyRouteBindings.SingleAsync(x => x.Id == withRoute))
                .Status);
        Assert.Equal("Suggested",
            (await verifyDb.HaproxyRouteBindings
                .SingleAsync(x => x.Id == withoutRoute)).Status);
    }

    [Fact]
    public async Task Binding_listing_derives_projects_from_application_environment()
    {
        var seeded = await SeedClusterAsync("bindingproject");
        using var manager = await ClientForAsync("cluster.bindingproject.manager",
            seeded.ProviderEnvironmentId);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var envId = seeded.ProviderEnvironmentId;
            var definitionId = await db.ProviderEnvironments
                .Where(x => x.Id == envId)
                .Select(x => x.EnvironmentDefinitionId)
                .SingleAsync();
            var application = new Application { Name = "Edge portal" };
            db.Applications.Add(application);
            await db.SaveChangesAsync();
            var version = new ApplicationVersion
            {
                ApplicationId = application.Id, VersionNumber = "1.0.0"
            };
            db.ApplicationVersions.Add(version);
            await db.SaveChangesAsync();
            // Host dell'applicazione + progetto collegato: è la catena che la
            // spec §10 prescrive, senza introdurre ProjectHost.
            db.ApplicationEnvironments.Add(new ApplicationEnvironment
            {
                ApplicationId = application.Id,
                EnvironmentDefinitionId = definitionId,
                Hostname = "https://portal.example.test"
            });
            var project = new Project { Name = "Portale" };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            db.Set<ApplicationProject>().Add(new ApplicationProject
            {
                ApplicationsId = application.Id, ProjectsId = project.Id
            });
            await db.SaveChangesAsync();

            var proxy = new Server
            {
                ProviderEnvironmentId = envId, Name = "Proxy project",
                IpAddress = "10.61.0.1", Hostname = "pp.local"
            };
            db.Servers.Add(proxy);
            await db.SaveChangesAsync();
            var instance = new HaproxyInstance
            {
                ServerId = proxy.Id, Name = "hap-project",
                BaseUrl = "http://127.0.0.1:5555", Transport = "SshForward",
                ApiVersion = "v3"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            var snapshot = new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instance.Id, Frontend = "fe", Bind = ":443",
                Host = "portal.example.test", Path = "/", Backend = "be",
                CollectedAt = DateTime.UtcNow
            };
            db.HaproxyRouteSnapshots.Add(snapshot);
            await db.SaveChangesAsync();
            // Il binding punta alla rotta di inventario omonima: è la catena
            // che la UI mostra con il progetto derivato.
            var target = new Server
            {
                ProviderEnvironmentId = envId, Name = "App portal",
                IpAddress = "10.61.0.2", Hostname = "ap.local"
            };
            db.Servers.Add(target);
            await db.SaveChangesAsync();
            var connection = new ProxyConnection
            {
                SourceServerId = proxy.Id, TargetServerId = target.Id,
                Direction = "Outgoing"
            };
            db.ProxyConnections.Add(connection);
            await db.SaveChangesAsync();
            var portalRoute = new ProxyRoute
            {
                ProxyConnectionId = connection.Id,
                Route = "/",
                VirtualHost = "portal.example.test",
                ListenPort = 443
            };
            db.ProxyRoutes.Add(portalRoute);
            await db.SaveChangesAsync();
            db.HaproxyRouteBindings.Add(new HaproxyRouteBinding
            {
                HaproxyInstanceId = instance.Id,
                HaproxyRouteSnapshotId = snapshot.Id,
                ProxyRouteId = portalRoute.Id,
                Status = "Suggested"
            });
            await db.SaveChangesAsync();
        }

        var listed = await manager.GetFromJsonAsync<JsonElement>(
            "/api/haproxy/bindings");
        var binding = listed.EnumerateArray().Single(x =>
            x.GetProperty("host").GetString() == "portal.example.test");
        var projects = binding.GetProperty("projects").EnumerateArray()
            .Select(x => x.GetProperty("name").GetString()).ToList();
        Assert.Contains("Portale", projects);
        Assert.False(binding.GetProperty("projectUnmatched").GetBoolean());
    }

    private sealed record SeededCluster(
        int ProviderEnvironmentId, int ClusterId, int PrimaryInstanceId,
        int SecondaryInstanceId);

    private async Task<SeededCluster> SeedClusterAsync(
        string suffix, bool primaryRoles = true)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var provider = new Provider { Name = "Cluster Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Cluster Env " + suffix,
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

        var cluster = new HaproxyCluster
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "Cluster " + suffix,
            Mode = "active-passive"
        };
        db.HaproxyClusters.Add(cluster);
        await db.SaveChangesAsync();

        var primary = await AddNodeAsync(db, providerEnvironment.Id, cluster.Id,
            "primary-" + suffix, primaryRoles ? "Primary" : null);
        var secondary = await AddNodeAsync(db, providerEnvironment.Id,
            cluster.Id, "secondary-" + suffix,
            primaryRoles ? "Secondary" : null);
        return new SeededCluster(providerEnvironment.Id, cluster.Id, primary,
            secondary);
    }

    private static async Task<int> AddNodeAsync(
        InfraOrgItDbContext db, int providerEnvironmentId, int clusterId,
        string name, string? haRole)
    {
        var server = new Server
        {
            ProviderEnvironmentId = providerEnvironmentId,
            Name = "Server " + name,
            IpAddress = "10.30.0." + (haRole == "Primary" ? "1" : "2"),
            Hostname = name + ".local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();

        int? serverApplicationId = null;
        if (haRole is not null)
        {
            var application = new Application { Name = "App " + name };
            db.Applications.Add(application);
            await db.SaveChangesAsync();
            var version = new ApplicationVersion
            {
                ApplicationId = application.Id,
                VersionNumber = "1.0.0"
            };
            db.ApplicationVersions.Add(version);
            await db.SaveChangesAsync();
            var serverApplication = new ServerApplication
            {
                ServerId = server.Id,
                ApplicationVersionId = version.Id,
                ExposedPort = 443,
                HaRole = haRole
            };
            db.ServerApplications.Add(serverApplication);
            await db.SaveChangesAsync();
            serverApplicationId = serverApplication.Id;
        }

        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            ServerApplicationId = serverApplicationId,
            ClusterId = clusterId,
            Name = "haproxy-" + name,
            BaseUrl = "http://127.0.0.1:5555",
            Transport = "SshForward",
            ApiHost = "127.0.0.1",
            ApiPort = 5555,
            ApiVersion = "v3",
            Username = "admin",
            EncryptedPassword = "x",
            PasswordKeyVersion = 1,
            MonitoringChoice = "Enabled",
            DiscoverySource = "Auto",
            DiscoveryStatus = "Found"
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private async Task<HttpClient> ClientForAsync(
        string username, int providerEnvironmentId, bool serverAdmin = true)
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
            .GetRequiredService<InfraOrgIt.Api.BuildingBlocks.Auth.ISessionStore>();
        var sessionId = sessions.Create(new InfraOrgIt.Api.BuildingBlocks.Auth
            .SessionData(username, "Test", "User", null,
                DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
                ["ServerAdmin"]));
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie",
            $"{InfraOrgIt.Api.BuildingBlocks.Auth.SessionCookie.Session(false)}" +
            $"={sessionId}");
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }
}
