namespace DealerPlatform.Identity;

public enum AccountEmailKind { Invite, EmailConfirmation, PasswordReset, SecurityNotice }

/// <summary>An account email: what kind, to whom, and the link it carries (which holds a token: never log it).</summary>
public sealed record AccountEmail(AccountEmailKind Kind, string To, string Link)
{
    /// <summary>Prints the kind only: never the address or the link (fix round 1).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind);
        return true;
    }
}

/// <summary>
/// Delivers account emails. The default is <see cref="LoggingAccountEmailSender"/> (sends nothing); the API replaces it with its SendGrid
/// sender when <c>Account:Email:*</c> is set (user management Task 1) and refuses to start outside Development without a real sender. A send
/// that fails throws; callers treat that as "not sent".
/// </summary>
public interface IAccountEmailSender
{
    Task SendAsync(AccountEmail email, CancellationToken ct);
}
