using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// One cluster apply at a time, per cluster id, across API replicas.
/// On MySQL/MariaDB the gate is a named advisory lock (GET_LOCK) held on a
/// dedicated connection of a private scope for the duration of the apply, so
/// every replica sharing the database sees the same lock. Any other provider
/// (SQLite in standalone/local mode, one process) falls back to an in-process
/// semaphore. The lock name carries a hash of the database name so two
/// databases on one MySQL server (test suites, a staging copy) do not block
/// each other.
/// </summary>
public sealed class HaproxyClusterLocks
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _fallback = new();

    public HaproxyClusterLocks(IServiceScopeFactory scopes) => _scopes = scopes;

    /// <summary>
    /// Non-blocking attempt: returns a handle that releases the lock on
    /// disposal, or null when another apply holds it.
    /// </summary>
    public async Task<IAsyncDisposable?> TryAcquireAsync(
        int clusterId, CancellationToken ct)
    {
        var scope = _scopes.CreateScope();
        try
        {
            var db = scope.ServiceProvider
                .GetRequiredService<InfraOrgItDbContext>();
            var provider = db.Database.ProviderName ?? "";
            if (provider.Contains("MySql", StringComparison.OrdinalIgnoreCase))
            {
                var connection = db.Database.GetDbConnection();
                if (connection.State != ConnectionState.Open)
                    await connection.OpenAsync(ct);
                var name = LockName(connection.Database, clusterId);
                var acquired = await ScalarAsync(connection,
                    "SELECT GET_LOCK(@name, 0)", name, ct);
                if (acquired is not null && Convert.ToInt64(acquired) == 1)
                    return new MySqlLockHandle(scope, connection, name);
                scope.Dispose();
                return null;
            }
            scope.Dispose();
        }
        catch
        {
            scope.Dispose();
            throw;
        }

        var gate = _fallback.GetOrAdd(clusterId, _ => new SemaphoreSlim(1, 1));
        return gate.Wait(0) ? new SemaphoreHandle(gate) : null;
    }

    /// <summary>
    /// MySQL caps a lock name at 64 characters: hash the database name to keep
    /// the name short and still database-scoped.
    /// </summary>
    public static string LockName(string database, int clusterId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(database ?? "")))[..16];
        return $"haproxy-cluster-{clusterId}-{hash}";
    }

    private static async Task<object?> ScalarAsync(
        DbConnection connection, string sql, string name,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@name";
        parameter.Value = name;
        command.Parameters.Add(parameter);
        return await command.ExecuteScalarAsync(ct);
    }

    private sealed class MySqlLockHandle : IAsyncDisposable
    {
        private readonly IServiceScope _scope;
        private readonly DbConnection _connection;
        private readonly string _name;
        private bool _disposed;

        public MySqlLockHandle(
            IServiceScope scope, DbConnection connection, string name)
        {
            _scope = scope;
            _connection = connection;
            _name = name;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                await ScalarAsync(_connection,
                    "SELECT RELEASE_LOCK(@name)", _name,
                    CancellationToken.None);
            }
            catch
            {
                // Closing the connection releases the advisory lock anyway.
            }
            finally
            {
                try
                {
                    await _connection.CloseAsync();
                }
                catch
                {
                    // The handle is being disposed: nothing useful to do.
                }
                _scope.Dispose();
            }
        }
    }

    private sealed class SemaphoreHandle : IAsyncDisposable
    {
        private readonly SemaphoreSlim _gate;
        private bool _released;

        public SemaphoreHandle(SemaphoreSlim gate) => _gate = gate;

        public ValueTask DisposeAsync()
        {
            if (!_released)
            {
                _released = true;
                _gate.Release();
            }
            return ValueTask.CompletedTask;
        }
    }
}
