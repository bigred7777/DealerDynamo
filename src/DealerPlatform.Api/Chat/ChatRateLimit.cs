using System.Globalization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Caching;

namespace DealerPlatform.Api.Chat;

/// <summary>
/// Chat plan C12: a dealership user may send <see cref="Limit"/> new messages a minute (a fixed window in Redis, per user, through
/// <see cref="IRateLimiter"/>, which fails open when Redis is down). Only new sends that passed access and validation are counted; a replay
/// of a stored client message id is not. A refused send is counted too, but never extends the window (the TTL is set by its first hit).
/// </summary>
public sealed class ChatRateLimit(IRateLimiter limiter, RedisKeys keys)
{
    public const int Limit = 30;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Task 3: status heartbeats a user may send a minute (one a minute is normal; a state change adds one). Bounds the dealership-wide
    /// status nudges one client could cause. Same window, same fail-open limiter, its own bucket.
    /// </summary>
    public const int PresenceLimit = 30;

    /// <summary>Counts one send by <paramref name="userId"/> of <paramref name="tenantId"/>.</summary>
    public Task<RateLimitResult> HitAsync(Guid tenantId, Guid userId, CancellationToken ct) =>
        limiter.HitAsync(keys.Tenant(tenantId, $"chat:send:{userId:N}"), Limit, Window, ct);

    /// <summary>
    /// Task 4: counts one send by the staff member with sign-in subject <paramref name="staffSubject"/>, across every dealership (a global
    /// key: staff belong to no dealership). Same limit and window as a dealership user's sends.
    /// </summary>
    public Task<RateLimitResult> HitStaffAsync(string staffSubject, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(staffSubject);
        return limiter.HitAsync(keys.Global($"chat:staff-send:{staffSubject}"), Limit, Window, ct);
    }

    /// <summary>Counts one status heartbeat by <paramref name="userId"/> of <paramref name="tenantId"/>.</summary>
    public Task<RateLimitResult> HitPresenceAsync(Guid tenantId, Guid userId, CancellationToken ct) =>
        limiter.HitAsync(keys.Tenant(tenantId, $"chat:presence-hits:{userId:N}"), PresenceLimit, Window, ct);

    /// <summary>429 <c>rate-limited</c> with <c>Retry-After</c> in whole seconds (at least 1).</summary>
    public static IResult Refused(HttpContext context, TimeSpan retryAfter) =>
        Refused(context, retryAfter, "Too many messages. Try again in a moment.");

    /// <summary>429 <c>rate-limited</c> with <c>Retry-After</c> in whole seconds (at least 1) and the given title.</summary>
    public static IResult Refused(HttpContext context, TimeSpan retryAfter, string title)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Problems.Result(StatusCodes.Status429TooManyRequests, ProblemTypes.RateLimited, title);
    }
}
