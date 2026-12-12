using System.Security.Claims;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Chat;

namespace DealerPlatform.Api.Chat;

/// <summary>
/// Chat plan Task 3: the account sign-out clears the user's chat status at once, even when the web app's own
/// <c>DELETE /api/chat/presence</c> did not happen. Sign-out runs without a tenant context, so the account is resolved here (in production
/// <see cref="IdentityResolver.ResolveAsync"/>: Redis cached, else SQL). An operator, a half signed-in session or an unlinked account has no
/// status. Sign-out never fails or waits long because of this: the whole clear is bounded by <paramref name="timeout"/> (the resolver's token
/// is cancelled then, and the caller stops waiting even if the resolver ignores it), and every failure is logged (type only) and swallowed.
/// </summary>
public sealed partial class ChatSignOut(
    Func<string, CancellationToken, Task<ResolvedIdentity?>> resolve, ChatPresence presence, IChatNudges nudges, ILoggerFactory loggers,
    TimeSpan timeout)
{
    /// <summary>The longest sign-out waits for the status clear.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    private readonly ILogger _logger = loggers.CreateLogger<ChatSignOut>();

    /// <summary>Clears the status of the account signed in as <paramref name="principal"/>, if it is a dealership user's. Never throws.</summary>
    public async Task ClearAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.Identity?.IsAuthenticated != true || principal.IsPlatformOperator() || principal.IsMfaPending()
            || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId))
            return;
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(timeout);
            await ClearCoreAsync(accountId, bounded.Token).WaitAsync(timeout, ct);
        }
#pragma warning disable CA1031 // Sign-out must never fail because of chat status.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogNotCleared(_logger, e.GetType().Name);
        }
    }

    private async Task ClearCoreAsync(Guid accountId, CancellationToken ct)
    {
        if (await resolve(accountId.ToString("D"), ct) is { } route && await presence.ClearAsync(route.TenantId, route.UserId, ct))
            await ChatEndpoints.NudgePresenceAsync(nudges, loggers, route.TenantId, route.UserId, ct);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat status not cleared at sign-out ({ErrorType})")]
    private static partial void LogNotCleared(ILogger logger, string errorType);
}
