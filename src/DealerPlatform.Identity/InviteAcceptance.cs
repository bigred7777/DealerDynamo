using Microsoft.AspNetCore.Identity;

namespace DealerPlatform.Identity;

public enum InviteAcceptanceStatus
{
    Accepted,
    /// <summary>Unknown, malformed, expired, used or revoked token, or the user can no longer be linked. Deliberately undifferentiated.</summary>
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
