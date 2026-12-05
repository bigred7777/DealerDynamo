using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Tenancy;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// Per-request (scoped) tenant, user, correlation id and caller IP. <see cref="Hosting.CorrelationMiddleware"/> sets the correlation id
/// and IP; <see cref="TenantResolutionMiddleware"/> sets the tenant and user, once, from the signed-in account's link — never from
/// anything the caller sends. Operators have no tenant (Task 14 adds impersonation). The IP is the TCP peer unless forwarded
/// headers are configured with known proxies.
/// </summary>
public sealed class RequestTenantContext : ITenantContext, ICorrelationContext, IRequestInfo
{
    public Guid? TenantId { get; private set; }

    public Guid? UserId { get; private set; }

    public Guid CorrelationId { get; internal set; }

    public string? IpAddress { get; internal set; }

    internal void SetTenant(Guid tenantId, Guid userId)
    {
        if (TenantId is not null)
            throw new InvalidOperationException("The request's tenant is already set.");
        TenantId = tenantId;
        UserId = userId;
    }
}
