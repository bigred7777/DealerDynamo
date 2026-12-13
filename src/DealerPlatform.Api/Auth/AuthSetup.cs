using DealerPlatform.Api.Hosting;
using DealerPlatform.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Identity;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// Sign-in for the staff SPA (same site as the API): ASP.NET Core Identity with cookies, mandatory TOTP, antiforgery on every state
/// change, 401/403 problem details instead of redirects.
/// </summary>
public static class AuthSetup
{
    public const string ApplicationCookieName = "__Host-dp";
    public const string TwoFactorCookieName = "__Host-dp-2fa";
    public const string AntiforgeryCookieName = "__Host-dp-af";
    public const string AntiforgeryHeaderName = "X-CSRF-TOKEN";

    /// <summary>Policy for the authenticator enrollment endpoints: any signed-in account, restricted (MFA pending) or not.</summary>
    public const string EnrollmentPolicy = "MfaEnrollment";

    /// <summary>Policy for the operator console (<c>/ops</c>): a full (MFA done) session of a platform operator account.</summary>
    public const string OperatorPolicy = "PlatformOperator";

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);
    public static readonly TimeSpan TwoFactorStepLifetime = TimeSpan.FromMinutes(5);

    public static IServiceCollection AddPlatformAuth(this IServiceCollection services, IConfiguration configuration)
    {
        // Account store (dp_identity), Identity core, token providers, Data Protection key ring (shared, KEK-wrapped), stamp revalidation every 60 s.
        services.AddAccountStore(ApiConnectionStrings.From(configuration).Identity)
            .AddSignInManager()
            .AddClaimsPrincipalFactory<PlatformClaimsPrincipalFactory>()
            .AddTokenProvider<ReplayProtectedAuthenticatorTokenProvider>(TokenOptions.DefaultAuthenticatorProvider);

        services.AddAuthentication(o =>
            {
                o.DefaultScheme = IdentityConstants.ApplicationScheme;
                o.DefaultSignInScheme = IdentityConstants.ApplicationScheme;
            })
            .AddIdentityCookies(cookies =>
            {
                cookies.ApplicationCookie!.Configure<TimeProvider>((o, time) =>
                {
                    Harden(o, ApplicationCookieName, time);
                    o.ExpireTimeSpan = SessionLifetime;
                    o.SlidingExpiration = true;
                });
                cookies.TwoFactorUserIdCookie!.Configure<TimeProvider>((o, time) =>
                {
                    Harden(o, TwoFactorCookieName, time);
                    o.ExpireTimeSpan = TwoFactorStepLifetime;
                    o.SlidingExpiration = false;
                });
                // Not used by this API (no external logins, "remember this machine" is never issued); hardened all the same.
                cookies.ExternalCookie!.Configure<TimeProvider>((o, time) => Harden(o, "__Host-dp-ext", time));
                cookies.TwoFactorRememberMeCookie!.Configure<TimeProvider>((o, time) => Harden(o, "__Host-dp-rm", time));
            });
        services.AddOptions<SecurityStampValidatorOptions>().Configure<TimeProvider>((o, time) => o.TimeProvider = time);

        services.AddAuthorizationBuilder()
            // Everything not marked otherwise needs a signed-in account that passed MFA.
            .SetFallbackPolicy(FullSession())
            .SetDefaultPolicy(FullSession())
            .AddPolicy(EnrollmentPolicy, p => p.RequireAuthenticatedUser())
            .AddPolicy(OperatorPolicy, p => p
                .RequireAuthenticatedUser()
                .RequireClaim(PlatformClaims.Mfa, PlatformClaims.MfaDone)
                .RequireClaim(PlatformClaims.Operator, "true"));
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, ProblemAuthorizationResultHandler>();

        services.AddAntiforgery(o =>
        {
            o.HeaderName = AntiforgeryHeaderName;
            o.Cookie.Name = AntiforgeryCookieName;
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.Path = "/";
        });

        services.AddOptions<AccountRateLimitOptions>().Bind(configuration.GetSection(AccountRateLimitOptions.SectionName));
        services.AddSingleton<AccountRateLimiter>();
        services.AddOptions<AccountLinkOptions>().Bind(configuration.GetSection(AccountLinkOptions.SectionName));
        services.AddSingleton<IdentityResolver>();
        services.AddSingleton<UserStatusCache>();
        return services;
    }

    private static AuthorizationPolicy FullSession() => new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireClaim(PlatformClaims.Mfa, PlatformClaims.MfaDone)
        .Build();

    /// <summary><c>__Host-</c> cookie: Secure, Path=/, no Domain; HttpOnly; SameSite=Strict; problem details instead of redirects.</summary>
    private static void Harden(CookieAuthenticationOptions o, string name, TimeProvider time)
    {
        o.Cookie.Name = name;
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.Cookie.Path = "/";
        o.Cookie.Domain = null;
        o.TimeProvider = time;
        o.Events.OnRedirectToLogin = c => Problems.WriteAsync(c.HttpContext, StatusCodes.Status401Unauthorized, ProblemTypes.Unauthenticated, "Sign-in required.");
        o.Events.OnRedirectToAccessDenied = c => Problems.WriteAsync(c.HttpContext, StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Access denied.");
        o.Events.OnRedirectToLogout = c =>
        {
            c.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToReturnUrl = c =>
        {
            c.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        };
    }

    /// <summary>
    /// Middleware order: authentication → tenant resolution → authorization → MFA enrollment gate → antiforgery. Nothing ahead of
    /// this may resolve the request's <c>PlatformDbContext</c>: it picks its login (dp_app or dp_platform) from the tenant
    /// resolution's outcome, and throws if resolved before <see cref="TenantResolutionMiddleware"/> ran.
    /// </summary>
    public static WebApplication UsePlatformAuth(this WebApplication app)
    {
        app.UseAuthentication();
        app.UseMiddleware<TenantResolutionMiddleware>();
        app.UseAuthorization();
        app.UseMiddleware<MfaEnrollmentGateMiddleware>();
        app.UseMiddleware<AntiforgeryValidationMiddleware>();
        return app;
    }
}

/// <summary>A restricted (MFA pending) session that fails authorization gets 403 <c>mfa-enrollment-required</c>; the rest is default.</summary>
public sealed class ProblemAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden && context.User.IsMfaPending())
            return WriteEnrollmentRequiredAsync(context);
        return _default.HandleAsync(next, context, policy, authorizeResult);
    }

    internal static Task WriteEnrollmentRequiredAsync(HttpContext context) =>
        Problems.WriteAsync(context, StatusCodes.Status403Forbidden, ProblemTypes.MfaEnrollmentRequired,
            "Enroll an authenticator app to continue.", "This account must set up an authenticator app before it can be used.");
}

