using System.Security.Claims;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Caching;
using DealerPlatform.Data.Platform;

namespace DealerPlatform.Api.Auth;

/// <summary>Endpoint metadata: the endpoint works without a tenant (sign-in, sign-out, antiforgery, health).</summary>
public sealed class SkipTenantResolutionMetadata
{
    public static readonly SkipTenantResolutionMetadata Instance = new();
}

/// <summary>
/// Endpoint metadata for public ingress (<c>/intake/*</c>, <c>/webhooks/*</c>, and the unsubscribe link <c>/u/*</c>, Task 16): anonymous, no tenant resolution,
/// no antiforgery, and any ambient sign-in cookie is ignored (the request runs as an anonymous principal). Such an endpoint finds
/// its tenant only through a routing procedure (<c>integration.usp_ResolveInbound</c>) or a signed token (<c>/u/{token}</c>), never from the caller.
/// </summary>
public sealed class PublicIngressMetadata
{
    public static readonly PublicIngressMetadata Instance = new();

    /// <summary>The path prefixes public ingress endpoints live under (and the only ones <see cref="TenantResolutionExtensions.PublicIngress"/> accepts).</summary>
    public static bool IsPublicIngressPath(PathString path) =>
        path.StartsWithSegments("/intake", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/webhooks", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/u", StringComparison.OrdinalIgnoreCase);
}

public static class TenantResolutionExtensions
{
    /// <summary>
    /// Marks a group or endpoint as public ingress (<see cref="PublicIngressMetadata"/>): <c>AllowAnonymous</c>,
    /// <see cref="SkipTenantResolution"/>, no antiforgery, ambient cookies ignored.
    /// </summary>
    public static TBuilder PublicIngress<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AllowAnonymous().SkipTenantResolution().WithMetadata(PublicIngressMetadata.Instance);

    public static TBuilder SkipTenantResolution<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(SkipTenantResolutionMetadata.Instance);

    /// <summary>
    /// 403 <c>tenant-access-denied</c> unless the request resolved to a tenant user. Operators have none, impersonating or not: an
    /// endpoint about "the signed-in user" has nobody to show them.
    /// </summary>
    public static TBuilder RequireTenant<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<RequestTenantContext>() is { TenantId: not null, UserId: not null }
                ? await next(context)
                : TenantResolutionMiddleware.Denied());
}

/// <summary>
/// Runs after authentication. For a signed-in staff account: account id → (tenant, user) via <see cref="IdentityResolver"/>, then,
/// as that tenant, the user's status (<see cref="UserStatusCache"/>, ≤ 60 s) and the tenant's status (<see cref="ITenantSettingsCache"/>,
/// ≤ 60 s). An unknown link, a user who is not Active or a tenant that is not Active/Trial gets 403 <c>tenant-access-denied</c>.
/// Sets <see cref="RequestTenantContext"/> and opens the <c>TenantId</c>/<c>UserId</c> log scope.
/// Anonymous requests and endpoints marked <see cref="SkipTenantResolutionMetadata"/> pass through untouched.
/// <para>
/// Operators (default deny): an operator gets no tenant data implicitly. Without impersonation an operator reaches only the console
/// (<c>/ops</c>), their own account endpoints (<c>/api/account</c>: sign-out, authenticator enrollment) and anonymous endpoints;
/// anything else is 403 <c>tenant-access-denied</c>. The notifications hub (<c>/hubs/*</c>) refuses operators outright. With <c>X-Impersonate-Tenant: {tenantId}</c> on any other path the request runs
/// as that tenant (see <see cref="ImpersonateAsync"/>). The header from anyone who is not an operator is 403 <c>forbidden</c>.
/// </para>
/// </summary>
public sealed partial class TenantResolutionMiddleware(RequestDelegate next, ILogger<TenantResolutionMiddleware> logger)
{
    /// <summary>The header an operator sends to make a request as a tenant (read-only support access).</summary>
    public const string ImpersonationHeader = "X-Impersonate-Tenant";

