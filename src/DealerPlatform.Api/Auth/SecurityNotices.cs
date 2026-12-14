using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// The person a security notice goes to: read inside the change's transaction (<see cref="SecurityNotices.RecipientAsync"/>), emailed after
/// it commits. Prints only the user and tenant ids: never the address.
/// </summary>
public sealed class SecurityNoticeRecipient
{
    internal SecurityNoticeRecipient(Guid tenantId, Guid userId, string email)
    {
        TenantId = tenantId;
        UserId = userId;
        Email = email;
    }

    public Guid TenantId { get; }

    public Guid UserId { get; }

    internal string Email { get; }

    public override string ToString() => $"Security notice recipient {UserId} in tenant {TenantId}";
}

/// <summary>
/// Account recovery Task 1 (spec R7): tells a person by email that their two-factor was reset or that they were made an administrator
/// (<see cref="SecurityNoticeKind"/>; the wording is in <see cref="AccountEmailText"/>: no link, nobody named). Two steps, as for invitations
/// (<see cref="InvitationSender"/>): <see cref="RecipientAsync"/> inside the change's transaction, <see cref="SendAsync"/> after it commits.
/// A notice that cannot be sent leaves the change standing: the caller answers <c>noticeSent: false</c>; nothing is retried. The send is
/// never cancelled by the caller (a committed change is told even if the request goes away). A failure is logged with the ids and the
/// exception's type only, never its message (it may name the recipient) or the address.
/// </summary>
public sealed partial class SecurityNotices(IAccountEmailSender emails, ILogger<SecurityNotices> log)
{
    /// <summary>The person <paramref name="userId"/> of <paramref name="db"/>'s dealership, or null when not found there.</summary>
    public static async Task<SecurityNoticeRecipient?> RecipientAsync(PlatformDbContext db, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("A security notice needs a context bound to a dealership.");
        var email = await db.Set<User>().AsNoTracking().Where(u => u.TenantId == tenantId && u.Id == userId).Select(u => u.Email).SingleOrDefaultAsync(ct);
        return email is null ? null : new SecurityNoticeRecipient(tenantId, userId, email);
    }

    /// <summary>Emails <paramref name="kind"/> to <paramref name="person"/>; call it only after the change committed. True when sent.</summary>
    public async Task<bool> SendAsync(SecurityNoticeKind kind, SecurityNoticeRecipient person)
    {
        ArgumentNullException.ThrowIfNull(person);
        try
        {
            await emails.SendAsync(AccountEmail.ForSecurityNotice(kind, person.Email), CancellationToken.None);
            return true;
        }
        catch (Exception e)
        {
            // Every failure, a cancellation or timeout included: the change is committed and nothing cancels this send, so the caller is told
            // "not sent", never 500 (fix round 1, M1).
            LogNotSent(log, kind, person.UserId, person.TenantId, e.GetType().Name); // not the exception: its message may name the recipient
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The {Notice} security notice of user {UserId} in tenant {TenantId} was not sent ({ErrorType})")]
    private static partial void LogNotSent(ILogger logger, SecurityNoticeKind notice, Guid userId, Guid tenantId, string errorType);
}
