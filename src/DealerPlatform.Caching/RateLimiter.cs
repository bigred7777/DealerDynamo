using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DealerPlatform.Caching;

public readonly record struct RateLimitResult(bool Allowed, int Remaining, TimeSpan RetryAfter);

public interface IRateLimiter
{
    /// <summary>Counts one hit in a fixed window. <paramref name="key"/> must come from <see cref="RedisKeys"/>.</summary>
    Task<RateLimitResult> HitAsync(string key, int limit, TimeSpan window, CancellationToken ct);

    /// <summary>
    /// Reads a window's count without counting a hit: allowed while fewer than <paramref name="limit"/> hits were counted. Used for
    /// buckets that count only some outcomes (failures), checked before the attempt and hit after it.
    /// </summary>
    Task<RateLimitResult> PeekAsync(string key, int limit, CancellationToken ct);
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

    private const string PeekScript = """
        local c = tonumber(redis.call('GET', KEYS[1]) or '0')
        local t = redis.call('PTTL', KEYS[1])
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
            LogFailOpen(ex, key);
            return new RateLimitResult(true, limit, TimeSpan.Zero);
        }
    }

    public async Task<RateLimitResult> PeekAsync(string key, int limit, CancellationToken ct)
    {
        keys.RequirePrefixed(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ct.ThrowIfCancellationRequested();
        try
        {
            var r = (long[])(await redis.GetDatabase().ScriptEvaluateAsync(PeekScript, [(RedisKey)key]))!;
            var count = r[0];
            var allowed = count < limit;
            return new RateLimitResult(allowed, (int)Math.Max(0, limit - count), allowed ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Max(0, r[1])));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            LogFailOpen(ex, key);
            return new RateLimitResult(true, limit, TimeSpan.Zero);
        }
    }

    /// <summary>Logs the bucket, never the key: keys can carry a client IP or an account hash (no PII in logs).</summary>
    private void LogFailOpen(Exception ex, string key) =>
        logger.LogWarning("Redis unavailable ({ErrorType}); rate limit bucket {Bucket} fails open", ex.GetType().Name, Bucket(key));

    /// <summary>
    /// The key without its environment prefix and its subject: <c>dp:{env}:rl:account:login:ip:203.0.113.9</c> becomes
    /// <c>rl:account:login:ip</c>. The subject is the last segment, except that an IPv6 address contains colons, so everything after
    /// a known subject marker (<c>:ip:</c>, <c>:id:</c>) is dropped first.
    /// </summary>
    internal string Bucket(string key)
    {
        var name = key.StartsWith(keys.Prefix, StringComparison.Ordinal) ? key[keys.Prefix.Length..] : key;
        foreach (var marker in (string[])[":ip:", ":id:"])
        {
            var at = name.IndexOf(marker, StringComparison.Ordinal);
            if (at >= 0) return name[..(at + marker.Length - 1)];
        }
        var last = name.LastIndexOf(':');
        return last > 0 ? name[..last] : name;
    }
}
