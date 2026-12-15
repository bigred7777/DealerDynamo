using DealerPlatform.Data;
using DealerPlatform.Identity;
using DealerPlatform.Security.People;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// The person a security notice goes to: read inside the change's transaction (<see cref="SecurityNotices.RecipientAsync"/>), emailed after
/// it commits. Prints only the user and tenant ids: never the address. <see cref="Readable"/> is false when the person's stored address does
/// not decrypt (people data encryption, Task 4): nothing is sent and the notice is reported not sent.
/// </summary>
public sealed class SecurityNoticeRecipient
{
    internal SecurityNoticeRecipient(Guid tenantId, Guid userId, string email, bool readable)
    {
        TenantId = tenantId;
        UserId = userId;
        Email = email;
        Readable = readable;
    }

    public Guid TenantId { get; }

    public Guid UserId { get; }

    internal string Email { get; }

    internal bool Readable { get; }

    public override string ToString() => $"Security notice recipient {UserId} in tenant {TenantId}";
}

/// <summary>
/// Account recovery Task 1 (spec R7): tells a person by email that their two-factor was reset or that they were made an administrator
/// (<see cref="SecurityNoticeKind"/>; the wording is in <see cref="AccountEmailText"/>: no link, nobody named). Two steps, as for invitations
/// (<see cref="InvitationSender"/>): <see cref="RecipientAsync"/> inside the change's transaction, <see cref="SendAsync"/> after it commits.
/// A notice that cannot be sent leaves the change standing: the caller answers <c>noticeSent: false</c>; nothing is retried. The send is
/// never cancelled by the caller (a committed change is told even if the request goes away). A failure is logged with the ids and the
/// exception's type only, never its message (it may name the recipient) or the address. The address is read through
/// <see cref="PeopleDirectory"/> (cached on the caller's context); a person whose address does not decrypt is never sent to: the notice is
/// reported not sent and logged with the ids and the kind <c>PersonUnreadable</c>.
/// </summary>
public sealed partial class SecurityNotices(IAccountEmailSender emails, PeopleDirectory people, ILogger<SecurityNotices> log)
{
    /// <summary>What the "not sent" log line names when the person's address does not decrypt (no exception: nothing was tried).</summary>
    internal const string UnreadableKind = "PersonUnreadable";

    /// <summary>The person <paramref name="userId"/> of <paramref name="db"/>'s dealership, or null when not found there.</summary>
    public async Task<SecurityNoticeRecipient?> RecipientAsync(PlatformDbContext db, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("A security notice needs a context bound to a dealership.");
        return await people.PersonOfAsync(db, userId, ct) is { } person
            ? new SecurityNoticeRecipient(tenantId, userId, person.Readable ? person.Email : "", person.Readable)
            : null;
    }

    /// <summary>Emails <paramref name="kind"/> to <paramref name="person"/>; call it only after the change committed. True when sent.</summary>
    public async Task<bool> SendAsync(SecurityNoticeKind kind, SecurityNoticeRecipient person)
    {
        ArgumentNullException.ThrowIfNull(person);
        if (!person.Readable || person.Email.Length == 0)
        {
            LogNotSent(log, kind, person.UserId, person.TenantId, UnreadableKind);
            return false;
        }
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
