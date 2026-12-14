using System.Data;
using DealerPlatform.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Identity;

/// <summary>What became of a two-factor reset (<see cref="TwoFactorReset.ResetAsync"/>).</summary>
public enum TwoFactorResetOutcome
{
    /// <summary>The authenticator and every recovery code are gone, two-factor is off and the security stamp changed.</summary>
    Reset = 0,

    /// <summary>No such person in the context's dealership. Nothing changed.</summary>
    NotFound = 1,

    /// <summary>The person never joined (no sign-in account). Nothing changed.</summary>
    NotJoined = 2,

    /// <summary>
    /// The person's account link is broken (the route does not map it back to exactly this person, or the account is gone) or names a
    /// platform operator's account. Nothing changed; the caller answers as for <see cref="NotJoined"/> and logs it.
    /// </summary>
    AccountRefused = 3,
}

/// <summary>
/// Account recovery Task 1 (spec R6): the identity side of a two-factor reset, through <c>identity.usp_ResetTwoFactor</c> on the caller's
/// dealership-bound <see cref="PlatformDbContext"/> (dp_app, or dp_platform with the tenant pinned). The application logins cannot touch the
/// account store's tables, and the account store's login cannot read a dealership's people, so this one procedure is the bridge: it finds the
/// person's account from their link in the context's dealership only, refuses an operator's account, and returns an outcome code only.
/// It runs inside whatever transaction the caller has open on <paramref name="db"/>, so the reset commits or rolls back with the caller's
/// own writes (the People write's audit row). It never changes the password.
/// </summary>
public static class TwoFactorReset
{
    /// <exception cref="SqlException">50152 when <paramref name="db"/> is not bound to a dealership; anything the database raises.</exception>
    public static async Task<TwoFactorResetOutcome> ResetAsync(this PlatformDbContext db, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var outcome = new SqlParameter("@Outcome", SqlDbType.Int) { Direction = ParameterDirection.Output };
        await db.Database.ExecuteSqlRawAsync("EXEC [identity].usp_ResetTwoFactor @UserId = @UserId, @Outcome = @Outcome OUTPUT",
            [new SqlParameter("@UserId", userId), outcome], ct);
        return outcome.Value is int code && Enum.IsDefined((TwoFactorResetOutcome)code)
            ? (TwoFactorResetOutcome)code
            : throw new InvalidOperationException("identity.usp_ResetTwoFactor answered no outcome.");
    }
}
