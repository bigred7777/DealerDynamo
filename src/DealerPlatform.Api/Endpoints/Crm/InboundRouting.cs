using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>A row of <c>integration.usp_ResolveInbound</c>.</summary>
public sealed record InboundRoute(Guid TenantId, Guid RooftopId, Guid InboundAddressId);

/// <summary>
/// Pre-tenant routing for public intake (Plan 3 Task 8). <see cref="ResolveAsync"/> runs <c>integration.usp_ResolveInbound</c> on
/// dp_app with no tenant in SESSION_CONTEXT (the procedure reads <c>integration.InboundRoute</c>, outside RLS); everything after
/// that runs in a context made by <see cref="ForTenant"/> for the resolved tenant only. The request's own scoped
/// <c>PlatformDbContext</c> is never used on these routes (the request is anonymous and has no tenant). Never pooled: each call
/// makes a new context with its own tenant interceptor.
/// </summary>
public sealed class InboundRouting
{
    private readonly DbContextOptions<PlatformDbContext> _options;

    public InboundRouting(ApiConnectionStrings connections) =>
        _options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connections.App).Options;

    /// <summary>The route for (<paramref name="kind"/>, <paramref name="address"/>), or null when no active address matches.</summary>
    public async Task<InboundRoute?> ResolveAsync(InboundAddressKind kind, string address, CancellationToken ct)
    {
        await using var db = new PlatformDbContext(_options, new NullTenantContext());
        var rows = await db.Database
            .SqlQuery<RouteRow>($"EXEC integration.usp_ResolveInbound @Kind={kind.ToString()}, @Address={address}")
            .ToListAsync(ct);
        return rows.Count == 1 ? new InboundRoute(rows[0].TenantId, rows[0].RooftopId, rows[0].InboundAddressId) : null;
    }

    /// <summary>
    /// Plan 4 Task 9: a new dp_app context with no tenant in SESSION_CONTEXT, for pre-tenant routing procedures only
    /// (<c>integration.usp_ResolveProviderWebhook</c>). The caller disposes it.
    /// </summary>
    public PlatformDbContext PreTenant() => new(_options, new NullTenantContext());

    /// <summary>
    /// A new context as <paramref name="tenantId"/> (dp_app, RLS applies, no user), carrying the request's correlation id (outbox)
    /// and client IP (audit). The caller disposes it.
    /// </summary>
    public PlatformDbContext ForTenant(Guid tenantId, RequestTenantContext request) =>
        new(_options, new RoutedTenant(tenantId), requestInfo: request, correlation: request);

    /// <summary>The address row's <c>Purpose</c>, read as its tenant (the procedure does not return it); null when it is gone.</summary>
    public static Task<string?> PurposeAsync(PlatformDbContext tenantDb, Guid inboundAddressId, CancellationToken ct) =>
        tenantDb.Set<InboundAddress>().AsNoTracking()
            .Where(x => x.Id == inboundAddressId && !x.IsDeleted)
            .Select(x => x.Purpose)
            .SingleOrDefaultAsync(ct);

    private sealed class RouteRow
    {
        public Guid TenantId { get; set; }
        public Guid RooftopId { get; set; }
        public Guid InboundAddressId { get; set; }
    }

    private sealed record RoutedTenant(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
