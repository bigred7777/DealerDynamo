using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;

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
            var request = http.RequestServices.GetRequiredService<RequestTenantContext>();
            UserPermissions permissions;
            if (request.IsImpersonating)
                permissions = await http.RequestServices.GetRequiredService<PermissionService>().GetForImpersonationAsync(http.RequestAborted);
            else if (request.UserId is { } userId)
                permissions = await http.RequestServices.GetRequiredService<IPermissionService>().GetAsync(userId, http.RequestAborted);
            else
                return TenantResolutionMiddleware.Denied();

            var allowed = http.Request.RouteValues.TryGetValue("rooftopId", out var raw)
                ? Guid.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture), out var rooftopId) && codes.Any(code => permissions.Has(code, rooftopId))
                : codes.Any(permissions.HasAnywhere);
            return allowed
                ? await next(context)
                : Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "You do not have permission to do this.");
        });
    }
}
