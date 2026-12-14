using System.Globalization;
using System.Net;
using System.Text;
using DealerPlatform.Identity;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// User management Task 1 (spec U16): all the wording of account emails, in one place, in the platform's voice (no em dashes). Each message
/// has a subject, a plain-text body and a simple HTML body; both bodies carry the link (HTML-encoded in the HTML). The password reset never
/// states how long its link works (it is the Identity default, not a platform rule); the invitation states <see cref="IdentityInvite.Lifetime"/>.
/// Account recovery Task 1 (spec R7): a security notice (<see cref="SecurityNoticeKind"/>) carries no link and no action, names nobody (no
/// dealership, administrator or staff member) and says to contact the dealership's administrator or DealerDynamo if it was not expected.
/// </summary>
public static class AccountEmailText
{
    public const string Product = "DealerDynamo";

    /// <summary>One rendered message.</summary>
    public sealed record Message(string Subject, string Text, string Html);

    /// <summary>One message's words; <see cref="Action"/> is null for a message with no link (a security notice).</summary>
    private sealed record Wording(string Subject, string[] Before, string? Action, string After);

    private const string IfUnexpected = $"If you did not expect this, contact your dealership's administrator or {Product} straight away.";

    private static Wording For(AccountEmail email) => email.Kind switch
    {
        AccountEmailKind.Invite => new(
            $"You're invited to {Product}",
            [
                $"You have been invited to join your dealership's team on {Product}.",
                $"To set up your account, open this link. It works for {IdentityInvite.Lifetime.Days.ToString(CultureInfo.InvariantCulture)} days.",
            ],
            "Set up your account",
            "If you were not expecting this invitation, you can ignore this email."),
        AccountEmailKind.PasswordReset => new(
            $"Reset your {Product} password",
            [
                $"We received a request to reset the password for your {Product} account.",
                "To choose a new password, open this link.",
            ],
            "Reset your password",
            "If you did not ask for this, you can ignore this email. Your password has not changed."),
        AccountEmailKind.EmailConfirmation => new(
            $"Confirm your email address for {Product}",
            [
                $"Please confirm that this is your email address for {Product}.",
                "To confirm it, open this link.",
            ],
            "Confirm your email address",
            "If you were not expecting this email, you can ignore it."),
        AccountEmailKind.SecurityNotice => email.Notice switch
        {
            SecurityNoticeKind.TwoFactorReset => new(
                $"Your {Product} two-factor sign-in was reset",
                [
                    $"The two-factor sign-in on your {Product} account was reset. Your authenticator app and your recovery codes no longer work, and you are being signed out everywhere.",
                    "Your password has not changed. The next time you sign in, enter your password as usual and you will be asked to set up your authenticator app again and save new recovery codes.",
                ],
                null,
                IfUnexpected),
            SecurityNoticeKind.MadeAdministrator => new(
                $"You are now an administrator on {Product}",
                [
                    $"You are now an administrator of your dealership on {Product}. You can invite and manage your dealership's people and change its settings.",
                    "Nothing else about your account has changed.",
                ],
                null,
                IfUnexpected),
            _ => throw new ArgumentOutOfRangeException(nameof(email), email.Notice, "Unknown security notice."),
        },
        _ => throw new ArgumentOutOfRangeException(nameof(email), email.Kind, "Unknown account email kind."),
    };

    /// <summary>The subject and both bodies of <paramref name="email"/>.</summary>
    public static Message Render(AccountEmail email)
    {
        ArgumentNullException.ThrowIfNull(email);
        var w = For(email);
        // Only a security notice has no link (AccountEmail refuses any other kind without one).
        var linked = w.Action is not null && email.Link is not null;

        var text = new StringBuilder();
        foreach (var paragraph in w.Before)
            text.Append(paragraph).Append("\n\n");
        if (linked)
            text.Append(email.Link).Append("\n\n");
        text.Append(w.After).Append('\n');

        var html = new StringBuilder("<!DOCTYPE html>\n<html><body style=\"font-family:sans-serif;line-height:1.5\">\n");
        foreach (var paragraph in w.Before)
            html.Append("<p>").Append(WebUtility.HtmlEncode(paragraph)).Append("</p>\n");
        if (linked)
        {
            var link = WebUtility.HtmlEncode(email.Link);
            html.Append("<p><a href=\"").Append(link).Append("\">").Append(WebUtility.HtmlEncode(w.Action)).Append("</a></p>\n")
                .Append("<p>If the link does not open, copy this address into your browser:<br>").Append(link).Append("</p>\n");
        }
        html.Append("<p>").Append(WebUtility.HtmlEncode(w.After)).Append("</p>\n</body></html>\n");

        return new Message(w.Subject, text.ToString(), html.ToString());
    }
}
