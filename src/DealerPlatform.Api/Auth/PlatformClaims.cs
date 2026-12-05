using System.Security.Claims;
using DealerPlatform.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Auth;

/// <summary>Claims the API adds to the sign-in cookie.</summary>
public static class PlatformClaims
{
    /// <summary><see cref="MfaPending"/> until the account has an enrolled authenticator, then <see cref="MfaDone"/>.</summary>
    public const string Mfa = "dp:mfa";
    public const string MfaPending = "pending";
    public const string MfaDone = "done";

    /// <summary>Present ("true") on platform operator accounts.</summary>
    public const string Operator = "dp:operator";

    public static bool IsMfaPending(this ClaimsPrincipal principal) => principal.HasClaim(Mfa, MfaPending);

    public static bool IsPlatformOperator(this ClaimsPrincipal principal) => principal.HasClaim(Operator, "true");
}

/// <summary>
/// Builds the cookie principal (at sign-in and at every security-stamp revalidation). The MFA claim reflects the account:
/// an application cookie for an account with two-factor enabled is only ever issued after the second factor (password sign-in
/// stops at <c>RequiresTwoFactor</c>, "remember this machine" is never issued, enrollment re-issues the cookie after verifying a
/// code), so <c>TwoFactorEnabled</c> ⇒ the session passed MFA. Without it the session is restricted to enrollment.
/// </summary>
public sealed class PlatformClaimsPrincipalFactory(UserManager<IdentityAccount> users, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<IdentityAccount>(users, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(IdentityAccount user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(PlatformClaims.Mfa, user.TwoFactorEnabled ? PlatformClaims.MfaDone : PlatformClaims.MfaPending));
        if (user.IsPlatformOperator)
            identity.AddClaim(new Claim(PlatformClaims.Operator, "true"));
        return identity;
    }
}
