using System.Data;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Caching;
using Microsoft.Data.SqlClient;
using StackExchange.Redis;

namespace DealerPlatform.Api.Auth;

public sealed record ResolvedIdentity(Guid TenantId, Guid UserId);

/// <summary>
/// Account subject (account id, lower-case "D") → (tenant, user), through <c>platform.usp_ResolveIdentity</c> on the app login with
/// no tenant context (the routing table is the only thing it reads). Cached in Redis 60 s (key <c>dp:{env}:g:idr:{subject}</c>; the
/// subject is an opaque id, not personal data). Unknown links are not cached. Redis down: read SQL.
/// </summary>
public sealed partial class IdentityResolver(
    IConnectionMultiplexer redis, RedisKeys keys, ApiConnectionStrings connections, TimeProvider time, ILogger<IdentityResolver> logger)
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    public async Task<ResolvedIdentity?> ResolveAsync(string subject, CancellationToken ct)
    {
        if (!Guid.TryParseExact(subject, "D", out _))
            return null;
        var key = keys.Global("idr:" + subject);
        try
        {
            var cached = await redis.GetDatabase().StringGetAsync(key);
            if (TimedCacheEntry.TryDecode(cached, time.GetUtcNow(), CacheLifetime, out var payload) && Parse(payload) is { } hit)
                return hit;
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            LogRedisDown(logger, e);
        }

        var resolved = await QueryAsync(subject, ct);
        if (resolved is not null)
        {
            try
            {
                await redis.GetDatabase().StringSetAsync(key, TimedCacheEntry.Encode($"{resolved.TenantId:N}:{resolved.UserId:N}", time.GetUtcNow()), CacheLifetime);
            }
            catch (Exception e) when (e is RedisException or TimeoutException)
            {
                LogRedisDown(logger, e);
            }
        }
        return resolved;
    }

    private async Task<ResolvedIdentity?> QueryAsync(string subject, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connections.App);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("platform.usp_ResolveIdentity", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add(new SqlParameter("@Subject", SqlDbType.NVarChar, 200) { Value = subject });
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        var result = new ResolvedIdentity(reader.GetGuid(0), reader.GetGuid(1));
        // The route is unique per subject; anything else is a broken invariant, and gets no access.
        return await reader.ReadAsync(ct) ? null : result;
    }

    private static ResolvedIdentity? Parse(string payload)
    {
        var parts = payload.Split(':');
        return parts.Length == 2 && Guid.TryParseExact(parts[0], "N", out var t) && Guid.TryParseExact(parts[1], "N", out var u)
            ? new ResolvedIdentity(t, u)
            : null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis unavailable; resolving the account link from SQL")]
    private static partial void LogRedisDown(ILogger logger, Exception exception);
}
