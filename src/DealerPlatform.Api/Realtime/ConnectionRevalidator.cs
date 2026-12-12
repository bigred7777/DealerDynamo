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
/// <item>for a dealership connection (<see cref="Watch"/>): its user's status and its tenant's status, read UNCACHED from SQL through a
/// fresh context bound to the tenant (I4): the request path's 60 s status caches would otherwise add up to a minute to the bound;</item>
/// <item>for a staff connection (<see cref="WatchOperator"/>, chat plan Task 5): that the same account read in step 1 is still a staff
/// account (<see cref="IdentityAccount.IsPlatformOperator"/>) with two-factor still on (the operator policy needs a full session).</item>
/// </list>
/// Anything not valid aborts the connection; the reconnect then goes through the full handshake checks. A security-stamp change,
/// a disabled user or a suspended tenant is therefore refused within one interval. Sign-out and cookie expiry are handled by
/// SignalR itself (<c>CloseOnAuthenticationExpiration</c>, see <see cref="RealtimeSetup.MapPlatformRealtime"/>) and by the client,
/// which must stop its connection when the user signs out.
/// A connection whose principal carries no account id or stamp claim is aborted at once. A failed check (a database unreachable)
/// keeps a dealership connection and logs the error type: an outage is not a revocation (the cookie validator lets such an error fail the
/// request rather than revoke the session, so neither path signs anyone out over an outage). A staff connection fails closed instead:
/// after <see cref="StaffFailureLimit"/> failed checks in a row it is closed (a completed check resets the count); the reconnect then
/// goes through the full handshake checks.
/// </summary>
public sealed partial class ConnectionRevalidator(
    Func<Guid, PlatformDbContext> contexts, IServiceScopeFactory scopes, IOptions<IdentityOptions> identity,
    IOptions<RealtimeOptions> options, TimeProvider time, ILogger<ConnectionRevalidator> logger)
{
    /// <summary>Consecutive checks of a staff connection that could not be completed before it is closed (chat plan Task 5 fix round 1).</summary>
    public const int StaffFailureLimit = 3;

    /// <summary>
    /// A dealership user's connection: captures its account id and security stamp and starts its check loop; it ends when the connection
    /// does.
    /// </summary>
    public void Watch(HubCallerContext connection, Guid tenantId, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!TryCapture(connection, out var accountId, out var stamp))
        {
            LogClosed(logger, "no account id or security stamp", tenantId, userId);
            connection.Abort();
            return;
        }
        Start(connection, new Subject(accountId, stamp, new TenantUser(tenantId, userId)));
    }

    /// <summary>
    /// A staff connection (chat plan Task 5): as <see cref="Watch"/>, for <paramref name="accountId"/>, which must be the account the
    /// connection signed in as; each check also requires the account to still be staff with two-factor on.
    /// </summary>
    public void WatchOperator(HubCallerContext connection, Guid accountId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!TryCapture(connection, out var claimed, out var stamp) || !Guid.TryParse(claimed, out var signedIn) || signedIn != accountId)
        {
            LogStaffClosed(logger, "no account id or security stamp, or another account", accountId);
            connection.Abort();
            return;
        }
        Start(connection, new Subject(claimed, stamp, null));
    }

    private bool TryCapture(HubCallerContext connection, out string accountId, out string stamp)
    {
        var claims = identity.Value.ClaimsIdentity;
        accountId = connection.User?.FindFirstValue(claims.UserIdClaimType) ?? "";
        stamp = connection.User?.FindFirstValue(claims.SecurityStampClaimType) ?? "";
        return accountId.Length > 0 && stamp.Length > 0;
    }

    private void Start(HubCallerContext connection, Subject subject) =>
        _ = Task.Run(() => RunAsync(connection, subject), CancellationToken.None);

    private sealed record TenantUser(Guid TenantId, Guid UserId);

    /// <summary>The account and stamp signed in with; <see cref="User"/> for a dealership connection, null for a staff one.</summary>
    private sealed record Subject(string AccountId, string Stamp, TenantUser? User);

    private async Task RunAsync(HubCallerContext connection, Subject subject)
    {
        var ct = connection.ConnectionAborted;
        try
        {
            using var timer = new PeriodicTimer(options.Value.RevalidationInterval, time);
            var failures = 0;
            while (await timer.WaitForNextTickAsync(ct))
            {
                var (invalid, failed) = await CheckAsync(subject, ct);
                string reason;
                if (failed)
                {
                    // A dealership connection stays over an outage; a staff connection only until the limit.
                    if (subject.User is not null || ++failures < StaffFailureLimit)
                        continue;
                    reason = $"re-check failed {StaffFailureLimit} times in a row";
                }
                else
                {
                    failures = 0;
                    if (invalid is null)
                        continue;
                    reason = invalid;
                }
                if (subject.User is { } user)
                    LogClosed(logger, reason, user.TenantId, user.UserId);
                else
                    LogStaffClosed(logger, reason, Guid.Parse(subject.AccountId));
                connection.Abort();
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // The connection ended.
        }
    }

    /// <summary>
    /// One check: <c>Invalid</c> is why the connection must close, null when it may stay; <c>Failed</c> when the check could not be
    /// completed (logged with the error type).
    /// </summary>
    private async Task<(string? Invalid, bool Failed)> CheckAsync(Subject subject, CancellationToken ct)
    {
        try
        {
            if (await AccountReasonAsync(subject) is { } accountReason)
                return (accountReason, false);
            if (subject.User is not { } member)
                return (null, false);
            await using var db = contexts(member.TenantId);
            var tenant = await db.Set<Tenant>().AsNoTracking().Where(t => t.Id == member.TenantId).Select(t => (TenantStatus?)t.Status).SingleOrDefaultAsync(ct);
            if (tenant is null)
                return ("tenant not found", false);
            if (tenant is not (TenantStatus.Active or TenantStatus.Trial))
                return ("tenant not active", false);
            var user = await db.Set<User>().AsNoTracking().Where(u => u.Id == member.UserId).Select(u => (UserStatus?)u.Status).SingleOrDefaultAsync(ct);
            return (user is UserStatus.Active ? null : "user not active", false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (subject.User is { } user)
                LogCheckFailed(logger, e.GetType().Name, user.TenantId, user.UserId);
            else
                LogStaffCheckFailed(logger, e.GetType().Name, Guid.Parse(subject.AccountId));
            return (null, true);
        }
    }

    /// <summary>
    /// The cookie validator's check, on the account found by id (one uncached read): it still exists and its current stamp equals the one
    /// signed in with; for a staff connection also still staff, with two-factor on (both read from the same account, so a change made
    /// without touching the stamp is caught too). Null when the connection may stay.
    /// </summary>
    private async Task<string?> AccountReasonAsync(Subject subject)
    {
        await using var scope = scopes.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
        var account = await accounts.FindByIdAsync(subject.AccountId);
        if (account is null)
            return subject.User is null ? "account gone" : "security stamp changed or account gone";
        if (!await scope.ServiceProvider.GetRequiredService<SignInManager<IdentityAccount>>().ValidateSecurityStampAsync(account, subject.Stamp))
            return subject.User is null ? "security stamp changed" : "security stamp changed or account gone";
        if (subject.User is null && !account.IsPlatformOperator)
            return "no longer a staff account";
        if (subject.User is null && !account.TwoFactorEnabled)
            return "two-factor off";
        return null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Hub connection closed ({Reason}): user {UserId}, tenant {TenantId}")]
    private static partial void LogClosed(ILogger logger, string reason, Guid tenantId, Guid userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hub connection status check failed ({ErrorType}) for user {UserId} in tenant {TenantId}; kept open")]
    private static partial void LogCheckFailed(ILogger logger, string errorType, Guid tenantId, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Staff hub connection closed ({Reason}): account {AccountId}")]
    private static partial void LogStaffClosed(ILogger logger, string reason, Guid accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Staff hub connection check failed ({ErrorType}) for account {AccountId}")]
    private static partial void LogStaffCheckFailed(ILogger logger, string errorType, Guid accountId);
}
