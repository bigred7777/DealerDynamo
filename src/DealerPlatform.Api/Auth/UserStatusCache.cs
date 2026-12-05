using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// A user's status, read as their tenant (RLS applies) and cached in Redis 60 s under <c>t:{tenant}:user:{id}:status</c>, so a
/// disabled user is refused within a minute (Review Focus 3). Freshness is decided with the injected <see cref="TimeProvider"/>.
/// Redis down: read SQL (never "assume active").
/// </summary>
public sealed partial class UserStatusCache(
    IConnectionMultiplexer redis, RedisKeys keys, Func<Guid, PlatformDbContext> contexts, TimeProvider time, ILogger<UserStatusCache> logger)
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private string Key(Guid tenantId, Guid userId) => keys.Tenant(tenantId, $"user:{userId:N}:status");

    /// <summary>Null when the user does not exist in the tenant.</summary>
    public async Task<UserStatus?> GetAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        var key = Key(tenantId, userId);
        try
        {
            var cached = await redis.GetDatabase().StringGetAsync(key);
            if (TimedCacheEntry.TryDecode(cached, time.GetUtcNow(), CacheLifetime, out var payload) && Enum.TryParse<UserStatus>(payload, out var hit))
                return hit;
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            LogRedisDown(logger, e, tenantId);
        }

        UserStatus? status;
        await using (var db = contexts(tenantId))
            status = await db.Set<User>().Where(u => u.Id == userId).Select(u => (UserStatus?)u.Status).SingleOrDefaultAsync(ct);
        if (status is { } known)
        {
            try
            {
                await redis.GetDatabase().StringSetAsync(key, TimedCacheEntry.Encode(known.ToString(), time.GetUtcNow()), CacheLifetime);
            }
            catch (Exception e) when (e is RedisException or TimeoutException)
            {
                LogRedisDown(logger, e, tenantId);
            }
        }
        return status;
    }

    /// <summary>Drops the cached status (user administration calls this after changing it). Throws if Redis is unreachable.</summary>
    public async Task InvalidateAsync(Guid tenantId, Guid userId) => await redis.GetDatabase().KeyDeleteAsync(Key(tenantId, userId));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis unavailable; reading user status of tenant {TenantId} from SQL")]
    private static partial void LogRedisDown(ILogger logger, Exception exception, Guid tenantId);
}
