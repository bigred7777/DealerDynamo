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
/// anything else is 403 <c>tenant-access-denied</c>. On <c>/hubs/*</c> an operator reaches exactly the staff hub (<c>/hubs/staff</c> and its
/// negotiate route) and only without <c>X-Impersonate-Tenant</c>; every other hub path, the notifications hub included, refuses operators outright
/// (chat plan Task 5). A signed-in non-operator on any path of the staff hub's segment is 403 <c>forbidden</c>, before anything about their
/// dealership is read. With <c>X-Impersonate-Tenant: {tenantId}</c> on any other path the request runs
/// as that tenant (see <see cref="ImpersonateAsync"/>). The header from anyone who is not an operator is 403 <c>forbidden</c>, and so is
/// <see cref="ImpersonationSessions.SessionHeader"/> without it (Plan 5 Task 6), from anyone.
/// </para>
/// </summary>
public sealed partial class TenantResolutionMiddleware(RequestDelegate next, ILogger<TenantResolutionMiddleware> logger)
{
    /// <summary>
    /// The header an operator sends to make a request as a tenant (read-only support access; writes on marked endpoints only with a live
    /// impersonation session, <see cref="ImpersonationSessions.SessionHeader"/>).
    /// </summary>
    public const string ImpersonationHeader = "X-Impersonate-Tenant";