    public async Task InvokeAsync(
        HttpContext context, RequestTenantContext request, IdentityResolver resolver, UserStatusCache users, ITenantSettingsCache tenants,
        ImpersonationAudit audit)
    {
        // Public ingress (/intake, /webhooks): not cookie-authenticated. Whatever cookie the client sent, the request is anonymous,
        // carries no tenant and ignores X-Impersonate-Tenant; its endpoint resolves the tenant through the routing procedure only.
        if (context.GetEndpoint()?.Metadata.GetMetadata<PublicIngressMetadata>() is not null && PublicIngressMetadata.IsPublicIngressPath(context.Request.Path))
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity());
            request.MarkResolved();
            await next(context);
            return;
        }

        var principal = context.User;
        var impersonate = context.Request.Headers[ImpersonationHeader];
        var operatorSession = principal.Identity?.IsAuthenticated == true && principal.IsPlatformOperator();
        if (impersonate.Count > 0 && !operatorSession)
        {
            LogDenied(logger, "impersonation header from a non-operator", null);
            await Problems.WriteAsync(context, StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Impersonation is only available to platform operators.");
            return;
        }

        if (principal.Identity?.IsAuthenticated != true
            || context.GetEndpoint()?.Metadata.GetMetadata<SkipTenantResolutionMetadata>() is not null)
        {
            request.MarkResolved();
            await next(context);
            return;
        }

        if (operatorSession)
        {
            await OperatorAsync(context, request, tenants, audit, impersonate);
            return;
        }

        var ct = context.RequestAborted;
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId)
            || await resolver.ResolveAsync(accountId.ToString("D"), ct) is not { } route)
        {
            LogDenied(logger, "no account link", null);
            await Denied().ExecuteAsync(context);
            return;
        }

        if (await users.GetAsync(route.TenantId, route.UserId, ct) is not UserStatus.Active)
        {
            LogDenied(logger, "user not active", route.TenantId);
            await Denied().ExecuteAsync(context);
            return;
        }

        TenantStatus status;
        try
        {
            status = (await tenants.GetAsync(route.TenantId, ct)).Status;
        }
        catch (KeyNotFoundException)
        {
            LogDenied(logger, "tenant not found", route.TenantId);
            await Denied().ExecuteAsync(context);
            return;
        }
        if (status is not (TenantStatus.Active or TenantStatus.Trial))
        {
            LogDenied(logger, "tenant not active", route.TenantId);
            await Denied().ExecuteAsync(context);
            return;
        }

        request.SetTenant(route.TenantId, route.UserId);
        request.MarkResolved();
        using (logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = route.TenantId, ["UserId"] = route.UserId }))
            await next(context);
    }

    /// <summary>
    /// The operator's own surface: the console and their account endpoints. Everything else needs impersonation, except
    /// <c>/hubs/*</c>, which operators never reach (see <see cref="OperatorAsync"/>). Public ingress (<c>/intake</c>,
    /// <c>/webhooks</c>) never gets here: it is made anonymous before any operator handling.
    /// </summary>
    private static bool IsOperatorPath(PathString path) =>
        path.StartsWithSegments("/ops", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/api/account", StringComparison.OrdinalIgnoreCase);

    private async Task OperatorAsync(
        HttpContext context, RequestTenantContext request, ITenantSettingsCache tenants, ImpersonationAudit audit, Microsoft.Extensions.Primitives.StringValues impersonate)
    {
        // The notifications hub is for tenant users only: operators are refused there outright, impersonating or not (no
        // impersonation, so no Impersonate audit row; a browser cannot send the header on a WebSocket anyway).
        if (Realtime.RealtimeSetup.IsHubPath(context.Request.Path))
        {
            LogDenied(logger, "operator on the notifications hub", null);
            await Denied().ExecuteAsync(context);
            return;
        }

        // A restricted (MFA pending) session gets no tenant; authorization and the MFA gate refuse it what it may not reach.
        // On the operator's own surface the header is ignored (no tenant is set there).
        if (context.User.IsMfaPending() || IsOperatorPath(context.Request.Path))
        {
            request.MarkResolved();
            await next(context);
            return;
        }
        if (impersonate.Count == 0)
        {
            LogDenied(logger, "operator without impersonation", null);
            await Denied().ExecuteAsync(context);
            return;
        }
        await ImpersonateAsync(context, request, tenants, audit, impersonate);
    }

    /// <summary>
    /// Impersonation: the header must be one tenant id; an unknown tenant is 404, a tenant that is not Active/Trial is 403
    /// <c>tenant-access-denied</c>. Then the <c>Impersonate</c> audit row is written in that tenant (before anything else, so a
    /// refused or failing request is still recorded), and only GET/HEAD proceed (read-only support access; other methods are 403
    /// <c>forbidden</c>). The request then runs as the tenant with no user: its <c>PlatformDbContext</c> uses the platform login,
    /// permission checks see the fixed support set (<see cref="Authorization.PermissionService.ImpersonationPermissions"/>) at
    /// every rooftop, and endpoints about the signed-in user (<see cref="TenantResolutionExtensions.RequireTenant"/>) refuse it.
    /// </summary>
    private async Task ImpersonateAsync(
        HttpContext context, RequestTenantContext request, ITenantSettingsCache tenants, ImpersonationAudit audit, Microsoft.Extensions.Primitives.StringValues impersonate)
    {
        if (impersonate.Count != 1 || !Guid.TryParseExact(impersonate[0]?.Trim(), "D", out var tenantId) || tenantId == Guid.Empty)
        {
            await Problems.Validation($"{ImpersonationHeader} must be one tenant id.").ExecuteAsync(context);
            return;
        }
        var subject = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(subject))
        {
            await Denied().ExecuteAsync(context);
            return;
        }

        var ct = context.RequestAborted;
        TenantStatus status;
        try
        {
            status = (await tenants.GetAsync(tenantId, ct)).Status;
        }
        catch (KeyNotFoundException)
        {
            LogDenied(logger, "impersonation of an unknown tenant", tenantId);
            await Problems.WriteAsync(context, StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The tenant was not found.");
            return;
        }
        if (status is not (TenantStatus.Active or TenantStatus.Trial))
        {
            LogDenied(logger, "impersonation of a tenant that is not active", tenantId);
            await Denied().ExecuteAsync(context);
            return;
        }

        await audit.WriteAsync(tenantId, subject, context.Request.Method, context.Request.Path.Value ?? "/", request, ct);

        var method = context.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
        {
            LogDenied(logger, "impersonated write", tenantId);
            await Problems.WriteAsync(context, StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Impersonation is read-only.");
            return;
        }

        request.SetImpersonation(tenantId, subject);
        request.MarkResolved();
        LogImpersonating(logger, subject, tenantId);
        using (logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = tenantId, ["ImpersonatedBy"] = subject }))
            await next(context);
    }

    internal static IResult Denied() =>
        Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.TenantAccessDenied, "Access to the dealership is not available for this account.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "Operator {OperatorId} is impersonating tenant {TenantId}")]
    private static partial void LogImpersonating(ILogger logger, string operatorId, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant access denied: {Reason} (tenant {TenantId})")]
    private static partial void LogDenied(ILogger logger, string reason, Guid? tenantId);
}
