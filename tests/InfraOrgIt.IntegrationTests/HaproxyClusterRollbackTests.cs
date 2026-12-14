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
                // A short client timeout: the deliberate timeouts below are a
                // second, not ten.
                builder.UseSetting("Haproxy:ClientTimeoutSeconds", "1");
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
        var before = canaryApi.Raw;

        using var response = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply?healthCheckTimeoutSeconds=5");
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
        // The restore went through the raw endpoint and put back the pre-apply
        // text, not just the state.
        Assert.Equal(before, canaryApi.ReadRaw());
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
    /// A timeout during the second node's write: the canary was already applied, so
    /// it must go back and the states must be saved, because the catch no longer
    /// skips cancellation.
    /// </summary>
    [Fact]
    public async Task Timeout_on_the_second_node_rolls_back_the_canary_and_saves()
    {
        await using var canaryApi = FakeClusterNodeApi.Start(version: 1);
        await using var secondApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("timeout", canaryApi, secondApi);
        using var client = await ClientForAsync("rollback.timeout",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.timeout");

        var canaryRaw = canaryApi.Raw;
        // The canary commits and stays healthy; the second node's commit never
        // answers, so the API client times out while that write is in flight.
        secondApi.HangOnCommit = true;
        var secondRaw = secondApi.Raw;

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

        Assert.True(canary.NodeState == "RolledBack",
            $"canary {canary.NodeState}, errore: {canary.LastError}; " +
            $"second {second.NodeState}, errore: {second.LastError}");
        // The canary was restored from its pre-apply snapshot.
        Assert.Equal(canaryRaw, canaryApi.ReadRaw());
        // The second node's commit timed out: the outcome is unknown, so it is
        // restored from its snapshot without comparing versions.
        Assert.Equal("RolledBack", second.NodeState);
        Assert.Equal(secondRaw, secondApi.ReadRaw());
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
        var before = canaryApi.Raw;

        using var response = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply?healthCheckTimeoutSeconds=5");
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
        // The restore was refused, so the node is not back on the pre-apply text.
        Assert.NotEqual(before, canaryApi.ReadRaw());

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
                   $"/api/haproxy/changes/{planId}/apply?healthCheckTimeoutSeconds=5"))
            Assert.Equal(HttpStatusCode.BadGateway, first.StatusCode);

        // A second, fresh plan on the same cluster must get past the lock: a lock
        // still held would answer cluster_apply_in_progress instead of failing on
        // the stub again.
        canaryApi.HealRuntime();
        // The failed apply moved the canary version (commit + restore) and left
        // the other node where it was: the fresh plan records the version the
        // canary reports and the second node is brought to the same one.
        var currentVersion = canaryApi.Version;
        otherApi.Version = currentVersion;
        var secondPlanId = await SeedParentPlanAsync(seeded, "rollback.lock",
            currentVersion);
        using var second = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{secondPlanId}/apply");
        var body = await second.Content.ReadAsStringAsync();
        Assert.DoesNotContain("cluster_apply_in_progress", body);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
    }

    /// <summary>
    /// The second node commits, then its health check fails: both the canary and
    /// the second node come back, and the restored configuration is the one the
    /// pre-apply snapshot holds.
    /// </summary>
    [Fact]
    public async Task Health_check_failure_on_the_second_node_rolls_back_both()
    {
        await using var canaryApi = FakeClusterNodeApi.Start(version: 1);
        await using var otherApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("both", canaryApi, otherApi);
        using var client = await ClientForAsync("rollback.both",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.both");

        var firstRaw = canaryApi.Raw;
        var secondRaw = otherApi.Raw;
        otherApi.BreakRuntimeAfterWrite();

        using var response = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply?healthCheckTimeoutSeconds=5");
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
        Assert.Equal("RolledBack", second.NodeState);
        // The fixtures bring the node back to exactly the pre-apply text.
        Assert.Equal(firstRaw, canaryApi.ReadRaw());
        Assert.Equal(secondRaw, otherApi.ReadRaw());
    }

    /// <summary>
    /// The second node's commit is refused after the canary was applied: the
    /// canary goes back, the second node stays Failed and is not restored.
    /// </summary>
    [Fact]
    public async Task Refused_commit_on_the_second_node_rolls_back_only_the_canary()
    {
        await using var canaryApi = FakeClusterNodeApi.Start(version: 1);
        await using var otherApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("secondrefused", canaryApi, otherApi);
        using var client = await ClientForAsync("rollback.secondrefused",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.secondrefused");

        var firstRaw = canaryApi.Raw;
        otherApi.AcceptWrites = false;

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
        Assert.Equal("Failed", second.NodeState);
        Assert.Equal(firstRaw, canaryApi.ReadRaw());
        // No restore reachable on the second node: its version never moved.
        Assert.DoesNotContain(otherApi.Writes, x =>
            x.Method == HttpMethod.Post && x.Path.EndsWith("/raw"));
    }

    /// <summary>
    /// A timeout while the commit is in flight leaves the outcome unknown: the
    /// node is restored without comparing versions.
    /// </summary>
    [Fact]
    public async Task Timeout_during_the_commit_restores_without_comparing_versions()
    {
        await using var canaryApi = FakeClusterNodeApi.Start(version: 1);
        await using var otherApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("committimeout", canaryApi, otherApi);
        using var client = await ClientForAsync("rollback.committimeout",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.committimeout");

        var before = canaryApi.Raw;
        canaryApi.HangOnCommit = true;

        using var response = await SendAsync(client, HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var canary = await db.HaproxyChangePlans.AsNoTracking()
            .SingleAsync(x => x.ParentPlanId == planId &&
                              x.HaproxyInstanceId == seeded.PrimaryInstanceId);
        // The restore was attempted although the version never moved: the
        // outcome was unknown, so no comparison was allowed to skip it. The
        // stub accepted the restore, so the node is back on the pre-apply text.
        Assert.Equal("RolledBack", canary.NodeState);
        Assert.Equal(before, canaryApi.ReadRaw());
    }

    /// <summary>
    /// A cancelled request is a failure like any other: the rollback and the state
    /// save use CancellationToken.None, so they do not die with the request. The
    /// cancellation is raised as soon as the commit has landed, and the test
    /// waits on the restore event before reading the database: no sleep, no race.
    /// </summary>
    [Fact]
    public async Task A_cancelled_request_still_saves_the_outcome()
    {
        await using var canaryApi = FakeClusterNodeApi.Start(version: 1);
        await using var otherApi = FakeClusterNodeApi.Start(version: 1);
        var seeded = await SeedClusterAsync("cancelled", canaryApi, otherApi);
        using var client = await ClientForAsync("rollback.cancelled",
            seeded.ProviderEnvironmentId);
        var planId = await SeedParentPlanAsync(seeded, "rollback.cancelled");

        canaryApi.BreakRuntimeAfterWrite();
        var before = canaryApi.Raw;
        using var cancellation = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/haproxy/changes/{planId}/apply?healthCheckTimeoutSeconds=5")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        var send = client.SendAsync(request, cancellation.Token);
        // Cancel once the commit has landed: the health check is still failing, so
        // the recovery path is where the cancellation is observed.
        await canaryApi.Committed.WaitAsync(TimeSpan.FromSeconds(20));
        cancellation.Cancel();
        try
        {
            using var response = await send;
        }
        catch (Exception)
        {
            // The client side is irrelevant: what matters is the stored state.
        }
        // The recovery path finished restoring the node; the state save follows,
        // so wait for the row to leave Pending instead of reading it blind.
        await canaryApi.Restored.WaitAsync(TimeSpan.FromSeconds(20));
        var parent = await WaitForParentOutcomeAsync(planId);

        Assert.NotEqual("Pending", parent.Status);
        Assert.Equal(before, canaryApi.ReadRaw());
    }

    /// <summary>
    /// Polls the parent row until it leaves Pending, bounded by a deadline: the
    /// restore event says the rollback finished, not that the save did.
    /// </summary>
    private async Task<HaproxyChangePlan> WaitForParentOutcomeAsync(int planId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var parent = await db.HaproxyChangePlans.AsNoTracking()
                .SingleAsync(x => x.Id == planId);
            if (parent.Status != "Pending" || DateTime.UtcNow >= deadline)
                return parent;
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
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
        SeededCluster seeded, string owner, int baseVersion = 1)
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
            BaseVersion = baseVersion,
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
                BaseVersion = baseVersion,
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
        // A stub that is deliberately slow must not trip the test client's own
        // timeout before the API finishes its recovery.
        client.Timeout = TimeSpan.FromMinutes(3);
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