/// <summary>Endpoint metadata: reachable by a restricted (MFA pending) session. Only the authenticator enrollment endpoints carry it.</summary>
public sealed class AllowMfaPendingMetadata
{
    public static readonly AllowMfaPendingMetadata Instance = new();
}

/// <summary>
/// Defence in depth for the restricted state, independent of authorization policies: a session with MFA pending reaches only
/// anonymous endpoints (sign-in, sign-out, antiforgery, health) and endpoints marked <see cref="AllowMfaPendingMetadata"/>. An
/// endpoint that later names its own policy and forgets the MFA requirement still cannot be reached before enrollment.
/// </summary>
public sealed class MfaEnrollmentGateMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        return endpoint is not null
            && context.User.IsMfaPending()
            && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
            && endpoint.Metadata.GetMetadata<AllowMfaPendingMetadata>() is null
            ? ProblemAuthorizationResultHandler.WriteEnrollmentRequiredAsync(context)
            : next(context);
    }
}

/// <summary>
/// Every state-changing request (anything but GET/HEAD/OPTIONS/TRACE) must carry a valid antiforgery token in <c>X-CSRF-TOKEN</c>,
/// bound to the current user (sign-in included: login CSRF), except public ingress endpoints (<see cref="PublicIngressMetadata"/>).
/// Tokens come from <c>GET /api/account/antiforgery</c>. One exception: the WebSocket handshake of the two hubs over HTTP/2, which is an
/// extended CONNECT (RFC 8441) instead of the HTTP/1.1 GET upgrade (see <see cref="IsHubWebSocketHandshake"/>). Runs after
/// authorization (a token is bound to the authenticated user), so an unauthenticated call to a protected endpoint answers 401 first;
/// either way the endpoint does not run.
/// </summary>
public sealed class AntiforgeryValidationMiddleware(RequestDelegate next, IAntiforgery antiforgery)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var method = context.Request.Method;
        // Public ingress (/intake, /webhooks) is not cookie-authenticated (the tenant resolution made it anonymous), so there is no
        // session to forge a request for; providers authenticate with a token or a signature instead.
        var publicIngress = context.GetEndpoint()?.Metadata.GetMetadata<PublicIngressMetadata>() is not null
            && PublicIngressMetadata.IsPublicIngressPath(context.Request.Path);
        if (!publicIngress && !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method) && !HttpMethods.IsTrace(method)
            && !IsHubWebSocketHandshake(context))
        {
            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                await Problems.WriteAsync(context, StatusCodes.Status400BadRequest, ProblemTypes.AntiforgeryInvalid,
                    "The antiforgery token is missing or invalid.", $"Fetch a token from GET /api/account/antiforgery and send it in the {AuthSetup.AntiforgeryHeaderName} header.");
                return;
            }
        }
        await next(context);
    }

    /// <summary>
    /// An HTTP/2 WebSocket handshake to one of the two hubs: an extended CONNECT whose protocol is <c>websocket</c>
    /// (<see cref="WebSocketManager.IsWebSocketRequest"/>, set by <c>UseWebSockets</c>, which runs earlier) on exactly the connection
    /// endpoint of <see cref="Realtime.NotificationsHub"/> or <see cref="Realtime.StaffHub"/> (<see cref="Realtime.RealtimeSetup.IsHubWebSocketEndpoint"/>).
    /// A WebSocket handshake carries no antiforgery token by design, over HTTP/1.1 (a GET, never checked here) as over HTTP/2: its
    /// protection against cross-site use is <see cref="Realtime.HubOriginMiddleware"/>, which refuses any origin but the app's own on every
    /// <c>/hubs</c> path, whatever the method, before authentication. Every other CONNECT (another path, a hub's negotiate route, a
    /// protocol other than WebSocket) is still checked, and refused, as before.
    /// </summary>
    private static bool IsHubWebSocketHandshake(HttpContext context) =>
        HttpMethods.IsConnect(context.Request.Method) && context.WebSockets.IsWebSocketRequest && Realtime.RealtimeSetup.IsHubWebSocketEndpoint(context);
}
