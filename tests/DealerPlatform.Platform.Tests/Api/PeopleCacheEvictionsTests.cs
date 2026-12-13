using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Caching;
using DealerPlatform.Data;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Final review A3: after a People change, the person's cached permissions and cached status are evicted each on its own, so a failure of the
/// first never skips the second. Redis is a stand-in that fails every delete of a permissions key and records the others.
/// </summary>
public sealed class PeopleCacheEvictionsTests
{
    /// <summary>An <see cref="IConnectionMultiplexer"/> whose database fails deletes of <c>perm:</c> keys and records every other deleted key.</summary>
    internal class PermissionDeletesFail : System.Reflection.DispatchProxy
    {
        private IDatabase? _database;
        private List<string>? _deleted;

        public static (IConnectionMultiplexer Redis, List<string> Deleted) Create()
        {
            var deleted = new List<string>();
            var multiplexer = Create<IConnectionMultiplexer, PermissionDeletesFail>();
            var database = Create<IDatabase, PermissionDeletesFail>();
            ((PermissionDeletesFail)(object)database)._deleted = deleted;
            ((PermissionDeletesFail)(object)multiplexer)._database = database;
            return (multiplexer, deleted);
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IConnectionMultiplexer.GetDatabase) && _database is not null)
                return _database;
            if (targetMethod?.Name == nameof(IDatabase.KeyDeleteAsync) && args is [RedisKey key, ..] && _deleted is not null)
            {
                if (key.ToString().Contains(":perm:", StringComparison.Ordinal))
                    return Task.FromException<bool>(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "test: Redis unreachable"));
                lock (_deleted)
                    _deleted.Add(key.ToString());
                return Task.FromResult(true);
            }
            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    [Fact]
    public async Task A_failed_permission_eviction_does_not_skip_the_status_eviction()
    {
        var (redis, deleted) = PermissionDeletesFail.Create();
        var keys = new RedisKeys("test");
        Func<Guid, PlatformDbContext> noDatabase = _ => throw new InvalidOperationException("not read in this test");
        var evictions = new PeopleCacheEvictions(
            new PermissionCache(redis, keys, noDatabase, NullLogger<PermissionCache>.Instance),
            new UserStatusCache(redis, keys, noDatabase, TimeProvider.System, NullLogger<UserStatusCache>.Instance),
            NullLogger<PeopleCacheEvictions>.Instance);
        var (tenantId, userId) = (Guid.NewGuid(), Guid.NewGuid());

        await evictions.EvictAsync(tenantId, userId, status: true);

        Assert.Equal([keys.Tenant(tenantId, $"user:{userId:N}:status")], deleted);
    }
}
