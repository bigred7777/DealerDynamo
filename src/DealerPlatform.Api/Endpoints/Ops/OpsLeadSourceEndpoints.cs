using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Ops;

/// <summary>
/// <c>GET /ops/tenants/{tenantId}/lead-sources</c> (staff console Task 12): the dealer's lead sources, so an operator can choose one to add to
/// the third-party consent allowlist (<see cref="OpsThirdPartyConsentEndpoints"/>). Read-only. Same conventions as its siblings: a full
/// operator session, the platform login on its own connection with the tenant pinned in SESSION_CONTEXT, the impersonation header refused
/// (403). Live sources only (not soft-deleted), by name then id, at most <see cref="MaxItems"/>, with the <c>total</c> and <c>truncated</c>
/// when there are more. Each item is <c>{id, name, category, provider}</c>: business and vendor names, no personal data. Lead intake creates
/// the sources from the name each lead carries, so a dealer has none until its first lead. Unknown tenant: 404.
/// </summary>
public static class OpsLeadSourceEndpoints
{
    /// <summary>The most sources one answer lists; a dealer has a handful to a few dozen.</summary>
    public const int MaxItems = 500;

    public sealed record LeadSourceView(Guid Id, string Name, string Category, string? Provider);

    public sealed record LeadSourceList(IReadOnlyList<LeadSourceView> Items, int Total, bool Truncated);

    public static IEndpointRouteBuilder MapOpsLeadSourceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}/lead-sources", "Lead sources");
        group.MapGet("", ListAsync).WithName("opsListLeadSources").Produces<LeadSourceList>();
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
            return OpsSettingsEndpoints.TenantNotFound();

        // The soft-delete query filter leaves deleted sources out; RLS and the explicit tenant id keep other tenants' rows out.
        var live = db.Set<LeadSource>().AsNoTracking().Where(s => s.TenantId == tenantId);
        var total = await live.CountAsync(ct);
        var rows = await live.OrderBy(s => s.Name).ThenBy(s => s.Id).Take(MaxItems)
            .Select(s => new { s.Id, s.Name, s.Category, s.Provider }).ToListAsync(ct);
        var items = rows.Select(r => new LeadSourceView(r.Id, r.Name, r.Category.ToString(), r.Provider)).ToList();
        return TypedResults.Ok(new LeadSourceList(items, total, total > items.Count));
    }
}
