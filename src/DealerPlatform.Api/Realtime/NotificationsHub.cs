using DealerPlatform.Api.Auth;
using Microsoft.AspNetCore.SignalR;

namespace DealerPlatform.Api.Realtime;

/// <summary>
/// Real-time notifications for signed-in tenant users, at <c>/hubs/notifications</c> (WebSockets only). Clients call nothing; the
/// server sends <c>notify(type, payload)</c> to the tenant group and <c>assigned(type, payload)</c> to the assignee's user group
/// (the Workers process sends through the Redis backplane).
/// <para>
/// Who may connect (all checked on the HTTP handshake, before SignalR runs): an allowed <c>Origin</c>
/// (<see cref="HubOriginMiddleware"/>); a full (MFA-done) session (the default policy and the MFA gate); a tenant user whose user
/// and tenant are active (<see cref="TenantResolutionMiddleware"/>, which also refuses every operator here, impersonating or not).
/// <see cref="OnConnectedAsync"/> re-checks that the request resolved to a tenant user and aborts otherwise.
/// </para>
/// <para>
/// On connect the connection joins <c>t:{tenantId}</c> and <c>u:{userId}</c>. A live connection is re-validated every
/// <see cref="RealtimeOptions.RevalidationInterval"/> (<see cref="ConnectionRevalidator"/>): a changed security stamp (password
/// reset), a disabled user or a suspended tenant is disconnected at the next check, and the reconnect is refused. The connection
/// also closes when the sign-in cookie it was opened with expires (<c>CloseOnAuthenticationExpiration</c>).
/// </para>
/// <para>
/// Client contract: signing out does not reach an open WebSocket (the cookie is only read on the handshake), so the client MUST
/// call <c>connection.stop()</c> when the user signs out, before or right after <c>POST /api/account/logout</c>; otherwise the
/// connection lives on until the next re-validation finds nothing wrong with the account and only the cookie expiry ends it.
/// After a close, reconnect with the current cookie (a refused handshake means: sign in again).
/// </para>
/// </summary>
public sealed partial class NotificationsHub(ConnectionRevalidator revalidator, ILogger<NotificationsHub> logger) : Hub
{
    /// <summary>The client method the server invokes: <c>notify(type, payload)</c>.</summary>
    public const string NotifyMethod = "notify";

    /// <summary>The client method for the assignee's personal copy: <c>assigned(type, payload)</c>, sent to <c>u:{userId}</c> (ruling R15).</summary>
    public const string AssignedMethod = "assigned";

    public static string TenantGroup(Guid tenantId) => $"t:{tenantId:D}";

    public static string UserGroup(Guid userId) => $"u:{userId:D}";

    public override async Task OnConnectedAsync()
    {
        // The handshake's request scope (WebSockets keep it alive for the connection), not the hub's own per-invocation scope.
        var request = Context.GetHttpContext()?.RequestServices.GetService<RequestTenantContext>();
        if (request is not { TenantId: { } tenantId, UserId: { } userId, IsImpersonating: false })
        {
            LogRefused(logger);
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, TenantGroup(tenantId), Context.ConnectionAborted);
        await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId), Context.ConnectionAborted);
        revalidator.Watch(Context, tenantId, userId);
        await base.OnConnectedAsync();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hub connection without a tenant user aborted")]
    private static partial void LogRefused(ILogger logger);
}
