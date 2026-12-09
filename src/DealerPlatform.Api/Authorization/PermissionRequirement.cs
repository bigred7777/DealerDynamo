using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Authorization;

public static class PermissionRequirementExtensions
{
    /// <summary>
    /// 403 unless the signed-in tenant user holds <paramref name="code"/> at the request's rooftop (route value <c>rooftopId</c>; with
    /// none, at any rooftop). An endpoint filter, not a policy: the fallback policy (authenticated, MFA done) and the MFA gate still
    /// run first. No resolved tenant user (an operator) is refused like <see cref="TenantResolutionExtensions.RequireTenant"/>, except
    /// an impersonating operator, who holds <see cref="PermissionService.ImpersonationPermissions"/> at every rooftop of the tenant.
    /// A rooftop the user has no role at, a rooftop that does not exist and one of another tenant are all the same 403.
    /// WARNING: when the rooftop is not a route value, the filter only checks "the permission at any rooftop". The handler must still
    /// check the rooftop it acts on, or scope its queries with <c>WhereAllowedRooftop</c>.
    /// </summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string code) where TBuilder : IEndpointConventionBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return builder.RequireAnyPermission(code);
    }

    /// <summary>
    /// Like <see cref="RequirePermission{TBuilder}"/> but passes when the user holds ANY of <paramref name="codes"/> (at the route's
    /// rooftop, or at any rooftop when there is none). For an endpoint whose needed permission depends on the body (for example
    /// <c>POST /api/activities</c>: <c>lead.write</c> when linked to a lead, else <c>customer.write</c>); the handler must then
    /// check the exact permission it needs, with <see cref="IRooftopScope"/>.
    /// </summary>
    public static TBuilder RequireAnyPermission<TBuilder>(this TBuilder builder, params string[] codes) where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(codes);
        if (codes.Length == 0 || codes.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("At least one permission code is required.", nameof(codes));
        return builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (await LoadAsync(http) is not { } permissions)
                return TenantResolutionMiddleware.Denied();

            var allowed = http.Request.RouteValues.TryGetValue("rooftopId", out var raw)
                ? Guid.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture), out var rooftopId) && codes.Any(code => permissions.Has(code, rooftopId))
                : codes.Any(permissions.HasAnywhere);
            return allowed
                ? await next(context)
                : Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "You do not have permission to do this.");
        });
    }

    /// <summary>
    /// Plan 5 Task 10: 403 unless the caller holds <paramref name="code"/> at EVERY rooftop of the request's tenant (a tenant with no rooftop:
    /// 403). For tenant-wide administration (<c>/api/admin</c>, <c>tenant.admin</c>), where holding the code at some rooftops is not enough.
    /// Resolved like <see cref="RequirePermission{TBuilder}"/>: no resolved tenant user (an operator) is refused, except an impersonating
    /// operator, who holds <see cref="PermissionService.ImpersonationPermissions"/> at every rooftop (with an impersonation session, also
    /// <see cref="PermissionService.ImpersonationWritePermissions"/>, so <c>tenant.admin</c> passes only with a session). The tenant's rooftops
    /// are read on the request's context (RLS: its tenant only). Also loads the request's permissions for <see cref="IRooftopScope"/>.
    /// </summary>
    public static TBuilder RequireTenantWidePermission<TBuilder>(this TBuilder builder, string code) where TBuilder : IEndpointConventionBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (await LoadAsync(http) is not { } permissions)
                return TenantResolutionMiddleware.Denied();
            var db = http.RequestServices.GetRequiredService<PlatformDbContext>();
            return await HoldsEverywhereAsync(db, permissions, code, http.RequestAborted)
                ? await next(context)
                : Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "You do not have permission to do this.",
                    "This needs the permission at every rooftop of the dealership.");
        });
    }

    /// <summary>
    /// Whether <paramref name="permissions"/> hold <paramref name="code"/> at every rooftop of the context's tenant (RLS: its rooftops only);
    /// false for a tenant with no rooftop.
    /// </summary>
    public static async Task<bool> HoldsEverywhereAsync(PlatformDbContext db, UserPermissions permissions, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(permissions);
        var rooftops = await db.Set<Rooftop>().AsNoTracking().Select(r => r.Id).ToListAsync(ct);
        return rooftops.Count > 0 && rooftops.All(id => permissions.Has(code, id));
    }

    /// <summary>The request's permissions (an impersonating operator's or the signed-in user's), or null when there is neither.</summary>
    private static async Task<UserPermissions?> LoadAsync(HttpContext http)
    {
        var request = http.RequestServices.GetRequiredService<RequestTenantContext>();
        if (request.IsImpersonating)
            return await http.RequestServices.GetRequiredService<PermissionService>().GetForImpersonationAsync(http.RequestAborted);
        if (request.UserId is { } userId)
            return await http.RequestServices.GetRequiredService<IPermissionService>().GetAsync(userId, http.RequestAborted);
        return null;
    }
}
