using Microsoft.AspNetCore.Identity;

namespace DealerPlatform.Identity;

/// <summary>The account rules: password strength, lockout, confirmed email, user names, store protection.</summary>
public static class PasswordPolicy
{
    public const int MinimumLength = 12;
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    public static void Configure(IdentityOptions o)
    {
        ArgumentNullException.ThrowIfNull(o);
        o.Password.RequiredLength = MinimumLength;
        o.Password.RequireDigit = true;
        o.Password.RequireUppercase = true;
        o.Password.RequireLowercase = true;
        o.Password.RequireNonAlphanumeric = true;
        o.Password.RequiredUniqueChars = 1;

        o.Lockout.MaxFailedAccessAttempts = MaxFailedAttempts;
        o.Lockout.DefaultLockoutTimeSpan = LockoutDuration;
        o.Lockout.AllowedForNewUsers = true;

        o.SignIn.RequireConfirmedEmail = true;
        o.SignIn.RequireConfirmedAccount = true;

        o.User.RequireUniqueEmail = true;
        // The user name is the email address. Identity's default character list (a-z A-Z 0-9 -._@+) would refuse valid
        // addresses such as o'brien@… or Unicode local parts; addresses are still validated as email, and capped by AccountValidator.
        o.User.AllowedUserNameCharacters = "";

        // UserName, Email, PhoneNumber, the normalized lookups and token values (authenticator keys, recovery codes) are
        // protected at rest through PersonalDataLookupProtector, keyed by Data-Protection-protected keys.
        o.Stores.ProtectPersonalData = true;
        o.Stores.SchemaVersion = IdentitySchemaVersions.Version1;
    }

    /// <summary>
    /// The password rules above, checked without a database (the migrator CLI refuses a weak operator password before touching
    /// anything). Returns the failed rules; never includes the password.
    /// </summary>
    public static IReadOnlyList<string> Check(string? password)
    {
        if (string.IsNullOrEmpty(password))
            return ["Password is required."];
        var problems = new List<string>();
        if (password.Length < MinimumLength)
            problems.Add($"Password must be at least {MinimumLength} characters.");
        if (!password.Any(char.IsAsciiDigit))
            problems.Add("Password must contain a digit.");
        if (!password.Any(char.IsAsciiLetterUpper))
            problems.Add("Password must contain an upper-case letter.");
        if (!password.Any(char.IsAsciiLetterLower))
            problems.Add("Password must contain a lower-case letter.");
        if (password.All(char.IsAsciiLetterOrDigit))
            problems.Add("Password must contain a non-alphanumeric character.");
        return problems;
    }
}
