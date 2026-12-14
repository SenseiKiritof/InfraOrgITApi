using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Cluster apply rollback: what happens to the node that failed after its commit
/// landed. The Data Plane API is a loopback stub per node, so each case can make
/// the commit succeed and the health check fail on chosen nodes.
/// </summary>
public sealed class HaproxyClusterRollbackTests : IAsyncLifetime
{
    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync(
            "HaproxyClusterRollback");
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

    /// <summary>
    /// Canary applies, then the health check fails: its commit landed, so it must
    /// come back from its pre-apply snapshot. The second node is never touched.
    /// </summary>
    [Fact]
    public async Task Health_check_failure_rolls_back_the_canary_that_was_written()
    {
        await using var canaryApi = FakeClusterNodeApi.Start(version: 1);
        await using var otherApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("canary", canaryApi, otherApi);
        using var client = await ClientForAsync("rollback.canary",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.canary");

        // The canary commits and then never reports a healthy process: the
        // runtime probe answers 500 once the raw write landed.
        canaryApi.BreakRuntimeAfterWrite();

        using var response = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply");
        var failureBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadGateway,
            $"atteso 502, ricevuto {(int)response.StatusCode}: {failureBody}");
        Assert.Contains("cluster_apply_failed", failureBody);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var children = await db.HaproxyChangePlans.AsNoTracking()
            .Where(x => x.ParentPlanId == planId)
            .OrderBy(x => x.Id).ToListAsync();
        var canary = children.Single(x =>
            x.HaproxyInstanceId == seeded.PrimaryInstanceId);
        var other = children.Single(x =>
            x.HaproxyInstanceId == seeded.SecondaryInstanceId);

        Assert.Equal("RolledBack", canary.NodeState);
        Assert.Equal("Error", canary.Status);
        Assert.Equal("Pending", other.NodeState);
        // The restore went through the raw endpoint, with the pre-apply text.
        Assert.Contains(canaryApi.Writes, x =>
            x.Method == HttpMethod.Post && x.Path.EndsWith("/raw"));
    }

    /// <summary>
    /// A commit that never landed needs no restore: the node is Failed, not
    /// RolledBack, and no restore write is issued.
    /// </summary>
    [Fact]
    public async Task Refused_commit_leaves_the_node_failed_without_a_restore()
    {
        await using var canaryApi = FakeClusterNodeApi.Start(version: 1);
        await using var otherApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("refused", canaryApi, otherApi);
        using var client = await ClientForAsync("rollback.refused",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.refused");

        canaryApi.AcceptWrites = false;

        using var response = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply");
        var failureBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadGateway,
            $"atteso 502, ricevuto {(int)response.StatusCode}: {failureBody}");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var canary = await db.HaproxyChangePlans.AsNoTracking()
            .SingleAsync(x => x.ParentPlanId == planId &&
                              x.HaproxyInstanceId == seeded.PrimaryInstanceId);
        Assert.Equal("Failed", canary.NodeState);
        Assert.Equal("Error", canary.Status);
        // The write was attempted and refused; nothing was restored on top.
        Assert.DoesNotContain(canaryApi.Writes,
            x => x.Method == HttpMethod.Post && x.Path.EndsWith("/raw"));
    }

