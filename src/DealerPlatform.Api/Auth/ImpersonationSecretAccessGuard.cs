using DealerPlatform.Crm.Messaging.Providers;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// The API's <see cref="ISecretAccessGuard"/> (Plan 4 Task 9, spec 7.3: impersonating operators never trigger decrypts): no provider secret
/// is read while the current request is an operator's impersonation (<see cref="RequestTenantContext.IsImpersonating"/>), or carries the
/// <see cref="TenantResolutionMiddleware.ImpersonationHeader"/> at all (the check the ops endpoints use). Outside a request (hosted services)
/// reads are allowed. Webhook verification runs on anonymous requests, which never impersonate. Singleton.
/// </summary>
public sealed class ImpersonationSecretAccessGuard(IHttpContextAccessor accessor) : ISecretAccessGuard
{
    public bool MayReadSecrets
    {
        get
        {
            if (accessor.HttpContext is not { } context)
                return true;
            if (context.Request.Headers.ContainsKey(TenantResolutionMiddleware.ImpersonationHeader))
                return false;
            return context.RequestServices.GetService<RequestTenantContext>() is not { IsImpersonating: true };
        }
    }
}
