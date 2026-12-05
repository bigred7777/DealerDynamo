namespace DealerPlatform.Identity;

public enum AccountEmailKind { Invite, EmailConfirmation, PasswordReset, SecurityNotice }

/// <summary>An account email: what kind, to whom, and the link it carries (which holds a token: never log it).</summary>
public sealed record AccountEmail(AccountEmailKind Kind, string To, string Link);

/// <summary>Delivers account emails. Plan 3 adds real providers; this plan ships <see cref="LoggingAccountEmailSender"/>.</summary>
public interface IAccountEmailSender
{
    Task SendAsync(AccountEmail email, CancellationToken ct);
}
