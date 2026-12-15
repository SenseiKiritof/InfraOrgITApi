using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// The cluster apply gate moved from a process-wide semaphore to a MySQL named
/// advisory lock: two API replicas sharing the database must see the same lock,
/// different clusters and different databases must not block each other.
/// </summary>
public sealed class HaproxyClusterLockTests
{
    [Fact]
    public async Task Advisory_lock_is_exclusive_across_two_hosts_sharing_the_database()
    {
        var connectionString =
            await TestMySql.CreateDatabaseAsync("ClusterLockShared");
        using var hostA = BuildProvider(connectionString);
        using var hostB = BuildProvider(connectionString);
        var locksA = hostA.GetRequiredService<HaproxyClusterLocks>();
        var locksB = hostB.GetRequiredService<HaproxyClusterLocks>();

        var first = await locksA.TryAcquireAsync(42, CancellationToken.None);
        Assert.NotNull(first);
        var blocked = await locksB.TryAcquireAsync(42, CancellationToken.None);
        Assert.Null(blocked);

        await first!.DisposeAsync();
        var second = await locksB.TryAcquireAsync(42, CancellationToken.None);
        Assert.NotNull(second);
        await second!.DisposeAsync();
    }

    [Fact]
    public async Task Different_clusters_and_databases_do_not_block_each_other()
    {
        var connectionA =
            await TestMySql.CreateDatabaseAsync("ClusterLockA");
        var connectionB =
            await TestMySql.CreateDatabaseAsync("ClusterLockB");
        using var hostA1 = BuildProvider(connectionA);
        using var hostA2 = BuildProvider(connectionA);
        using var hostB = BuildProvider(connectionB);
        var locksA1 = hostA1.GetRequiredService<HaproxyClusterLocks>();
        var locksA2 = hostA2.GetRequiredService<HaproxyClusterLocks>();
        var locksB = hostB.GetRequiredService<HaproxyClusterLocks>();

        var clusterOne =
            await locksA1.TryAcquireAsync(1, CancellationToken.None);
        Assert.NotNull(clusterOne);
        var otherCluster = await locksA2.TryAcquireAsync(2, CancellationToken.None);
        Assert.NotNull(otherCluster);
        var otherDatabase =
            await locksB.TryAcquireAsync(1, CancellationToken.None);
        Assert.NotNull(otherDatabase);

        await clusterOne!.DisposeAsync();
        await otherCluster!.DisposeAsync();
        await otherDatabase!.DisposeAsync();
    }

    [Fact]
    public void Lock_name_is_bounded_and_database_scoped()
    {
        var first = HaproxyClusterLocks.LockName("infraorgit_a", 7);
        var second = HaproxyClusterLocks.LockName("infraorgit_b", 7);
        var otherCluster = HaproxyClusterLocks.LockName("infraorgit_a", 8);

        Assert.True(first.Length <= 64, first);
        Assert.Contains("7", first);
        Assert.NotEqual(first, second);
        Assert.NotEqual(first, otherCluster);
    }

    private static ServiceProvider BuildProvider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddDbContext<InfraOrgItDbContext>(options =>
            options.UseMySQL(connectionString));
        services.AddSingleton<HaproxyClusterLocks>();
        return services.BuildServiceProvider();
    }
}
