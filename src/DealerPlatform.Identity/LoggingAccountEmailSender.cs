using Microsoft.Extensions.Logging;

namespace DealerPlatform.Identity;

/// <summary>
/// Placeholder sender: sends nothing and logs only the message kind. Never the address or any part of it (people data encryption,
/// spec E8: not even the mail domain), the link or its token.
/// </summary>
public sealed partial class LoggingAccountEmailSender(ILogger<LoggingAccountEmailSender> logger) : IAccountEmailSender
{
    public Task SendAsync(AccountEmail email, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(email);
        LogNotSent(logger, email.Kind);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account email of kind {Kind} was not sent: no email provider is configured.")]
    private static partial void LogNotSent(ILogger logger, AccountEmailKind kind);
}
