using DealerPlatform.Api.Auth;
using DealerPlatform.Caching;
using DealerPlatform.Data.Platform;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Realtime;

/// <summary>
/// Keeps live hub connections honest: the cookie is only checked on the handshake, so every
/// <see cref="RealtimeOptions.RevalidationInterval"/> each connection re-reads its user's and tenant's status (through
/// <see cref="UserStatusCache"/> and <see cref="ITenantSettingsCache"/>, each at most 60 s stale) and is aborted when the user is no
/// longer Active or the tenant no longer Active/Trial. Worst case a suspended tenant's connection lives interval + 60 s (less when
/// the console invalidated the settings cache). A failed check (database unreachable) keeps the connection and is logged: an outage
/// is not a revocation. Not covered: a password reset or sign-out elsewhere (security stamp) does not close a live connection; the
/// next reconnect re-authenticates.
/// </summary>
public sealed partial class ConnectionRevalidator(
    UserStatusCache users, ITenantSettingsCache tenants, IOptions<RealtimeOptions> options, TimeProvider time, ILogger<ConnectionRevalidator> logger)
{
    /// <summary>Starts the connection's check loop; it ends when the connection does.</summary>
    public void Watch(HubCallerContext connection, Guid tenantId, Guid userId) =>
        _ = Task.Run(() => RunAsync(connection, tenantId, userId), CancellationToken.None);

    private async Task RunAsync(HubCallerContext connection, Guid tenantId, Guid userId)
    {
        var ct = connection.ConnectionAborted;
        try
        {
            using var timer = new PeriodicTimer(options.Value.RevalidationInterval, time);
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (await IsActiveAsync(tenantId, userId, ct))
                    continue;
                LogClosed(logger, tenantId, userId);
                connection.Abort();
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // The connection ended.
        }
    }

    private async Task<bool> IsActiveAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        try
        {
            return await users.GetAsync(tenantId, userId, ct) is UserStatus.Active
                && (await tenants.GetAsync(tenantId, ct)).Status is TenantStatus.Active or TenantStatus.Trial;
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogCheckFailed(logger, e.GetType().Name, tenantId, userId);
            return true;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Hub connection closed: user {UserId} or tenant {TenantId} is no longer active")]
    private static partial void LogClosed(ILogger logger, Guid tenantId, Guid userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hub connection status check failed ({ErrorType}) for user {UserId} in tenant {TenantId}; kept open")]
    private static partial void LogCheckFailed(ILogger logger, string errorType, Guid tenantId, Guid userId);
}
