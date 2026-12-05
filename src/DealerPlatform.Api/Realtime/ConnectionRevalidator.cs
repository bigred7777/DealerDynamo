using System.Security.Claims;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Realtime;

/// <summary>
/// Keeps live hub connections honest: the cookie is only checked on the handshake, so every
/// <see cref="RealtimeOptions.RevalidationInterval"/> (default 60 s) each connection re-checks, in order:
/// <list type="number">
/// <item>its account's security stamp against the stamp claim captured at connect, through the same lookup the cookie's 60 s
/// <c>SecurityStampValidator</c> uses (<see cref="SignInManager{TUser}.ValidateSecurityStampAsync(TUser, string)"/> on the
/// account found by id; uncached). A password reset, a new authenticator, a sign-out-everywhere or a deleted account closes the
/// connection at the next tick. Lockout is not checked, as the cookie validator does not check it either;</item>
/// <item>its user's status and its tenant's status, read UNCACHED from SQL through a fresh context bound to the tenant (I4): the
/// request path's 60 s status caches would otherwise add up to a minute to the bound.</item>
/// </list>
/// Anything not valid aborts the connection; the reconnect then goes through the full handshake checks. A security-stamp change,
/// a disabled user or a suspended tenant is therefore refused within one interval. Sign-out and cookie expiry are handled by
/// SignalR itself (<c>CloseOnAuthenticationExpiration</c>, see <see cref="RealtimeSetup.MapPlatformRealtime"/>) and by the client,
/// which must stop its connection when the user signs out.
/// A connection whose principal carries no account id or stamp claim is aborted at once. A failed check (a database unreachable)
/// keeps the connection and logs the error type: an outage is not a revocation (the cookie validator lets such an error fail the
/// request rather than revoke the session, so neither path signs anyone out over an outage).
/// </summary>
public sealed partial class ConnectionRevalidator(
    Func<Guid, PlatformDbContext> contexts, IServiceScopeFactory scopes, IOptions<IdentityOptions> identity,
    IOptions<RealtimeOptions> options, TimeProvider time, ILogger<ConnectionRevalidator> logger)
{
    /// <summary>Captures the connection's account id and security stamp and starts its check loop; it ends when the connection does.</summary>
    public void Watch(HubCallerContext connection, Guid tenantId, Guid userId)
    {
        var claims = identity.Value.ClaimsIdentity;
        var accountId = connection.User?.FindFirstValue(claims.UserIdClaimType);
        var stamp = connection.User?.FindFirstValue(claims.SecurityStampClaimType);
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(stamp))
        {
            LogClosed(logger, "no account id or security stamp", tenantId, userId);
            connection.Abort();
            return;
        }
        _ = Task.Run(() => RunAsync(connection, new Subject(tenantId, userId, accountId, stamp)), CancellationToken.None);
    }

    private sealed record Subject(Guid TenantId, Guid UserId, string AccountId, string Stamp);

    private async Task RunAsync(HubCallerContext connection, Subject subject)
    {
        var ct = connection.ConnectionAborted;
        try
        {
            using var timer = new PeriodicTimer(options.Value.RevalidationInterval, time);
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (await InvalidReasonAsync(subject, ct) is not { } reason)
                    continue;
                LogClosed(logger, reason, subject.TenantId, subject.UserId);
                connection.Abort();
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // The connection ended.
        }
    }

    /// <summary>Null when the connection may stay; otherwise why it must close.</summary>
    private async Task<string?> InvalidReasonAsync(Subject subject, CancellationToken ct)
    {
        try
        {
            if (!await StampValidAsync(subject))
                return "security stamp changed or account gone";
            await using var db = contexts(subject.TenantId);
            var tenant = await db.Set<Tenant>().AsNoTracking().Where(t => t.Id == subject.TenantId).Select(t => (TenantStatus?)t.Status).SingleOrDefaultAsync(ct);
            if (tenant is null)
                return "tenant not found";
            if (tenant is not (TenantStatus.Active or TenantStatus.Trial))
                return "tenant not active";
            var user = await db.Set<User>().AsNoTracking().Where(u => u.Id == subject.UserId).Select(u => (UserStatus?)u.Status).SingleOrDefaultAsync(ct);
            return user is UserStatus.Active ? null : "user not active";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogCheckFailed(logger, e.GetType().Name, subject.TenantId, subject.UserId);
            return null;
        }
    }

    /// <summary>The cookie validator's check: the account still exists and its current stamp equals the one signed in with.</summary>
    private async Task<bool> StampValidAsync(Subject subject)
    {
        await using var scope = scopes.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
        var account = await accounts.FindByIdAsync(subject.AccountId);
        return account is not null
            && await scope.ServiceProvider.GetRequiredService<SignInManager<IdentityAccount>>().ValidateSecurityStampAsync(account, subject.Stamp);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Hub connection closed ({Reason}): user {UserId}, tenant {TenantId}")]
    private static partial void LogClosed(ILogger logger, string reason, Guid tenantId, Guid userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hub connection status check failed ({ErrorType}) for user {UserId} in tenant {TenantId}; kept open")]
    private static partial void LogCheckFailed(ILogger logger, string errorType, Guid tenantId, Guid userId);
}
