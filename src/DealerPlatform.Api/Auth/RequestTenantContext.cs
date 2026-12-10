using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Tenancy;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// Per-request (scoped) tenant, user, correlation id and caller IP. <see cref="Hosting.CorrelationMiddleware"/> sets the correlation id
/// and IP; <see cref="TenantResolutionMiddleware"/> sets the tenant and user, once, from the signed-in account's link — never from
/// anything the caller sends. Operators have no tenant, except while impersonating (<see cref="SetImpersonation"/>): then the
/// tenant is the one the operator named, <see cref="UserId"/> stays null, and the request's <c>PlatformDbContext</c> runs on the
/// platform login; with a live impersonation session (<see cref="ImpersonationSessionId"/>) marked endpoints may also write. The IP is the TCP peer unless forwarded headers are configured with known proxies.
/// </summary>
public sealed class RequestTenantContext : ITenantContext, ICorrelationContext, IRequestInfo
{
    public Guid? TenantId { get; private set; }

    public Guid? UserId { get; private set; }

    /// <summary>True when an operator is impersonating <see cref="TenantId"/> (read-only support access; no tenant user).</summary>
    public bool IsImpersonating { get; private set; }

    /// <summary>The impersonating operator's account id (lower-case "D"), or null.</summary>
    public string? OperatorSubject { get; private set; }

    /// <summary>
    /// The live impersonation session the request runs under (Plan 5 Task 6), or null (bare header: read-only). Set only by
    /// <see cref="TenantResolutionMiddleware"/> after reading the session from the database. While set, permission checks see the session
    /// set, <see cref="ImpersonationWriteGuard"/> lets writes through on marked endpoints only, and every audit row the request writes is
    /// attributed to the operator (<see cref="IRequestInfo.ImpersonationSessionId"/>).
    /// </summary>
    public Guid? ImpersonationSessionId { get; private set; }

    /// <summary>The session's reason (audited, never logged), set with <see cref="ImpersonationSessionId"/>.</summary>
    public string? ImpersonationReason { get; private set; }

    /// <summary>
    /// True once <see cref="TenantResolutionMiddleware"/> has decided the request's tenant (or that it has none) and let it through.
    /// The request's <c>PlatformDbContext</c> refuses to be resolved before then (it picks its login from this object).
    /// </summary>
    public bool TenantResolved { get; private set; }

    public Guid CorrelationId { get; internal set; }

    public string? IpAddress { get; internal set; }

    internal void MarkResolved() => TenantResolved = true;

    internal void SetTenant(Guid tenantId, Guid userId)
    {
        if (TenantId is not null)
            throw new InvalidOperationException("The request's tenant is already set.");
        TenantId = tenantId;
        UserId = userId;
    }

    /// <summary>
    /// The request runs as <paramref name="tenantId"/> for <paramref name="operatorSubject"/>; with <paramref name="sessionId"/> (and its
    /// <paramref name="reason"/>) under that impersonation session, else read-only.
    /// </summary>
    internal void SetImpersonation(Guid tenantId, string operatorSubject, Guid? sessionId, string? reason)
    {
        if (TenantId is not null)
            throw new InvalidOperationException("The request's tenant is already set.");
        ArgumentException.ThrowIfNullOrEmpty(operatorSubject);
        if (sessionId is not null && string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("An impersonation session has a reason.", nameof(reason));
        TenantId = tenantId;
        UserId = null;
        IsImpersonating = true;
        OperatorSubject = operatorSubject;
        ImpersonationSessionId = sessionId;
        ImpersonationReason = sessionId is null ? null : reason;
    }
}
