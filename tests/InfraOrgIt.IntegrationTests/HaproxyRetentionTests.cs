using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// HAProxy retention: keep the newest N snapshots per instance, always keep the
/// ones belonging to the latest cluster plan, and never delete a plan a
/// surviving snapshot points at.
/// </summary>
public sealed class HaproxyRetentionTests
{
    [Fact]
    public async Task Keeps_the_newest_snapshots_and_drops_the_older_ones()
    {
        var connectionString = await TestMySql.CreateDatabaseAsync(
            "HaproxyRetentionKeep");
        var options = Options(connectionString);
        int instanceId;
        await using (var db = new InfraOrgItDbContext(options))
        {
            instanceId = await SeedInstanceAsync(db, "keep");
            for (var i = 0; i < 8; i++)
                db.HaproxyConfigSnapshots.Add(Snapshot(instanceId, i));
            await db.SaveChangesAsync();
        }

        var removed = await RunAsync(connectionString, keep: 5);

        await using var check = new InfraOrgItDbContext(Options(connectionString));
        var ids = await check.HaproxyConfigSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId)
            .OrderBy(x => x.Reason)
            .Select(x => x.Reason)
            .ToListAsync();
        Assert.Equal(5, ids.Count);
        Assert.Equal(3, removed.Snapshots);
        // The newest by Id survive: reasons s3..s7.
        Assert.Equal(["s3", "s4", "s5", "s6", "s7"], ids);
    }

    [Fact]
    public async Task Always_keeps_the_snapshots_of_the_latest_cluster_plan()
    {
        var connectionString = await TestMySql.CreateDatabaseAsync(
            "HaproxyRetentionCluster");
        var options = Options(connectionString);
        int instanceId;
        int protectedPlanId;
        int protectedSnapshotId;
        await using (var db = new InfraOrgItDbContext(options))
        {
            instanceId = await SeedInstanceAsync(db, "cluster");
            var plan = new HaproxyChangePlan
            {
                HaproxyInstanceId = instanceId,
                CreatedBy = "tester",
                Kind = "Config",
                ExpiresAt = DateTime.UtcNow.AddMinutes(5),
                InputCiphertext = "x",
                InputKeyVersion = 1,
                Status = "Pending"
            };
            db.HaproxyChangePlans.Add(plan);
            await db.SaveChangesAsync();
            protectedPlanId = plan.Id;

            // The oldest snapshot belongs to the newest plan: it is the
            // realignment point and must survive the trim.
            var oldest = Snapshot(instanceId, 0);
            oldest.PlanId = protectedPlanId;
            db.HaproxyConfigSnapshots.Add(oldest);
            await db.SaveChangesAsync();
            protectedSnapshotId = oldest.Id;
            for (var i = 1; i < 8; i++)
                db.HaproxyConfigSnapshots.Add(Snapshot(instanceId, i));
            await db.SaveChangesAsync();
        }

        await RunAsync(connectionString, keep: 3);

        await using var check = new InfraOrgItDbContext(Options(connectionString));
        var ids = await check.HaproxyConfigSnapshots.AsNoTracking()
            .Where(x => x.HaproxyInstanceId == instanceId)
            .Select(x => x.Id)
            .ToListAsync();
        Assert.Contains(protectedSnapshotId, ids);
        // The newest 3 plus the protected one.
        Assert.Equal(4, ids.Count);
    }

    [Fact]
    public async Task Never_deletes_a_plan_a_surviving_snapshot_points_at()
    {
        var connectionString = await TestMySql.CreateDatabaseAsync(
            "HaproxyRetentionPlan");
        var options = Options(connectionString);
        int referencedPlanId;
        int orphanPlanId;
        await using (var db = new InfraOrgItDbContext(options))
        {
            var instanceId = await SeedInstanceAsync(db, "plan");
            var referenced = new HaproxyChangePlan
            {
                HaproxyInstanceId = instanceId,
                CreatedBy = "tester",
                Kind = "Config",
                ExpiresAt = DateTime.UtcNow.AddDays(-30),
                InputCiphertext = "x",
                InputKeyVersion = 1,
                Status = "Applied"
            };
            var orphan = new HaproxyChangePlan
            {
                HaproxyInstanceId = instanceId,
                CreatedBy = "tester",
                Kind = "Config",
                ExpiresAt = DateTime.UtcNow.AddDays(-30),
                InputCiphertext = "x",
                InputKeyVersion = 1,
                Status = "Expired"
            };
            db.HaproxyChangePlans.AddRange(referenced, orphan);
            await db.SaveChangesAsync();
            referencedPlanId = referenced.Id;
            orphanPlanId = orphan.Id;
            var snapshot = Snapshot(instanceId, 0);
            snapshot.PlanId = referencedPlanId;
            db.HaproxyConfigSnapshots.Add(snapshot);
            await db.SaveChangesAsync();
        }

        await RunAsync(connectionString, keep: 50);

        await using var check = new InfraOrgItDbContext(Options(connectionString));
        var plans = await check.HaproxyChangePlans.AsNoTracking()
            .Select(x => x.Id)
            .ToListAsync();
        Assert.Contains(referencedPlanId, plans);
        Assert.DoesNotContain(orphanPlanId, plans);
    }

    private static DbContextOptions<InfraOrgItDbContext> Options(string cs) =>
        new DbContextOptionsBuilder<InfraOrgItDbContext>().UseMySQL(cs).Options;

    private static HaproxyConfigSnapshot Snapshot(int instanceId, int index) =>
        new()
        {
            HaproxyInstanceId = instanceId,
            CreatedBy = "tester",
            ConfigurationVersion = index,
            RawCiphertext = "x",
            RawKeyVersion = 1,
            Reason = "s" + index
        };

    private static async Task<(int Snapshots, int Plans)> RunAsync(
        string connectionString, int keep)
    {
        var services = new ServiceCollection();
        services.AddDbContext<InfraOrgItDbContext>(o => o.UseMySQL(connectionString));
        await using var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Haproxy:SnapshotRetentionCount"] = keep.ToString(),
                ["Haproxy:PlanRetentionDays"] = "7"
            })
            .Build();
        var service = new HaproxyRetentionService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            configuration,
            NullLogger<HaproxyRetentionService>.Instance);
        return await service.PurgeAsync(CancellationToken.None);
    }

    private static async Task<int> SeedInstanceAsync(
        InfraOrgItDbContext db, string suffix)
    {
        var provider = new Provider { Name = "Retention Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Retention Env " + suffix,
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
            Name = "Retention proxy " + suffix,
            IpAddress = "10.80.0.1",
            Hostname = "retention.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            Name = "hap-retention-" + suffix,
            BaseUrl = "http://127.0.0.1:5555",
            Transport = "SshForward",
            ApiVersion = "v3"
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }
}
