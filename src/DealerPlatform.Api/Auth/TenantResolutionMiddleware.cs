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

public static class TenantResolutionExtensions
{
    public static TBuilder SkipTenantResolution<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(SkipTenantResolutionMetadata.Instance);

    /// <summary>403 <c>tenant-access-denied</c> unless the request resolved to a tenant user (operators have none).</summary>
    public static TBuilder RequireTenant<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<RequestTenantContext>().TenantId is null
                ? TenantResolutionMiddleware.Denied()
                : await next(context));
}

/// <summary>
/// Runs after authentication. For a signed-in staff account: account id → (tenant, user) via <see cref="IdentityResolver"/>, then,
/// as that tenant, the user's status (<see cref="UserStatusCache"/>, ≤ 60 s) and the tenant's status (<see cref="ITenantSettingsCache"/>,
/// ≤ 60 s). An unknown link, a user who is not Active or a tenant that is not Active/Trial gets 403 <c>tenant-access-denied</c>.
/// Sets <see cref="RequestTenantContext"/> and opens the <c>TenantId</c>/<c>UserId</c> log scope. Operators skip this (no tenant).
/// Anonymous requests and endpoints marked <see cref="SkipTenantResolutionMetadata"/> pass through untouched.
/// </summary>
public sealed partial class TenantResolutionMiddleware(RequestDelegate next, ILogger<TenantResolutionMiddleware> logger)
{
    public async Task InvokeAsync(
        HttpContext context, RequestTenantContext request, IdentityResolver resolver, UserStatusCache users, ITenantSettingsCache tenants)
    {
        var principal = context.User;
        if (principal.Identity?.IsAuthenticated != true
            || context.GetEndpoint()?.Metadata.GetMetadata<SkipTenantResolutionMetadata>() is not null
            || principal.IsPlatformOperator())
        {
            await next(context);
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
        using (logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = route.TenantId, ["UserId"] = route.UserId }))
            await next(context);
    }

    internal static IResult Denied() =>
        Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.TenantAccessDenied, "Access to the dealership is not available for this account.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant access denied: {Reason} (tenant {TenantId})")]
    private static partial void LogDenied(ILogger logger, string reason, Guid? tenantId);
}
