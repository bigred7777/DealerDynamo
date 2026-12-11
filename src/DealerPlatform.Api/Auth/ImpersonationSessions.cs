using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// The one place an impersonation session (Plan 5 Task 6, <see cref="ImpersonationSession"/>) is judged. A session is valid for a request
/// when the <see cref="SessionHeader"/> value is exactly one Guid in "D" format naming a row that, read now from the database (never a
/// cache) on the platform login as the header tenant (RLS), belongs to that tenant, was started by the calling operator (exact account id),
/// has started (final review A3: <c>StartedAt</c> not after now), has not ended, has not expired (by the app clock) and whose tenant is not Closed. Anything else (absent, malformed, several values,
/// unknown, another tenant's or operator's, ended, expired, Closed) is not valid; the caller refuses.
/// Lifetimes: <see cref="DefaultLifetime"/> from start or renewal, never past <see cref="MaxLifetime"/> after the start. Singleton.
/// </summary>
public sealed class ImpersonationSessions(ApiConnectionStrings connections, TimeProvider time)
{
    /// <summary>The header naming the session, beside <see cref="TenantResolutionMiddleware.ImpersonationHeader"/>.</summary>
    public const string SessionHeader = "X-Impersonation-Session";

    /// <summary>A session's reason: required, at most this many characters (after trimming).</summary>
    public const int MaxReasonLength = ImpersonationSession.MaxReasonLength;

    /// <summary>How long a session lasts from its start, and from each renewal.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(30);

    /// <summary>The longest a session can last, from its start, however often it is renewed (also a CHECK constraint on the table).</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(8);

    /// <summary>A live session: its id and reason (the reason is audited, never logged).</summary>
    public sealed record Live(Guid SessionId, string Reason);

    /// <summary>
    /// The outcome of <see cref="ValidateAsync"/>: the live session, or why there is none (<see cref="RefusalCode"/>, one of
    /// <see cref="Invalid"/>, <see cref="TenantClosed"/>, <see cref="Ended"/>, <see cref="Expired"/>).
    /// </summary>
    public sealed record Validation(Live? Session, string? RefusalCode);

    /// <summary>Not the caller's own session of this dealer (absent, malformed, unknown, another dealer's or operator's, not started, no reason).</summary>
    public const string Invalid = "impersonation-invalid";

    /// <summary>The caller's own session, and the dealer is Closed.</summary>
    public const string TenantClosed = "tenant-closed";

    /// <summary>The caller's own session, ended.</summary>
    public const string Ended = "impersonation-ended";

    /// <summary>The caller's own session, expired.</summary>
    public const string Expired = "impersonation-expired";

    /// <summary>The app clock's now (UTC), as stored (datetime2(3) has millisecond precision).</summary>
    public DateTime UtcNow
    {
        get
        {
            var now = time.GetUtcNow().UtcDateTime;
            return new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
        }
    }

    /// <summary>When a session started at <paramref name="startedAt"/> expires if renewed at <paramref name="now"/>, or null past its maximum.</summary>
    public static DateTime? RenewedExpiry(DateTime startedAt, DateTime now)
    {
        var max = startedAt + MaxLifetime;
        if (now >= max)
            return null;
        var renewed = now + DefaultLifetime;
        return renewed < max ? renewed : max;
    }

    /// <summary>The single session id in <paramref name="values"/> ("D" format), or null (absent, several values, malformed, empty).</summary>
    public static Guid? ParseHeader(Microsoft.Extensions.Primitives.StringValues values) =>
        values.Count == 1 && Guid.TryParseExact(values[0], "D", out var id) && id != Guid.Empty ? id : null;

    /// <summary>
    /// The live session named by <paramref name="header"/> for <paramref name="operatorSubject"/> impersonating <paramref name="tenantId"/>,
    /// or why it is not valid (see the type remarks). Reads the database every time. Plan 7 Task 1: the reason says something about a session
    /// only when it is the caller's own session of this dealer, so nothing about another operator's session (or another dealer's, which the
    /// read does not even see: RLS on the header tenant) leaks: anything else is <see cref="Invalid"/>. For the caller's own session, in order:
    /// the dealer is Closed (<see cref="TenantClosed"/>: staff cannot start another), ended (<see cref="Ended"/>), expired (<see cref="Expired"/>).
    /// </summary>
    public async Task<Validation> ValidateAsync(Guid tenantId, string operatorSubject, Microsoft.Extensions.Primitives.StringValues header, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || string.IsNullOrEmpty(operatorSubject) || ParseHeader(header) is not { } sessionId)
            return new Validation(null, Invalid);

        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connections.Platform).Options;
        await using var db = new PlatformDbContext(options, new TargetTenant(tenantId));
        var row = await (
                from s in db.Set<ImpersonationSession>().AsNoTracking()
                join t in db.Set<Tenant>().AsNoTracking() on s.TenantId equals t.Id
                where s.Id == sessionId && s.TenantId == tenantId
                select new { s.TenantId, s.OperatorSubject, s.Reason, s.StartedAt, s.ExpiresAt, s.EndedAt, t.Status })
            .SingleOrDefaultAsync(ct);

        var now = UtcNow;
        if (row is null
            || row.TenantId != tenantId
            || !string.Equals(row.OperatorSubject, operatorSubject, StringComparison.Ordinal)
            // Final review A3: a session not started yet (StartedAt after now: clock skew or a bad row) is not live either.
            || row.StartedAt > now
            || string.IsNullOrWhiteSpace(row.Reason))
            return new Validation(null, Invalid);
        if (row.Status == TenantStatus.Closed)
            return new Validation(null, TenantClosed);
        if (row.EndedAt is not null)
            return new Validation(null, Ended);
        if (row.ExpiresAt <= now)
            return new Validation(null, Expired);
        return new Validation(new Live(sessionId, row.Reason), null);
    }

    private sealed record TargetTenant(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