    /// <summary>
    /// A timeout during the second node's write: the canary must still go back and
    /// the states must be saved, because the catch no longer skips cancellation.
    /// </summary>
    [Fact]
    public async Task Timeout_on_the_second_node_rolls_back_the_canary_and_saves()
    {
        await using var firstApi = FakeClusterNodeApi.Start(version: 1);
        await using var secondApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("timeout", firstApi, secondApi);
        using var client = await ClientForAsync("rollback.timeout",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.timeout");

        // The canary succeeds; the second node's commit times out, which surfaces
        // as TaskCanceledException. The canary must still go back.
        secondApi.HangOnCommit = true;

        using var response = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var children = await db.HaproxyChangePlans.AsNoTracking()
            .Where(x => x.ParentPlanId == planId)
            .OrderBy(x => x.Id).ToListAsync();
        var canary = children.Single(x =>
            x.HaproxyInstanceId == seeded.PrimaryInstanceId);
        var second = children.Single(x =>
            x.HaproxyInstanceId == seeded.SecondaryInstanceId);

        Assert.Equal("RolledBack", canary.NodeState);
        // The second node's commit was in flight when the timeout hit: its version
        // is unknown, so it is restored too, and the restore fails because the
        // same stub is still hanging.
        Assert.Contains(second.NodeState, new[] { "Failed", "RollbackFailed" });
        Assert.Equal("Error", children[0].Status);
    }

    /// <summary>
    /// A failed restore of the failed node marks it RollbackFailed and leaves the
    /// parent divergent, exactly like a failed restore of an earlier node.
    /// </summary>
    [Fact]
    public async Task Failed_restore_of_the_failed_node_is_reported()
    {
        await using var canaryApi = FakeClusterNodeApi.Start(version: 1);
        await using var otherApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("restore", canaryApi, otherApi);
        using var client = await ClientForAsync("rollback.restore",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.restore");

        // Commit lands, the health check fails, the restore is refused too.
        canaryApi.BreakRuntimeAfterWrite();
        canaryApi.RefuseRestore = true;

        using var response = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("cluster_rollback_failed", body);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var canary = await db.HaproxyChangePlans.AsNoTracking()
            .SingleAsync(x => x.ParentPlanId == planId &&
                              x.HaproxyInstanceId == seeded.PrimaryInstanceId);
        Assert.Equal("RollbackFailed", canary.NodeState);
        Assert.Equal("RollbackFailed", canary.Status);

        var parent = await db.HaproxyChangePlans.AsNoTracking()
            .SingleAsync(x => x.Id == planId);
        Assert.Equal("RollbackFailed", parent.Status);
    }

    /// <summary>
    /// The cluster lock is a per-cluster semaphore: after any failure it must be
    /// free, otherwise the next apply answers cluster_apply_in_progress forever.
    /// </summary>
    [Fact]
    public async Task The_cluster_lock_is_free_after_a_failed_apply()
    {
        await using var canaryApi = FakeClusterNodeApi.Start(version: 1);
        await using var otherApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("lock", canaryApi, otherApi);
        using var client = await ClientForAsync("rollback.lock",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.lock");
        canaryApi.BreakRuntimeAfterWrite();

        using (var first = await SendAsync(client, HttpMethod.Post,
                   $"/api/haproxy/changes/{planId}/apply"))
            Assert.Equal(HttpStatusCode.BadGateway, first.StatusCode);

        // Second attempt on the same cluster: the plan is already consumed, so the
        // answer is about the plan, not about a lock still held.
        using var second = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply");
        var body = await second.Content.ReadAsStringAsync();
        Assert.DoesNotContain("cluster_apply_in_progress", body);
    }

    private sealed record SeededCluster(
        int ProviderEnvironmentId, int ClusterId, int PrimaryInstanceId,
        int SecondaryInstanceId);

    private async Task<SeededCluster> SeedClusterAsync(
        string suffix,
        FakeClusterNodeApi primary,
        FakeClusterNodeApi secondary)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
        var provider = new Provider { Name = "Rollback Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Rollback Env " + suffix,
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
            Name = "Rollback cluster " + suffix,
            Mode = "active-passive"
        };
        db.HaproxyClusters.Add(cluster);
        await db.SaveChangesAsync();

        var primaryId = await AddNodeAsync(db, cipher,
            providerEnvironment.Id, cluster.Id, "primary-" + suffix,
            "Primary", primary.BaseUrl);
        var secondaryId = await AddNodeAsync(db, cipher,
            providerEnvironment.Id, cluster.Id, "secondary-" + suffix,
            "Secondary", secondary.BaseUrl);
        return new SeededCluster(providerEnvironment.Id, cluster.Id, primaryId,
            secondaryId);
    }

    private static async Task<int> AddNodeAsync(
        InfraOrgItDbContext db,
        CredentialCipher cipher,
        int providerEnvironmentId,
        int clusterId,
        string name,
        string haRole,
        string baseUrl)
    {
        var server = new Server
        {
            ProviderEnvironmentId = providerEnvironmentId,
            Name = "Server " + name,
            IpAddress = haRole == "Primary" ? "10.31.0.1" : "10.31.0.2",
            Hostname = name + ".local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();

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

        var (secret, keyVersion) = cipher.Encrypt("stub");
        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            ServerApplicationId = serverApplication.Id,
            ClusterId = clusterId,
            Name = "haproxy-" + name,
            BaseUrl = baseUrl,
            Transport = "Direct",
            ApiHost = "127.0.0.1",
            ApiPort = 1,
            ApiVersion = "v3",
            Username = "stub",
            EncryptedPassword = secret,
            PasswordKeyVersion = keyVersion,
            MonitoringChoice = "Enabled",
            DiscoverySource = "Auto",
            DiscoveryStatus = "Found"
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private async Task<int> SeedParentPlanAsync(
        SeededCluster seeded, string owner)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
        // A config that only touches an existing backend's mode: it passes the
        // client validation on both nodes and writes exactly once per node.
        var inputJson = JsonSerializer.Serialize(new HaproxyConfigInput(
            "fe_cluster_new", true, "http", ":19099",
            "be_cluster_new", true, "http",
            "srv_cluster_new", "127.0.0.1", 19099, null, null));
        var encrypted = cipher.Encrypt(inputJson);
        var parent = new HaproxyChangePlan
        {
            HaproxyInstanceId = seeded.PrimaryInstanceId,
            CreatedBy = owner,
            Kind = "Config",
            ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            InputCiphertext = encrypted.Ciphertext,
            InputKeyVersion = encrypted.KeyVersion,
            BaseVersion = 1,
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
                InputCiphertext = encrypted.Ciphertext,
                InputKeyVersion = encrypted.KeyVersion,
                BaseVersion = 1,
                Status = "Pending",
                ClusterId = seeded.ClusterId,
                ParentPlanId = parent.Id,
                NodeState = "Pending"
            });
        }
        await db.SaveChangesAsync();
        return parent.Id;
    }

    private async Task<HttpClient> ClientForAsync(
        string username, int providerEnvironmentId)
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
