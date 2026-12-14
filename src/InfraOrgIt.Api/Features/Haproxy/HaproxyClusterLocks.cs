using System.Collections.Concurrent;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// One cluster apply at a time, per cluster id.
/// shortcut: a process-wide gate only holds while the API runs as a single
/// replica; with more replicas it must move to the database or a distributed
/// lock. It is a DI singleton rather than a static field so a test host gets
/// its own gate: the cluster ids of two test databases both start at 1, and a
/// shared static gate made two unrelated suites block each other.
/// </summary>
public sealed class HaproxyClusterLocks
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _locks = new();

    public SemaphoreSlim For(int clusterId) =>
        _locks.GetOrAdd(clusterId, _ => new SemaphoreSlim(1, 1));
}
