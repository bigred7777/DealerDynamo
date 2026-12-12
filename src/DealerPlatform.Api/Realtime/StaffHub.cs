using System.Security.Claims;
using DealerPlatform.Api.Auth;
using Microsoft.AspNetCore.SignalR;

namespace DealerPlatform.Api.Realtime;

/// <summary>
/// Chat plan Task 5 (C17): the staff-only hub at <see cref="RealtimeSetup.StaffPath"/> (WebSockets only). Clients call nothing; the server
/// sends <c>chat(type, payload)</c> to <see cref="StaffGroup"/>, which every staff connection joins: today <c>support</c>
/// <c>{ tenantId, seq }</c> for every message of a dealership's support conversation (<see cref="Chat.ChatNudges"/>). Identifiers only.
/// <para>
/// Who may connect (all checked on the HTTP handshake, before SignalR runs): an allowed <c>Origin</c> (<see cref="HubOriginMiddleware"/>);
/// a full (MFA-done) session of a staff account (<see cref="AuthSetup.OperatorPolicy"/> and the MFA gate); never with
/// <c>X-Impersonate-Tenant</c> (<see cref="TenantResolutionMiddleware"/>, which also refuses every non-staff account here and staff on every
/// other hub path). <see cref="OnConnectedAsync"/> re-checks all of it and aborts otherwise. The dealership hub
/// (<see cref="NotificationsHub"/>) keeps refusing staff.
/// </para>
/// <para>
/// A live connection is re-validated every <see cref="RealtimeOptions.RevalidationInterval"/>
/// (<see cref="ConnectionRevalidator.WatchOperator"/>): a deleted account, a changed security stamp, an account that is no longer staff or
/// has two-factor off is disconnected at the next check. It also closes when its sign-in cookie expires. As for the dealership hub, the
/// client MUST stop its connection when the user signs out.
/// </para>
/// </summary>
public sealed partial class StaffHub(ConnectionRevalidator revalidator, ILogger<StaffHub> logger) : Hub
{
    /// <summary>The client method the server invokes: <c>chat(type, payload)</c> (same name as on <see cref="NotificationsHub"/>).</summary>
    public const string ChatMethod = "chat";

    /// <summary>The one group: every staff connection.</summary>
    public const string StaffGroup = "ops:support";

    public override async Task OnConnectedAsync()
    {
        // The handshake's request (WebSockets keep its scope alive for the connection), not the hub's own per-invocation scope.
        var http = Context.GetHttpContext();
        var request = http?.RequestServices.GetService<RequestTenantContext>();
        var user = Context.User;
        // As nobody's tenant: an operator on the staff hub has no tenant, no user, and never impersonates. The operator's id is the sign-in's
        // own (the request context names an operator only while impersonating).
        if (http is null
            || request is not { TenantResolved: true, TenantId: null, UserId: null, IsImpersonating: false, OperatorSubject: null }
            || http.Request.Headers.ContainsKey(TenantResolutionMiddleware.ImpersonationHeader)
            || http.Request.Headers.ContainsKey(ImpersonationSessions.SessionHeader)
            || user?.Identity?.IsAuthenticated != true
            || !user.IsPlatformOperator()
            || !user.HasClaim(PlatformClaims.Mfa, PlatformClaims.MfaDone)
            || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId))
        {
            LogRefused(logger);
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, StaffGroup, Context.ConnectionAborted);
        revalidator.WatchOperator(Context, accountId);
        await base.OnConnectedAsync();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Staff hub connection without a full staff session aborted")]
    private static partial void LogRefused(ILogger logger);
}
