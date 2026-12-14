using System.Globalization;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Caching;

namespace DealerPlatform.Api.Endpoints.Admin;

/// <summary>
/// User management Task 3 (spec U4): a dealership sends at most <see cref="Limit"/> invitation emails an hour, through the People endpoints
/// (invite, send again, invite again). A fixed window in Redis per dealership, through <see cref="IRateLimiter"/>, which fails open when
/// Redis is down (the existing rule for every limit). A hit is counted after the request is validated and before anything is written; a
/// refused hit is counted too but never extends the window. The staff console's invitations are not limited.
/// </summary>
public sealed class PeopleInvitationLimit(IRateLimiter limiter, RedisKeys keys)
{
    public const int Limit = 20;

    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    /// <summary>Counts one invitation email of <paramref name="tenantId"/>.</summary>
    public Task<RateLimitResult> HitAsync(Guid tenantId, CancellationToken ct) =>
        limiter.HitAsync(keys.Tenant(tenantId, "people:invitations"), Limit, Window, ct);

    /// <summary>429 <c>rate-limited</c> with <c>Retry-After</c> in whole seconds (at least 1).</summary>
    public static IResult Refused(HttpContext context, TimeSpan retryAfter)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Problems.Result(StatusCodes.Status429TooManyRequests, ProblemTypes.RateLimited, "Too many invitations. Try again later.",
            $"A dealership can send at most {Limit} invitations an hour.");
    }
}

/// <summary>
/// User management Task 3: after a People change has committed, drops the person's cached permissions and (for deactivate and reactivate) their
/// cached status, so the change applies at once rather than within the caches' 60 seconds. <see cref="PermissionInvalidationInterceptor"/>
/// already evicts permissions when the role rows are saved, but that runs before the transaction commits, so a request in between could cache
/// the old roles again; this second eviction runs after the commit. Best effort: the change is committed, so a failure (Redis down) is logged
/// with the error type only and never thrown; the 60 second lifetimes still bound how stale a cache can be.
/// </summary>
public sealed partial class PeopleCacheEvictions(PermissionCache permissions, UserStatusCache statuses, ILogger<PeopleCacheEvictions> log)
{
    public async Task EvictAsync(Guid tenantId, Guid userId, bool status)
    {
        // Each on its own: a failed permission eviction never skips the status eviction (final review A3).
        await TryAsync(() => permissions.InvalidateAsync(tenantId, userId), tenantId, userId);
        if (status)
            await TryAsync(() => statuses.InvalidateAsync(tenantId, userId), tenantId, userId);
    }

    private async Task TryAsync(Func<Task> evict, Guid tenantId, Guid userId)
    {
        try
        {
            await evict();
        }
        catch (Exception e)
        {
            LogEvictionFailed(log, userId, tenantId, e.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Cache eviction after a People change of user {UserId} in tenant {TenantId} failed ({ErrorType}); it applies within 60 seconds")]
    private static partial void LogEvictionFailed(ILogger logger, Guid userId, Guid tenantId, string errorType);
}

/// <summary>
/// Account recovery Task 1 (spec R10): a dealership's people have their two-factor reset at most <see cref="Limit"/> times an hour, by its
/// administrators and by DealerDynamo staff together (one counter). A fixed window in Redis per dealership, through <see cref="IRateLimiter"/>,
/// which fails open when Redis is down (the existing rule for every limit). Counted inside the dealership's People lock after every refusal
/// and before anything is written, once per request even if a deadlock makes the write run again; a refused hit never extends the window.
/// </summary>
public sealed class PeopleResetLimit(IRateLimiter limiter, RedisKeys keys)
{
    public const int Limit = 10;

    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    /// <summary>Counts one two-factor reset of a person of <paramref name="tenantId"/>.</summary>
    public Task<RateLimitResult> HitAsync(Guid tenantId, CancellationToken ct) =>
        limiter.HitAsync(keys.Tenant(tenantId, "people:two-factor-resets"), Limit, Window, ct);

    /// <summary>429 <c>rate-limited</c> with <c>Retry-After</c> in whole seconds (at least 1).</summary>
    public static IResult Refused(HttpContext context, TimeSpan retryAfter)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Problems.Result(StatusCodes.Status429TooManyRequests, ProblemTypes.RateLimited, "Too many two-factor resets. Try again later.",
            $"A dealership can reset two-factor at most {Limit} times an hour.");
    }
}
