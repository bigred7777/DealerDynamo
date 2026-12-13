using System.Globalization;
using System.Net;
using System.Text;
using DealerPlatform.Identity;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// User management Task 1 (spec U16): all the wording of account emails, in one place, in the platform's voice (no em dashes). Each message
/// has a subject, a plain-text body and a simple HTML body; both bodies carry the link (HTML-encoded in the HTML). The password reset never
/// states how long its link works (it is the Identity default, not a platform rule); the invitation states <see cref="IdentityInvite.Lifetime"/>.
/// </summary>
public static class AccountEmailText
{
    public const string Product = "DealerDynamo";

    /// <summary>One rendered message.</summary>
    public sealed record Message(string Subject, string Text, string Html);

    private sealed record Wording(string Subject, string[] Before, string Action, string After);

    private static Wording For(AccountEmailKind kind) => kind switch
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
        AccountEmailKind.SecurityNotice => new(
            $"A security change on your {Product} account",
            [
                $"There has been a security change on your {Product} account.",
                "To review your account, open this link.",
            ],
            "Review your account",
            "If you did not make this change, contact your dealership's administrator straight away."),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown account email kind."),
    };

    /// <summary>The subject and both bodies of <paramref name="email"/>.</summary>
    public static Message Render(AccountEmail email)
    {
        ArgumentNullException.ThrowIfNull(email);
        var w = For(email.Kind);

        var text = new StringBuilder();
        foreach (var paragraph in w.Before)
            text.Append(paragraph).Append("\n\n");
        text.Append(email.Link).Append("\n\n").Append(w.After).Append('\n');

        var link = WebUtility.HtmlEncode(email.Link);
        var html = new StringBuilder("<!DOCTYPE html>\n<html><body style=\"font-family:sans-serif;line-height:1.5\">\n");
        foreach (var paragraph in w.Before)
            html.Append("<p>").Append(WebUtility.HtmlEncode(paragraph)).Append("</p>\n");
        html.Append("<p><a href=\"").Append(link).Append("\">").Append(WebUtility.HtmlEncode(w.Action)).Append("</a></p>\n")
            .Append("<p>If the link does not open, copy this address into your browser:<br>").Append(link).Append("</p>\n")
            .Append("<p>").Append(WebUtility.HtmlEncode(w.After)).Append("</p>\n</body></html>\n");

        return new Message(w.Subject, text.ToString(), html.ToString());
    }
}
