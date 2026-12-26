using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Chat;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Realtime;

/// <summary>
/// Real-time notifications for signed-in tenant users, at <c>/hubs/notifications</c> (WebSockets only). Clients call nothing; the
/// server sends <c>notify(type, payload)</c> to the tenant group and <c>assigned(type, payload)</c> to the user group of the person the
/// event is for, and <c>handedOver(type, payload)</c> to that of a visit's earlier salesperson (the Workers process sends through the Redis
/// backplane), and the API sends <c>chat(type, payload)</c> (chat plan Task 5,
/// <see cref="ChatNudges"/>): <c>message</c> <c>{ threadId, seq }</c> to the two members' user groups or to the support group,
/// <c>presence</c> <c>{ userId }</c> to the tenant group. Identifiers only.
/// <para>
/// Who may connect (all checked on the HTTP handshake, before SignalR runs): an allowed <c>Origin</c>
/// (<see cref="HubOriginMiddleware"/>); a full (MFA-done) session (the default policy and the MFA gate); a tenant user whose user
/// and tenant are active (<see cref="TenantResolutionMiddleware"/>, which also refuses every operator here, impersonating or not).
/// <see cref="OnConnectedAsync"/> re-checks that the request resolved to a tenant user and aborts otherwise.
/// </para>
/// <para>
/// On connect the connection joins <c>t:{tenantId}</c> and <c>u:{userId}</c>, and <see cref="SupportGroup"/> when the user holds
/// <c>chat.support</c> at connect (read once; a later change takes effect on the next connect, and the endpoints check the permission on
/// every read, so a stale membership costs identifiers only). A live connection is re-validated every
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
public sealed partial class NotificationsHub(
    ConnectionRevalidator revalidator, IOptions<RealtimeOptions> options, TimeProvider time, ILogger<NotificationsHub> logger) : Hub
{
    /// <summary>The client method for chat nudges: <c>chat(type, payload)</c>.</summary>
    public const string ChatMethod = "chat";

    /// <summary>The client method the server invokes: <c>notify(type, payload)</c>.</summary>
    public const string NotifyMethod = "notify";

    /// <summary>The client method for the personal copy to the person an event is for (a lead's assignee, the salesperson of a visit that was started, called for or handed to them): <c>assigned(type, payload)</c>, sent to <c>u:{userId}</c> (ruling R15).</summary>
    public const string AssignedMethod = "assigned";

    /// <summary>
    /// The client method that tells the earlier salesperson of a showroom visit that it was handed over: <c>handedOver(type, payload)</c>, sent to
    /// <c>u:{userId}</c>; the payload is <c>{ visitId, rooftopId, toUserId }</c>.
    /// </summary>
    public const string HandedOverMethod = "handedOver";

    public static string TenantGroup(Guid tenantId) => $"t:{tenantId:D}";

    public static string UserGroup(Guid userId) => $"u:{userId:D}";

    /// <summary>The dealership's users who held <c>chat.support</c> when they connected: they hear the support conversation's nudges.</summary>
    public static string SupportGroup(Guid tenantId) => $"t:{tenantId:D}:support";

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
        if (await HoldsSupportAsync(Context.GetHttpContext()!.RequestServices, tenantId, userId))
            await Groups.AddToGroupAsync(Context.ConnectionId, SupportGroup(tenantId), Context.ConnectionAborted);
        revalidator.Watch(Context, tenantId, userId);
        await base.OnConnectedAsync();
    }

    /// <summary>
    /// Whether the user holds <c>chat.support</c> (anywhere, the endpoints' rule), read through the handshake request's
    /// <see cref="IPermissionService"/> (Redis cached, else SQL) within <see cref="RealtimeOptions.PermissionReadTimeout"/> (5 s). Any
    /// failure, a timeout included,
    /// answers false: the connection goes on without the support group (logged with the tenant and the error type only).
    /// </summary>
    private async Task<bool> HoldsSupportAsync(IServiceProvider requestServices, Guid tenantId, Guid userId)
    {
        try
        {
            var bound = options.Value.PermissionReadTimeout;
            using var timeout = new CancellationTokenSource(bound, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, Context.ConnectionAborted);
            var permissions = await requestServices.GetRequiredService<IPermissionService>().GetAsync(userId, linked.Token)
                .WaitAsync(bound, time, Context.ConnectionAborted);
            return permissions.HasAnywhere(ChatService.SupportPermission);
        }
#pragma warning disable CA1031 // A failed permission read must not abort the connection: it only leaves out the support group.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogPermissionReadFailed(logger, tenantId, e.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hub connection of tenant {TenantId}: permission read failed ({ErrorType}); support nudges left out")]
    private static partial void LogPermissionReadFailed(ILogger logger, Guid tenantId, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hub connection without a tenant user aborted")]
    private static partial void LogRefused(ILogger logger);
}
