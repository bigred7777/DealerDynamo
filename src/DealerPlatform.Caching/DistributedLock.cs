using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Caching;

/// <summary>Redis is unreachable, so the lock cannot be granted. Fail closed: the caller must not run unguarded.</summary>
public sealed class LockUnavailableException(string key, Exception inner)
    : Exception($"Distributed lock '{key}' is unavailable because Redis is unreachable.", inner);

public interface ILockHandle : IAsyncDisposable
{
    string Key { get; }

    /// <summary>Resets the TTL if this handle still owns the lock; false if it expired or was taken over.</summary>
    Task<bool> ExtendAsync(TimeSpan ttl);

    /// <summary>Deletes the lock only if this handle still owns it. Safe to call twice.</summary>
    Task ReleaseAsync();
}

public interface IDistributedLock
{
    /// <summary>Null when someone else holds the lock. <paramref name="key"/> must come from <see cref="RedisKeys"/>.</summary>
    Task<ILockHandle?> TryAcquireAsync(string key, TimeSpan ttl, CancellationToken ct);
}

public sealed class RedisDistributedLock(IConnectionMultiplexer redis, RedisKeys keys, ILogger<RedisDistributedLock> logger) : IDistributedLock
{
    private const string ReleaseScript = "if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) else return 0 end";
    private const string ExtendScript = "if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('PEXPIRE', KEYS[1], ARGV[2]) else return 0 end";

    public async Task<ILockHandle?> TryAcquireAsync(string key, TimeSpan ttl, CancellationToken ct)
    {
        keys.RequirePrefixed(key);
        if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl));
        ct.ThrowIfCancellationRequested();
        var token = Guid.NewGuid().ToString("N");
        try
        {
            var won = await redis.GetDatabase().StringSetAsync(key, token, ttl, When.NotExists);
            return won ? new Handle(redis, key, token, logger) : null;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            throw new LockUnavailableException(key, ex);
        }
    }

    private sealed class Handle(IConnectionMultiplexer redis, string key, string token, ILogger logger) : ILockHandle
    {
        private int _released;

        public string Key => key;

        public async Task<bool> ExtendAsync(TimeSpan ttl)
        {
            try
            {
                var r = await redis.GetDatabase().ScriptEvaluateAsync(ExtendScript, [(RedisKey)key], [token, (long)ttl.TotalMilliseconds]);
                return (long)r == 1;
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                throw new LockUnavailableException(key, ex);
            }
        }

        public async Task ReleaseAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1) return;
            try
            {
                await redis.GetDatabase().ScriptEvaluateAsync(ReleaseScript, [(RedisKey)key], [token]);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                // The TTL frees the lock; nothing else to do.
                logger.LogWarning(ex, "Could not release lock {Key}; it will expire by TTL", key);
            }
        }

        public async ValueTask DisposeAsync() => await ReleaseAsync();
    }
}
