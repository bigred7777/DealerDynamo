using Microsoft.Extensions.Logging;

namespace DealerPlatform.Identity;

/// <summary>
/// Placeholder sender: sends nothing and logs only the message kind and the recipient's domain. Never the address, the link or
/// its token.
/// </summary>
public sealed partial class LoggingAccountEmailSender(ILogger<LoggingAccountEmailSender> logger) : IAccountEmailSender
{
    public Task SendAsync(AccountEmail email, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(email);
        var at = email.To.LastIndexOf('@');
        var domain = at >= 0 && at < email.To.Length - 1 ? email.To[(at + 1)..].ToLowerInvariant() : "(invalid)";
        LogNotSent(logger, email.Kind, domain);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account email of kind {Kind} to a recipient at {RecipientDomain} was not sent: no email provider is configured.")]
    private static partial void LogNotSent(ILogger logger, AccountEmailKind kind, string recipientDomain);
}
