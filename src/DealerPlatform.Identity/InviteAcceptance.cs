using Microsoft.AspNetCore.Identity;

namespace DealerPlatform.Identity;

public enum InviteAcceptanceStatus
{
    Accepted,
    /// <summary>
    /// Unknown, malformed, expired, used or revoked token, the user can no longer be linked, or the invite's address is refused by
    /// the account rules (see <see cref="InviteAcceptance.Errors"/>). Deliberately undifferentiated for the token cases.
    /// </summary>
    InvalidInvite,
    /// <summary>The password fails the policy; <see cref="InviteAcceptance.Errors"/> says why. The invite stays usable.</summary>
    PasswordRejected,
    /// <summary>An account with the invite's address already exists (one account per address). The invite stays usable.</summary>
    EmailInUse,
}

public sealed record InviteAcceptance(InviteAcceptanceStatus Status, Guid? AccountId, IReadOnlyList<IdentityError> Errors)
{
    public bool Succeeded => Status == InviteAcceptanceStatus.Accepted;

    internal static InviteAcceptance Accepted(Guid accountId) => new(InviteAcceptanceStatus.Accepted, accountId, []);

    internal static InviteAcceptance Failed(InviteAcceptanceStatus status, IEnumerable<IdentityError>? errors = null) =>
        new(status, null, errors?.ToList() ?? []);
}
