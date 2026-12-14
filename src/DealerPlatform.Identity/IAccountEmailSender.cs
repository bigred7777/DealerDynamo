namespace DealerPlatform.Identity;

public enum AccountEmailKind { Invite, EmailConfirmation, PasswordReset, SecurityNotice }

/// <summary>What a <see cref="AccountEmailKind.SecurityNotice"/> tells the person (account recovery spec R7).</summary>
public enum SecurityNoticeKind { TwoFactorReset, MadeAdministrator }

/// <summary>
/// An account email: what kind, to whom, and the link it carries (which holds a token: never log it). Every kind carries a link except a
/// <see cref="AccountEmailKind.SecurityNotice"/>, which carries none (a security notice with a link is what a phishing email looks like) and
/// says which notice it is in <see cref="Notice"/> instead (<see cref="ForSecurityNotice"/>).
/// </summary>
public sealed record AccountEmail
{
    /// <summary>An email that carries a link: every kind but <see cref="AccountEmailKind.SecurityNotice"/>.</summary>
    /// <exception cref="ArgumentException">The link is missing, or <paramref name="kind"/> is a security notice.</exception>
    public AccountEmail(AccountEmailKind kind, string to, string link)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        if (kind == AccountEmailKind.SecurityNotice)
            throw new ArgumentException("A security notice carries no link: use AccountEmail.ForSecurityNotice.", nameof(kind));
        ArgumentException.ThrowIfNullOrWhiteSpace(link);
        Kind = kind;
        To = to;
        Link = link;
    }

    private AccountEmail(SecurityNoticeKind notice, string to)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        if (!Enum.IsDefined(notice))
            throw new ArgumentOutOfRangeException(nameof(notice), notice, "Unknown security notice.");
        Kind = AccountEmailKind.SecurityNotice;
        To = to;
        Notice = notice;
    }

    /// <summary>A security notice to <paramref name="to"/>: no link.</summary>
    public static AccountEmail ForSecurityNotice(SecurityNoticeKind notice, string to) => new(notice, to);

    public AccountEmailKind Kind { get; }

    public string To { get; }

    /// <summary>The link; null only for a <see cref="AccountEmailKind.SecurityNotice"/>.</summary>
    public string? Link { get; }

    /// <summary>Which security notice; set only for a <see cref="AccountEmailKind.SecurityNotice"/>.</summary>
    public SecurityNoticeKind? Notice { get; }

    /// <summary>Prints the kind (and the notice) only: never the address or the link (fix round 1).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind);
        if (Notice is { } notice)
            builder.Append(", Notice = ").Append(notice);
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
