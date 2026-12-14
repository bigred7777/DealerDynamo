using System.Buffers.Text;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Auth;

/// <summary>What became of an invitation email: sent, or not sent (the invitation itself stands either way).</summary>
public enum InvitationOutcome { Sent, EmailFailed }

/// <summary>
/// An invitation created (or about to be committed) and not yet emailed: whose it is, the address it goes to and its one-time token. Made by
/// <see cref="InvitationSender.PrepareAsync"/> (or <see cref="InvitationSender.Prepared"/> for a token another procedure returned). Prints
/// only the user and tenant ids: never the address or the token.
/// </summary>
public sealed class PreparedInvitation
{
    internal PreparedInvitation(Guid tenantId, Guid userId, string email, byte[] token)
    {
        TenantId = tenantId;
        UserId = userId;
        Email = email;
        Token = token;
    }

    public Guid TenantId { get; }

    public Guid UserId { get; }

    internal string Email { get; }

    internal byte[] Token { get; }

    public override string ToString() => $"Invitation of user {UserId} in tenant {TenantId}";
}

/// <summary>
/// User management Task 2: the one place invitation emails are sent from. The staff console (the first administrator of a new dealership and
/// <c>resendInvite</c>) and the dealer's People endpoints (Task 3) all use it. Two steps, because an invitation must commit together with the
/// caller's own writes (its audit row; in Task 3 the new person and their roles) before its email leaves:
/// <list type="number">
/// <item><see cref="PrepareAsync"/>, inside the caller's transaction on a context bound to the dealership: reads the person's address and
/// creates the invitation through <c>identity.usp_CreateInviteV2</c> (7 days, single use; the person's earlier unused links stop working).</item>
/// <item><see cref="SendAsync"/>, after the caller commits: emails the link. Never cancelled by the caller (a committed invitation is emailed
/// even if the request goes away). A failure of the sender (Task 1: <see cref="AccountEmailSendException"/> on a provider error or timeout,
/// or any other exception but a cancellation) answers <see cref="InvitationOutcome.EmailFailed"/> and is logged with the exception's type
/// only, never its message (it may name the recipient), the address or the link.</item>
/// </list>
/// No rate limit here: the hourly limit belongs to the People endpoints (Task 3); the staff console stays unlimited.
/// </summary>
public sealed partial class InvitationSender(IAccountEmailSender emails, IOptions<AccountLinkOptions> links, ILogger<InvitationSender> log)
{
    /// <summary>
    /// Creates an invitation for <paramref name="userId"/> on <paramref name="db"/> (bound to the dealership: RLS and SESSION_CONTEXT), inside
    /// whatever transaction the caller has open on it. Null when the person is not one of this dealership's (or does not exist): nothing is
    /// created. Throws the procedure's <c>SqlException</c> 50045 when the person is not awaiting an invitation (not Invited, or already linked
    /// to an account).
    /// </summary>
    public async Task<PreparedInvitation?> PrepareAsync(PlatformDbContext db, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("An invitation needs a context bound to a dealership.");
        var email = await db.Set<User>().AsNoTracking().Where(u => u.TenantId == tenantId && u.Id == userId).Select(u => u.Email).SingleOrDefaultAsync(ct);
        if (email is null)
            return null;
        var token = await db.CreateInviteAsync(userId, ct);
        return new PreparedInvitation(tenantId, userId, email, Base64Url.DecodeFromChars(token));
    }

    /// <summary>An invitation whose token another procedure created (<c>platform.usp_CreateTenantV2</c> for the first administrator).</summary>
    public static PreparedInvitation Prepared(Guid tenantId, Guid userId, string email, byte[] token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentNullException.ThrowIfNull(token);
        return new PreparedInvitation(tenantId, userId, email, token);
    }

    /// <summary>Emails <paramref name="invitation"/>; call it only after the transaction that created the invitation committed.</summary>
    public async Task<InvitationOutcome> SendAsync(PreparedInvitation invitation)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        try
        {
            await emails.SendAsync(new AccountEmail(AccountEmailKind.Invite, invitation.Email, Link(invitation.Token)), CancellationToken.None);
            return InvitationOutcome.Sent;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogNotSent(log, invitation.UserId, invitation.TenantId, e.GetType().Name); // not the exception: its message may name the recipient
            return InvitationOutcome.EmailFailed;
        }
    }

    private string Link(byte[] token) => QueryHelpers.AddQueryString(links.Value.InviteUrl, "token", Base64Url.EncodeToString(token));

    [LoggerMessage(Level = LogLevel.Error, Message = "The invitation email of user {UserId} in tenant {TenantId} was not sent ({ErrorType})")]
    private static partial void LogNotSent(ILogger logger, Guid userId, Guid tenantId, string errorType);
}
