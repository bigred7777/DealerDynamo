using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Caching;

public readonly record struct RateLimitResult(bool Allowed, int Remaining, TimeSpan RetryAfter);

public interface IRateLimiter
{
    /// <summary>Counts one hit in a fixed window. <paramref name="key"/> must come from <see cref="RedisKeys"/>.</summary>
    Task<RateLimitResult> HitAsync(string key, int limit, TimeSpan window, CancellationToken ct);
}

/// <summary>Fixed-window limiter. Fails OPEN (allows, with a warning) when Redis is unreachable.</summary>
public sealed class RedisRateLimiter(IConnectionMultiplexer redis, RedisKeys keys, ILogger<RedisRateLimiter> logger) : IRateLimiter
{
    // INCR and the first-hit PEXPIRE are one atomic script, so a crash between them cannot leave a key without TTL.
    private const string Script = """
        local c = redis.call('INCR', KEYS[1])
        local t = redis.call('PTTL', KEYS[1])
        if c == 1 or t < 0 then
          redis.call('PEXPIRE', KEYS[1], ARGV[1])
          t = tonumber(ARGV[1])
        end
        return {c, t}
        """;

    public async Task<RateLimitResult> HitAsync(string key, int limit, TimeSpan window, CancellationToken ct)
    {
        keys.RequirePrefixed(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));
        ct.ThrowIfCancellationRequested();
        try
        {
            var r = (long[])(await redis.GetDatabase().ScriptEvaluateAsync(Script, [(RedisKey)key], [(long)window.TotalMilliseconds]))!;
            var count = r[0];
            var allowed = count <= limit;
            return new RateLimitResult(allowed, (int)Math.Max(0, limit - count), allowed ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Max(0, r[1])));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Redis unavailable; rate limit {Key} fails open", key);
            return new RateLimitResult(true, limit, TimeSpan.Zero);
        }
    }
}
