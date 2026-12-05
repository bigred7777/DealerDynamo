using Microsoft.AspNetCore.Identity;

namespace DealerPlatform.Identity;

/// <summary>
/// A sign-in account (table <c>identity.Account</c>). Global: one account per email address platform-wide (unique NormalizedEmail).
/// A staff account is linked to at most one <c>platform.User</c> through <c>platform.User.IdentityProviderSubject</c> = <see cref="IdentityUser{TKey}.Id"/>
/// in lower-case "D" format (unique through <c>platform.IdentityRoute</c>); a person working for two dealer groups uses two email
/// addresses (product decision). Platform operators have <see cref="IsPlatformOperator"/> set and no link; they are created only by
/// the migrator CLI. UserName, Email, PhoneNumber and the normalized lookups are protected at rest (<c>ProtectPersonalData</c>).
/// </summary>
public class IdentityAccount : IdentityUser<Guid>
{
    /// <summary>RFC 5321 limit on an address, in octets. Longer addresses are refused (<see cref="AccountValidator"/>).</summary>
    public const int MaxEmailBytes = 254;

    /// <summary>Column length for the protected UserName/Email columns: "keyId:" plus base64url of nonce, ciphertext and tag of a 254-byte value.</summary>
    internal const int ProtectedColumnLength = 450;

    public bool IsPlatformOperator { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>The value stored in <c>platform.User.IdentityProviderSubject</c> for this account.</summary>
    public string Subject => Id.ToString("D");
}