    public async Task InvokeAsync(
        HttpContext context, RequestTenantContext request, IdentityResolver resolver, UserStatusCache users, ITenantSettingsCache tenants,
        ImpersonationAudit audit, ImpersonationSessions sessions)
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
        // Plan 5 Task 6: a session header means nothing without the impersonation header; refused from anyone, on any path.
        if (impersonate.Count == 0 && context.Request.Headers.ContainsKey(ImpersonationSessions.SessionHeader))
        {
            LogDenied(logger, "impersonation session header without the impersonation header", null);
            await Problems.WriteAsync(context, StatusCodes.Status403Forbidden, ProblemTypes.Forbidden,
                $"{ImpersonationSessions.SessionHeader} is only valid with {ImpersonationHeader}.");
            return;
        }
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
            await OperatorAsync(context, request, tenants, audit, sessions, impersonate);
            return;
        }

        // Chat plan Task 5: the staff hub is for staff only. Refused here, before the account's dealership is resolved; the hub's operator
        // policy would refuse it too, with the same answer.
        if (Realtime.RealtimeSetup.IsStaffHubPath(context.Request.Path))
        {
            LogDenied(logger, "non-operator on the staff hub", null);
            await Problems.WriteAsync(context, StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "The staff hub is for DealerDynamo staff only.");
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
    /// <c>/hubs/*</c>, where operators reach the staff hub only and never impersonate (see <see cref="OperatorAsync"/>). Public ingress (<c>/intake</c>,
    /// <c>/webhooks</c>) never gets here: it is made anonymous before any operator handling.
    /// </summary>
    private static bool IsOperatorPath(PathString path) =>
        path.StartsWithSegments("/ops", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/api/account", StringComparison.OrdinalIgnoreCase);

    private async Task OperatorAsync(
        HttpContext context, RequestTenantContext request, ITenantSettingsCache tenants, ImpersonationAudit audit, ImpersonationSessions sessions,
        Microsoft.Extensions.Primitives.StringValues impersonate)
    {
        // Hubs: an operator reaches exactly the staff hub (its connection and negotiate routes), without the impersonation header, as
        // nobody's tenant (an MFA-pending session goes on to be refused by the hub's operator policy and the MFA gate). Every other hub
        // path, the tenant users' notifications hub included, refuses operators outright, impersonating or not. Either way this returns
        // before ImpersonateAsync: no hub request ever impersonates or writes an Impersonate audit row.
        if (Realtime.RealtimeSetup.IsHubPath(context.Request.Path))
        {
            if (impersonate.Count == 0 && Realtime.RealtimeSetup.IsStaffHubEndpoint(context.Request.Path))
            {
                request.MarkResolved();
                await next(context);
                return;
            }
            LogDenied(logger, "operator on a hub other than the staff hub, or impersonating", null);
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
        await ImpersonateAsync(context, request, tenants, audit, sessions, impersonate);
    }

    /// <summary>
    /// Impersonation: the header must be one tenant id; an unknown tenant is 404. A Trial, Active or Suspended tenant may be impersonated;
    /// a Closed one read-only (GET/HEAD) only; any other status is 403 <c>tenant-access-denied</c>. Then the <c>Impersonate</c> audit row
    /// is written in that tenant (before anything else, so a refused or failing request is still recorded). Then:
    /// <list type="bullet">
    /// <item>GET/HEAD without <see cref="ImpersonationSessions.SessionHeader"/>: proceeds read-only (bare impersonation, as before Task 6).</item>
    /// <item>GET/HEAD with it: the session must be valid (<see cref="ImpersonationSessions.ValidateAsync"/>), else 403 <c>forbidden</c> with a
    /// <c>reasonCode</c> (<c>impersonation-expired</c>, <c>impersonation-ended</c>, <c>tenant-closed</c> for the caller's own session, else
    /// <c>impersonation-invalid</c>); the request is then marked with it.</item>
    /// <item>Any other method: 403 <c>forbidden</c> (reason code <c>tenant-closed</c> for a Closed tenant; a session check's code as above) unless the tenant is not Closed, the matched endpoint carries
    /// <see cref="ImpersonatedWriteMetadata"/> (this middleware runs after <c>UseRouting</c>, so the endpoint is the one that will run)
    /// and the session is valid, read from the database on this request. <see cref="ImpersonationWriteGuard"/> re-checks the session
    /// and the marker on every write.</item>
    /// </list>
    /// The request then runs as the tenant with no user: its <c>PlatformDbContext</c> uses the platform login, permission checks see the
    /// support set at every rooftop (<see cref="Authorization.PermissionService.GetForImpersonationAsync"/>; with a session also
    /// <see cref="Authorization.PermissionService.ImpersonationWritePermissions"/>), and endpoints about the signed-in user
    /// (<see cref="TenantResolutionExtensions.RequireTenant"/>) refuse it. The session's reason is never logged.
    /// </summary>
    private async Task ImpersonateAsync(
        HttpContext context, RequestTenantContext request, ITenantSettingsCache tenants, ImpersonationAudit audit, ImpersonationSessions sessions,
        Microsoft.Extensions.Primitives.StringValues impersonate)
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
        if (status is not (TenantStatus.Trial or TenantStatus.Active or TenantStatus.Suspended or TenantStatus.Closed))
        {
            LogDenied(logger, "impersonation of a tenant in an unknown status", tenantId);
            await Denied().ExecuteAsync(context);
            return;
        }

        await audit.WriteAsync(tenantId, subject, context.Request.Method, context.Request.Path.Value ?? "/", request, ct);

        var method = context.Request.Method;
        var read = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        var sessionHeader = context.Request.Headers[ImpersonationSessions.SessionHeader];
        ImpersonationSessions.Live? session = null;
        if (!read)
        {
            if (status == TenantStatus.Closed)
            {
                LogDenied(logger, "impersonated write to a closed tenant", tenantId);
                // Plan 7 Task 1: the same reason code a session check gives for a Closed dealer, so a client sees one signal for "session over".
                await Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "A closed dealership can only be viewed.", null,
                    ReasonCode(ImpersonationSessions.TenantClosed)).ExecuteAsync(context);
                return;
            }
            if (context.GetEndpoint()?.Metadata.GetMetadata<ImpersonatedWriteMetadata>() is null)
            {
                LogDenied(logger, "impersonated write to an endpoint not marked for it", tenantId);
                await Problems.WriteAsync(context, StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Impersonation is read-only.");
                return;
            }
            if (sessionHeader.Count == 0)
            {
                LogDenied(logger, "impersonated write without a session", tenantId);
                await Problems.WriteAsync(context, StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Impersonation is read-only.",
                    $"Start an impersonation session and send its id in {ImpersonationSessions.SessionHeader}.");
                return;
            }
        }
        if (sessionHeader.Count > 0)
        {
            var validation = await sessions.ValidateAsync(tenantId, subject, sessionHeader, ct);
            session = validation.Session;
            if (session is null)
            {
                LogDenied(logger, "impersonation session not valid", tenantId);
                // Plan 7 Task 1: reasonCode says why (impersonation-expired, impersonation-ended, tenant-closed) only for the caller's own session
                // of this dealer; anything else is impersonation-invalid (ImpersonationSessions.ValidateAsync). Status, type, title and detail as before.
                await Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "The impersonation session is not valid.",
                    "It may have expired or ended, or belong to another operator or dealership. Start or renew a session.",
                    ReasonCode(validation.RefusalCode ?? ImpersonationSessions.Invalid)).ExecuteAsync(context);
                return;
            }
        }

        request.SetImpersonation(tenantId, subject, session?.SessionId, session?.Reason);
        request.MarkResolved();
        LogImpersonating(logger, subject, tenantId, session?.SessionId);
        using (logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = tenantId, ["ImpersonatedBy"] = subject }))
            await next(context);
    }

    private static Dictionary<string, object?> ReasonCode(string code) => new() { ["reasonCode"] = code };

    internal static IResult Denied() =>
        Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.TenantAccessDenied, "Access to the dealership is not available for this account.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "Operator {OperatorId} is impersonating tenant {TenantId} (session {ImpersonationSessionId})")]
    private static partial void LogImpersonating(ILogger logger, string operatorId, Guid tenantId, Guid? impersonationSessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant access denied: {Reason} (tenant {TenantId})")]
    private static partial void LogDenied(ILogger logger, string reason, Guid? tenantId);
}
